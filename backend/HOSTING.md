# Set up Forever Sync on eits.io

The Windows app connects to `https://eits.io/wow-sync/api.php`. These steps assume the website document root is `public_html`. If your host uses a different layout, place the files relative to the actual document root.

## 1. Create the database

Use the existing eits.io MySQL database, or create one in the hosting control panel. In EITS Database Manager, select that database and use **Import & Migration** to open and execute `schema.sql` if the five tables are missing. They are named `fs_users`, `fs_sessions`, `fs_accounts`, `fs_chunks` and `fs_auth_limits`. Existing installations can use the shorter-password update with the same schema. The API user needs SELECT, INSERT, UPDATE and DELETE privileges on these tables. The schema import also needs permission to create tables and foreign keys.

## 2. Install the files

Extract the server ZIP on your computer. Place each file at the destination shown.

| Package file | Hosting destination |
| --- | --- |
| `public/api.php` | `public_html/wow-sync/api.php` |
| `public/.htaccess` | `public_html/wow-sync/.htaccess` (Apache) |
| `config.example.php` | `forever-sync-config.php` in the parent directory of `public_html` |
| `schema.sql` | Import into MySQL using the hosting control panel |

Edit the private `forever-sync-config.php` file with the database host, full database name, username and password supplied by your host. Keep `allow_http` set to `false`. Give the PHP process read access. For a different private configuration path, set the PHP environment variable `FOREVER_SYNC_CONFIG` to the full filename.

For example, if the API is at `/home/ACCOUNT/public_html/wow-sync/api.php`, the default private configuration path is `/home/ACCOUNT/forever-sync-config.php`. The database connection saved in EITS Database Manager is local to that application. PHP reads its connection details from this private file on the host. Use the MySQL hostname reachable from the hosting server.

## 3. Configure PHP and HTTPS

Use PHP 8.2 or newer with `pdo_mysql`, `mbstring` and `zip`, plus MySQL with InnoDB. The integration tests use PHP 8.3 and MySQL 8.4. Enable a valid TLS certificate for eits.io. The API expects the web server to mark HTTPS requests in the PHP `HTTPS` variable. On a reverse-proxy host, configure this through your host's trusted proxy settings.

Set `upload_max_filesize` to at least `32M` and `post_max_size` to at least `36M` in the hosting PHP settings. Allow a 36 MiB request body at the web server or proxy. PHP needs a writable temporary upload directory. The API stores snapshots in MySQL in 512 KiB chunks. A MySQL `max_allowed_packet` setting of 2 MiB or larger accommodates these statements.

PHP must receive the HTTP `Authorization` header. The supplied Apache file forwards it on configurations that allow `SetEnvIfNoCase`. If sign-in succeeds but account listing immediately requests sign-in again, ask the host to forward this header to PHP. If Apache reports a disallowed directive, configure the equivalent in the host panel.

## 4. Verify the deployment

Open the following address in a browser.

```text
https://eits.io/wow-sync/api.php?action=accounts
```

A working deployment responds with HTTP 401 and `{"error":"Sign in to continue."}`. HTTP 503 means the API cannot read its private configuration. For HTTP 500, check the PHP error log and database credentials.

Open Forever Sync, create a sync login, and upload one account with WoW closed. Sign in on the second PC and confirm that the account appears with its cloud revision and source PC. Download it when you are ready to replace the local settings.

## Server storage

The database stores salted bcrypt password hashes, expiring session-token hashes, per-login account metadata and compressed settings. Passwords must be nonempty and fit bcrypt's 72-byte UTF-8 input limit. HTTPS protects transfers. The desktop contains no shared API key. Someone inspecting their own client can discover the service address. Each sync request requires a valid user session and is scoped to that user's data. The hosting administrator can read the stored settings, so include the database in your private hosting backups. Registration is open to people who can reach the API and is rate-limited per IP address.

## Upgrading for whole-folder sync

For an existing installation, replace the hosted `wow-sync/api.php` with `public/api.php` from the 1.3.0 server package. The same database schema and private connection file support both versions. The updated API keeps the whole-folder snapshot out of older clients' account lists and reserves a separate slot for it. Existing account snapshots remain available for individual restores.
