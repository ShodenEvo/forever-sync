<?php
declare(strict_types=1);

ini_set('display_errors', '0');
header('Cache-Control: no-store');
header('X-Content-Type-Options: nosniff');

const MAX_ZIP = 32 * 1024 * 1024;
const MAX_EXPANDED = 256 * 1024 * 1024;
const PART_SIZE = 512 * 1024;

final class ApiError extends RuntimeException {}

function reject(int $status, string $message): never {
    throw new ApiError($message, $status);
}

function respond(array $data): void {
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode($data, JSON_THROW_ON_ERROR | JSON_UNESCAPED_UNICODE);
}

function query(PDO $db, string $sql, array $values = []): PDOStatement {
    $statement = $db->prepare($sql);
    $statement->execute($values);
    return $statement;
}

function method(string $expected): void {
    if ($_SERVER['REQUEST_METHOD'] !== $expected) {
        header("Allow: $expected");
        reject(405, 'Unsupported request method.');
    }
}

function limitAuth(PDO $db, string $action): void {
    $window = intdiv(time(), 900);
    $key = hash('sha256', "$action|$window|" . ($_SERVER['REMOTE_ADDR'] ?? ''), true);
    query($db, 'DELETE FROM fs_auth_limits WHERE expires_at <= UTC_TIMESTAMP() LIMIT 100');
    query($db, 'INSERT INTO fs_auth_limits VALUES (?, 1, UTC_TIMESTAMP() + INTERVAL 15 MINUTE)
                ON DUPLICATE KEY UPDATE attempts = attempts + 1', [$key]);
    $count = query($db, 'SELECT attempts FROM fs_auth_limits WHERE bucket = ?', [$key])->fetchColumn();
    if ((int)$count > ($action === 'register' ? 10 : 40)) {
        header('Retry-After: ' . (900 - time() % 900));
        reject(429, 'Too many attempts. Try again in 15 minutes.');
    }
}

function authenticate(PDO $db, string $action): void {
    method('POST');
    limitAuth($db, $action);
    $raw = file_get_contents('php://input', false, null, 0, 4097);
    if ($raw === false || strlen($raw) > 4096) reject(400, 'Invalid sign-in request.');
    $body = json_decode($raw, true);
    $name = $body['username'] ?? null;
    $password = $body['password'] ?? null;
    if (!is_string($name) || !preg_match('/^[A-Za-z0-9_.-]{3,40}$/D', $name))
        reject(400, 'Use 3–40 letters, numbers, dots, hyphens or underscores for your username.');
    if (!is_string($password) || $password === '' || strlen($password) > 72 || str_contains($password, "\0"))
        reject(400, 'Enter a password of up to 72 UTF-8 bytes.');
    if ($action === 'register') {
        $hash = password_hash($password, PASSWORD_BCRYPT, ['cost' => 12]);
        $db->beginTransaction();
        try {
            query($db, 'INSERT INTO fs_users (username, password_hash) VALUES (?, ?)', [$name, $hash]);
        } catch (PDOException $e) {
            if (($e->errorInfo[1] ?? 0) === 1062) reject(409, 'That username is already registered.');
            throw $e;
        }
        $id = $db->lastInsertId();
    } else {
        $row = query($db, 'SELECT * FROM fs_users WHERE username = ?', [$name])->fetch();
        $hash = $row['password_hash'] ?? '$2y$12$92IXUNpkjO0rOQ5byMi.Ye4oKoEa3Ro9llC/.og/at2uheWG/igi.';
        if (!password_verify($password, $hash) || !$row) reject(401, 'Incorrect username or password.');
        $name = $row['username'];
        $id = $row['id'];
        $db->beginTransaction();
    }
    $token = bin2hex(random_bytes(32));
    query($db, 'DELETE FROM fs_sessions WHERE expires_at <= UTC_TIMESTAMP() LIMIT 100');
    query($db, 'INSERT INTO fs_sessions VALUES (?, ?, UTC_TIMESTAMP() + INTERVAL 30 DAY)',
        [hash('sha256', $token, true), $id]);
    $db->commit();
    respond(['username' => $name, 'token' => $token]);
}

function validateName(mixed $name): string {
    if (!is_string($name) || $name === '' || !mb_check_encoding($name, 'UTF-8')
        || mb_strlen($name, 'UTF-8') > 255 || preg_match('~[<>:"/\\\\|?*\x00-\x1f]|[. ]$~uD', $name)
        || preg_match('/^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|CLOCK\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|$)/iu', $name))
        reject(400, 'Unsupported account or archive filename.');
    return $name;
}

function revision(mixed $value): int {
    $result = filter_var($value, FILTER_VALIDATE_INT, ['options' => ['min_range' => 0]]);
    if ($result === false) reject(400, 'A snapshot revision is required.');
    return $result;
}

const WHOLE_WTF = '.forever-sync-whole-wtf-v1';
function checkSnapshotScope(string $name): void {
    if ((strcasecmp($name, WHOLE_WTF) === 0) !== (($_GET['scope'] ?? '') === 'wtf'))
        reject(400, 'Use the whole-folder sync client for this snapshot.');
}

function metadata(array $row): array {
    return [
        'name' => $row['account_name'], 'revision' => (int)$row['revision'],
        'bytes' => (int)$row['size_bytes'], 'sha256' => $row['sha256'], 'device' => $row['device_name'],
        'updated' => str_replace(' ', 'T', $row['updated_at']) . 'Z',
    ];
}

function validateZip(string $file, bool $whole): void {
    $zip = new ZipArchive();
    if ($zip->open($file, ZipArchive::RDONLY | ZipArchive::CHECKCONS) !== true)
        reject(400, 'The uploaded settings archive is invalid.');
    try {
        $total = 0;
        $files = 0;
        $seen = [];
        if ($zip->numFiles > 25000) reject(413, 'Too many archive entries.');
        for ($i = 0; $i < $zip->numFiles; $i++) {
            $entry = $zip->statIndex($i);
            if ($entry === false) reject(400, 'Invalid archive entry.');
            $name = $entry['name'];
            if ($whole && (!str_starts_with($name, 'WTF/') || preg_match('~^WTF/\.forever-sync(?:/|$)~i', $name)))
                reject(400, 'The whole-folder archive contains an unsupported path.');
            $directory = str_ends_with($name, '/');
            if ($directory) $name = substr($name, 0, -1);
            foreach (explode('/', $name) as $part) validateName($part);
            $folded = mb_strtolower($name, 'UTF-8');
            if (isset($seen[$folded])) reject(400, 'Duplicate archive entry.');
            $seen[$folded] = true;
            $total += $entry['size'];
            if ($total > MAX_EXPANDED) reject(413, 'The expanded archive exceeds 256 MiB.');
            if (!$directory) $files++;
        }
        if (!$files) reject(400, 'An account snapshot must contain at least one file.');
    } finally { $zip->close(); }
}

function upload(PDO $db, int $user): void {
    method('POST');
    $input = $_FILES['archive'] ?? [];
    if (($input['error'] ?? null) === UPLOAD_ERR_INI_SIZE || empty($input))
        reject(413, 'Upload missing or larger than the PHP hosting limit.');
    if ($input['error'] !== UPLOAD_ERR_OK || !is_uploaded_file($input['tmp_name']))
        reject(400, 'The upload was interrupted.');
    $name = validateName($_POST['name'] ?? null);
    checkSnapshotScope($name);
    $expected = revision($_POST['revision'] ?? null);
    $device = $_POST['device'] ?? '';
    if (!is_string($device) || !mb_check_encoding($device, 'UTF-8') || mb_strlen($device, 'UTF-8') > 100
        || preg_match('/[\x00-\x1f]/', $device)) reject(400, 'Invalid device name.');
    $file = $input['tmp_name'];
    $bytes = filesize($file);
    if (!$bytes || $bytes > MAX_ZIP) reject(413, 'The archive must be at most 32 MiB.');
    $sha = hash_file('sha256', $file);
    if (!is_string($_POST['sha256'] ?? null) || !hash_equals($sha, $_POST['sha256']))
        reject(400, 'The upload checksum did not match.');
    validateZip($file, strcasecmp($name, WHOLE_WTF) === 0);
    $key = hash('sha256', mb_strtolower($name, 'UTF-8'), true);
    $db->beginTransaction();
    // A per-user lock also serializes concurrent first uploads of the same account.
    query($db, 'SELECT id FROM fs_users WHERE id = ? FOR UPDATE', [$user])->fetchColumn();
    $row = query($db, 'SELECT * FROM fs_accounts WHERE user_id = ? AND name_key = ? FOR UPDATE', [$user, $key])->fetch();
    if ((int)($row['revision'] ?? 0) !== $expected)
        reject(409, 'Another PC changed the cloud copy. Refresh and choose a direction again.');
    if ($row) {
        $id = $row['id'];
        query($db, 'UPDATE fs_accounts SET revision = revision + 1, size_bytes = ?, sha256 = ?,
                    device_name = ?, updated_at = UTC_TIMESTAMP() WHERE id = ?', [$bytes, $sha, $device, $id]);
        query($db, 'DELETE FROM fs_chunks WHERE account_id = ?', [$id]);
    } else {
        if (strcasecmp($name, WHOLE_WTF) !== 0 && (int)query($db,
            'SELECT COUNT(*) FROM fs_accounts WHERE user_id = ? AND name_key <> ?',
            [$user, hash('sha256', WHOLE_WTF, true)])->fetchColumn() >= 24)
            reject(409, 'This sync login already stores the maximum of 24 WoW accounts.');
        query($db, 'INSERT INTO fs_accounts (user_id,name_key,account_name,revision,size_bytes,sha256,device_name,updated_at)
                    VALUES (?,?,?,1,?,?,?,UTC_TIMESTAMP())', [$user, $key, $name, $bytes, $sha, $device]);
        $id = $db->lastInsertId();
    }
    $stream = fopen($file, 'rb');
    $part = 0;
    for ($stored = 0; $stored < $bytes; $stored += strlen($data)) {
        $data = fread($stream, PART_SIZE);
        if ($data === false || $data === '') throw new RuntimeException('Could not read uploaded file');
        query($db, 'INSERT INTO fs_chunks VALUES (?, ?, ?)', [$id, $part++, $data]);
    }
    fclose($stream);
    $result = metadata(query($db, 'SELECT * FROM fs_accounts WHERE id = ?', [$id])->fetch());
    $db->commit();
    respond($result);
}

function download(PDO $db, int $user): void {
    method('GET');
    $name = validateName($_GET['name'] ?? null);
    checkSnapshotScope($name);
    $expected = revision($_GET['revision'] ?? null);
    $key = hash('sha256', mb_strtolower($name, 'UTF-8'), true);
    // Read metadata and all chunks from the same committed snapshot.
    $db->exec('SET TRANSACTION ISOLATION LEVEL REPEATABLE READ');
    $db->beginTransaction();
    $row = query($db, 'SELECT * FROM fs_accounts WHERE user_id = ? AND name_key = ?', [$user, $key])->fetch();
    if (!$row) reject(404, 'No cloud copy exists for this account.');
    if ((int)$row['revision'] !== $expected) reject(409, 'The cloud copy changed. Refresh and choose again.');
    $out = fopen('php://temp/maxmemory:1048576', 'w+b');
    $db->setAttribute(PDO::MYSQL_ATTR_USE_BUFFERED_QUERY, false);
    $chunks = query($db, 'SELECT data FROM fs_chunks WHERE account_id = ? ORDER BY part', [$row['id']]);
    while (($chunk = $chunks->fetchColumn()) !== false) {
        if (fwrite($out, $chunk) !== strlen($chunk)) throw new RuntimeException('Could not stage download');
    }
    $chunks->closeCursor();
    $db->commit();
    if (ftell($out) !== (int)$row['size_bytes']) throw new RuntimeException('Incomplete snapshot');
    rewind($out);
    header('Content-Type: application/zip');
    header('Content-Length: ' . $row['size_bytes']);
    fpassthru($out);
    fclose($out);
}

try {
    $configPath = getenv('FOREVER_SYNC_CONFIG') ?: dirname(__DIR__, 2) . '/forever-sync-config.php';
    if (!is_readable($configPath)) reject(503, 'The sync server has not been configured yet.');
    $config = require $configPath;
    if (!($config['allow_http'] ?? false) && !in_array(strtolower($_SERVER['HTTPS'] ?? ''), ['on', '1'], true))
        reject(403, 'The sync server requires HTTPS.');
    $db = new PDO($config['dsn'], $config['user'], $config['password'], [
        PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION, PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_ASSOC,
        PDO::ATTR_EMULATE_PREPARES => false,
    ]);
    $action = $_GET['action'] ?? '';
    if ($action === 'register' || $action === 'login') {
        authenticate($db, $action);
        return;
    }
    $authorization = $_SERVER['HTTP_AUTHORIZATION'] ?? $_SERVER['REDIRECT_HTTP_AUTHORIZATION'] ?? '';
    if (!preg_match('/^Bearer ([0-9a-f]{64})$/D', $authorization, $match)) reject(401, 'Sign in to continue.');
    $tokenHash = hash('sha256', $match[1], true);
    $user = query($db, 'SELECT user_id FROM fs_sessions WHERE token_hash = ? AND expires_at > UTC_TIMESTAMP()', [$tokenHash])->fetchColumn();
    if (!$user) reject(401, 'Your session expired. Sign in again.');
    switch ($action) {
        case 'accounts':
            method('GET');
            $rows = query($db, 'SELECT * FROM fs_accounts WHERE user_id = ? ORDER BY account_name', [$user])->fetchAll();
            if (($_GET['include_wtf'] ?? '') !== '1')
                $rows = array_values(array_filter($rows, fn($row) => strcasecmp($row['account_name'], WHOLE_WTF) !== 0));
            respond(['accounts' => array_map('metadata', $rows)]);
            break;
        case 'upload': upload($db, (int)$user); break;
        case 'download': download($db, (int)$user); break;
        case 'logout':
            method('POST');
            query($db, 'DELETE FROM fs_sessions WHERE token_hash = ?', [$tokenHash]);
            respond(['ok' => true]);
            break;
        default: reject(404, 'Unknown sync action.');
    }
} catch (Throwable $e) {
    if (isset($db) && $db->inTransaction()) $db->rollBack();
    $known = $e instanceof ApiError;
    if (!$known) error_log('Forever Sync: ' . $e->getMessage());
    http_response_code($known ? $e->getCode() : 500);
    respond(['error' => $known ? $e->getMessage() : 'The sync server could not complete the request. Check the hosting error log.']);
}
