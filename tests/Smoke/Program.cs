using System.IO;
using System.Net;
using System.Security.Cryptography;
using ForeverSync;

if (args.Contains("--service-only"))
{
    await ServiceSmoke.Run();
    return;
}

if (args.Contains("--updates-only"))
{
    await UpdateSmoke.Run();
    return;
}

// All data is created inside this test's unique temp root and loopback database.
const string endpoint = "http://127.0.0.1:18765/api.php";
const string account = "12345678#1";
string user = "smoke_" + Guid.NewGuid().ToString("N")[..12];
string password = Guid.NewGuid().ToString("N")[..6];
var root = Directory.CreateTempSubdirectory("forever-sync-test-");
string pc1 = Path.Combine(root.FullName, "desktop", "World of Warcraft", "_forever_", "WTF");
string pc2 = Path.Combine(root.FullName, "laptop", "World of Warcraft", "_forever_", "WTF");
string path1 = Path.Combine(pc1, "Account", account);
string path2 = Path.Combine(pc2, "Account", account);
string zip1 = Path.Combine(root.FullName, "upload.zip");
string zip2 = Path.Combine(root.FullName, "download.zip");
string relative = Path.Combine("Realm", "Character", "SavedVariables", "Addon.lua");
string data = "TestAddon = { enabled = true }";
using var first = new SyncClient(endpoint);
using var second = new SyncClient(endpoint);
using var other = new SyncClient(endpoint);

void Check(bool value, string label)
{
    if (!value) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

async Task Expect(HttpStatusCode code, Func<Task> action, string label)
{
    try { await action(); }
    catch (SyncError e) when (e.Status == code) { Check(true, label); return; }
    throw new Exception(label);
}

try
{
    string installedProfile = Preferences.ProfileFolder(root.FullName);
    File.WriteAllText(Path.Combine(root.FullName, "portable.flag"), "");
    Check(installedProfile == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ForeverSync")
        && Preferences.ProfileFolder(root.FullName) == Path.Combine(root.FullName, "Data"), "Installed and portable profile locations");
    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(path1, relative))!);
    File.WriteAllText(Path.Combine(path1, relative), data);
    var saved = Directory.CreateDirectory(Path.Combine(path1, "SavedVariables"));
    // Incompressible bytes exercise storage and retrieval across multiple SQL chunks.
    File.WriteAllBytes(Path.Combine(saved.FullName, "Example.lua.bak"), RandomNumberGenerator.GetBytes(1_400_000));
    Directory.CreateDirectory(Path.Combine(path1, "An empty directory"));
    string sibling = Directory.CreateDirectory(Path.Combine(pc1, "Account", "OtherAccount")).FullName;
    File.WriteAllText(Path.Combine(sibling, "untouched.txt"), "untouched");
    Directory.CreateDirectory(Directory.GetParent(pc2)!.FullName);
    File.WriteAllText(Path.Combine(Directory.GetParent(pc2)!.FullName, "Wow.exe"), "");
    Check(GameFolders.Resolve(Directory.GetParent(pc1)!.Parent!.FullName) == pc1 &&
        GameFolders.Resolve(pc1) == pc1 && GameFolders.Resolve(Directory.GetParent(pc2)!.FullName) == pc2,
        "Installation root, WTF folder, and fresh installation detection");
    Check(GameFolders.Accounts(pc1).Contains(account) && !GameFolders.Accounts(pc2).Any(), "Local account discovery");

    await Expect(HttpStatusCode.BadRequest, () => first.Authenticate(true, user, ""), "Empty passwords rejected");
    await first.Authenticate(true, user, password);
    Check(true, "Six-character password accepted at registration");
    await Expect(HttpStatusCode.Conflict, () => other.Authenticate(true, user, password), "Duplicate registration");
    await Expect(HttpStatusCode.Unauthorized, () => second.Authenticate(false, user, "incorrect-test-password"), "Incorrect password");
    await second.Authenticate(false, user.ToUpperInvariant(), password);
    Check((await first.List()).Length == 0, "Registration, second-device login, empty cloud list");
    AccountArchive.PackAccount(pc1, account, zip1);
    var uploadBytes = new FileInfo(zip1).Length;
    var reports = new List<(long Sent, long Total)>();
    var v1 = await first.Upload(account, 0, zip1, (sent, total) => reports.Add((sent, total)));
    Check(reports.Count > 2 && reports[0].Sent == 0 && reports[^1].Sent == uploadBytes
        && reports.All(p => p.Total == uploadBytes)
        && reports.Zip(reports.Skip(1)).All(pair => pair.First.Sent < pair.Second.Sent),
        "Upload reports increasing archive bytes written from zero through the exact file size");
    var remote = (await second.List()).Single();
    Check(v1.Revision == 1 && remote.Name == account && remote.Bytes > 1024 * 1024, "First upload and cloud account discovery");
    await second.Download(remote, zip2);
    Check(AccountArchive.Restore(pc2, account, zip2) == null &&
        File.ReadAllText(Path.Combine(path2, relative)) == data &&
        Directory.Exists(Path.Combine(path2, "An empty directory")) &&
        File.ReadAllBytes(Path.Combine(path2, "SavedVariables", "Example.lua.bak")).SequenceEqual(
            File.ReadAllBytes(Path.Combine(saved.FullName, "Example.lua.bak"))), "Complete restore to a fresh PC");

    string untouched = Directory.CreateDirectory(Path.Combine(pc2, "Account", "LocalOnly")).FullName;
    File.WriteAllText(Path.Combine(untouched, "only.txt"), "untouched");
    File.WriteAllText(Path.Combine(path2, relative), "laptop edit");
    File.WriteAllText(Path.Combine(path2, "old.txt"), "local only");
    string? backup = AccountArchive.Restore(pc2, account, zip2);
    Check(backup != null && File.ReadAllText(Path.Combine(backup, relative)) == "laptop edit"
        && File.Exists(Path.Combine(backup, "old.txt")) && !File.Exists(Path.Combine(path2, "old.txt"))
        && File.ReadAllText(Path.Combine(untouched, "only.txt")) == "untouched", "Replacement with complete backup and sibling isolation");

    var updates = await Task.WhenAll(new[] { first, second }.Select(async api =>
    {
        try { return (await api.Upload(account, 1, zip1)).Revision; }
        catch (SyncError e) when (e.Status == HttpStatusCode.Conflict) { return -1; }
    }));
    Check(updates.Order().SequenceEqual(new[] { -1, 2 }), "Concurrent uploads of the same revision preserve one winner");
    await Expect(HttpStatusCode.Conflict, () => second.Download(v1, zip2 + ".stale"), "Stale download rejected");
    var v2 = (await second.List()).Single();
    bool checksumRejected = false;
    try { await second.Download(v2 with { Sha256 = new string('0', 64) }, zip2 + ".damaged"); }
    catch (InvalidDataException) { checksumRejected = true; }
    Check(checksumRejected && File.ReadAllText(Path.Combine(path2, relative)) == data, "Failed download integrity check leaves game data intact");
    string invalid = Path.Combine(root.FullName, "invalid.zip");
    File.WriteAllText(invalid, "incomplete");
    bool invalidRejected = false;
    try { AccountArchive.Restore(pc2, account, invalid); }
    catch (InvalidDataException) { invalidRejected = true; }
    Check(invalidRejected && File.ReadAllText(Path.Combine(path2, relative)) == data, "Invalid archive leaves previous settings intact");

    await other.Authenticate(true, user + "_other", password);
    Check((await other.List()).Length == 0, "Independent logins have private account lists");
    await Expect(HttpStatusCode.NotFound, () => other.Download(v2, zip2 + ".other"), "Snapshots scoped to owner");
    await other.Upload(account, 0, zip1);
    Check((await second.List()).Single().Revision == 2, "Same WoW account name can belong to different logins");
    await first.Logout();
    await Expect(HttpStatusCode.Unauthorized, () => first.List(), "Signed-out session revoked");
    Check((await second.List()).Length == 1, "Logging out leaves the second PC signed in");
    File.WriteAllText(Path.Combine(pc2, "Config.wtf"), "SET test 1");
    Directory.CreateDirectory(Path.Combine(pc2, "Account", "SavedVariables"));
    Directory.CreateDirectory(Path.Combine(pc2, "SavedVariables"));
    File.WriteAllText(Path.Combine(pc2, "SavedVariables", "shared.lua"), "test");
    Check(!GameFolders.Accounts(pc2).Contains("SavedVariables"), "Shared addon settings excluded from account choices");
    await UiSmoke.Run(root.FullName, pc2, endpoint, user, password);
    Check(true, "Desktop sign-in, account selection, sign-out, close prompt and tray lifecycle");
    var whole = (await second.List()).Single(a => a.Name == AccountArchive.WholeFolder);
    var wholeZip = Path.Combine(root.FullName, "whole.zip");
    await second.Download(whole, wholeZip);
    using (var archive = System.IO.Compression.ZipFile.OpenRead(wholeZip))
        Check(archive.Entries.All(e => e.FullName.StartsWith("WTF/") && !e.FullName.StartsWith("WTF/.forever-sync/")) &&
            archive.GetEntry("WTF/Config.wtf") != null && archive.GetEntry("WTF/SavedVariables/shared.lua") != null,
            "Whole upload includes root settings and excludes old recovery data");
    var original = AccountArchive.Restore(pc1, AccountArchive.WholeFolder, wholeZip);
    Check(original != null && File.Exists(Path.Combine(original, "Account", "OtherAccount", "untouched.txt")) &&
        File.Exists(Path.Combine(pc1, "Account", "LocalOnly", "only.txt")) && File.Exists(Path.Combine(pc1, "Account", account, relative)) &&
        !Directory.Exists(Path.Combine(pc1, "Account", "OtherAccount")), "Whole restore backs up and replaces all accounts");
    try { AccountArchive.Restore(pc1, AccountArchive.WholeFolder, zip1); throw new Exception("Account-only archive accepted as whole"); }
    catch (InvalidDataException) { Check(File.Exists(Path.Combine(pc1, "Config.wtf")), "Account-only archive cannot replace WTF"); }
    var profile = Preferences.Load(Path.Combine(root.FullName, "watcher"), endpoint);
    profile.Username = user;
    profile.Wtf = pc1;
    using var watcherApi = new SyncClient(endpoint);
    profile.StoreToken((await watcherApi.Authenticate(false, user, password)).Token);
    profile.Save();
    using (var history = GameExitSync.Open(GameExitSync.Journal(profile, pc1)))
        history.Record(whole.Revision, GameExitSync.ContentHash(wholeZip));
    Task<string?> Poll(bool playing, Func<Task<bool?>>? ask = null) => GameExitSync.Poll(profile, ask, default, _ => playing);
    Task<bool?> UnexpectedPrompt() => throw new Exception("Prompted for unchanged settings");
    async Task<int> Revision() => (await second.List()).Single(a => a.Name == AccountArchive.WholeFolder).Revision;
    await Poll(true);
    await Poll(false, UnexpectedPrompt);
    Check(await Revision() == whole.Revision, "Unchanged whole folder skips prompt and upload");
    await Poll(true);
    File.AppendAllText(Path.Combine(pc1, "Config.wtf"), " edited");
    await Poll(false);
    int prompts = 0;
    await Poll(false, () => { prompts++; return Task.FromResult<bool?>(false); });
    await Poll(false, UnexpectedPrompt);
    Check(prompts == 1 && await Revision() == whole.Revision, "Service defers prompt and desktop decline skips upload");
    await Poll(true);
    await Poll(false, () => Task.FromResult<bool?>(true));
    Check(await Revision() == whole.Revision + 1, "Confirmed exit upload");
    profile.AfterGame = ExitUploadMode.Automatic;
    profile.Save();
    await Poll(true);
    File.AppendAllText(Path.Combine(pc1, "Config.wtf"), " auto");
    await Poll(false);
    Check(await Revision() == whole.Revision + 2, "Unattended changed-folder upload");
    await second.Upload(AccountArchive.WholeFolder, whole.Revision + 2, wholeZip);
    await Poll(true);
    File.AppendAllText(Path.Combine(pc1, "Config.wtf"), " conflict");
    Check((await Poll(false))!.Contains("cloud WTF folder has changed") && await Revision() == whole.Revision + 3,
        "Background upload preserves newer revision from another PC");
}
finally { root.Delete(true); }
