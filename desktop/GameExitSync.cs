using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ForeverSync;

internal sealed class GameSession
{
    public bool Running { get; set; }
    public string Message { get; set; } = "";
    public int Revision { get; set; }
    public string Content { get; set; } = "";
    public bool Pending { get; set; }
    public DateTimeOffset RetryAfter { get; set; }
}

// The desktop and Windows service share a journal. Hold its lock through each
// transfer so a later download can never be paired with an older upload baseline.
internal sealed class GameExitSync : IDisposable
{
    readonly FileStream gate;
    readonly string path;
    readonly GameSession state;
    internal static string Journal(Preferences prefs, string wtf)
    {
        var machine = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string
            ?? Environment.MachineName;
        var key = string.Join('\n', machine, prefs.ServiceAddress, prefs.Username.ToUpperInvariant(),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(wtf)).ToUpperInvariant());
        return Path.Combine(prefs.Folder, "game-sessions", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    GameExitSync(string file, FileStream handle)
    {
        path = file;
        gate = handle;
        state = File.Exists(path) ? JsonSerializer.Deserialize<GameSession>(File.ReadAllText(path))
            ?? throw new InvalidDataException("The local sync history is empty.") : new();
    }

    public static GameExitSync Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var handle = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { return new(path, handle); }
        catch { handle.Dispose(); throw; }
    }

    public static async Task<GameExitSync> OpenForTransfer(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return Open(path); }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
            {
                if (attempt == 10) throw new IOException("Another sync is in progress on this PC. Try again when it finishes.", e);
                await Task.Delay(100);
            }
        }
    }

    void Save()
    {
        string tmp = path + ".tmp";
        try { File.WriteAllText(tmp, JsonSerializer.Serialize(state)); File.Move(tmp, path, true); }
        finally { File.Delete(tmp); }
    }

    // ZIP timestamps, compression, and enumeration order can change across PCs.
    internal static string ContentHash(string archive)
    {
        using var zip = ZipFile.OpenRead(archive);
        using var manifest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            manifest.AppendData(Encoding.UTF8.GetBytes(entry.FullName));
            manifest.AppendData([0]);
            using var stream = entry.Open();
            manifest.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(manifest.GetHashAndReset());
    }

    public void Record(int revision, string fingerprint)
    {
        state.Revision = revision;
        state.Content = fingerprint;
        state.Pending = state.Running = false;
        state.RetryAfter = default;
        state.Message = "";
        Save();
    }

    public void Reset() => Record(0, "");

    internal static async Task<string?> Poll(Preferences prefs, Func<Task<bool?>>? confirm,
        CancellationToken token, Func<string, bool>? gameRunning = null, Action<long, long>? uploadProgress = null)
    {
        if (prefs.Wtf is not { } wtf || prefs.SavedToken == null) return null;
        string file = Journal(prefs, wtf);
        if (!File.Exists(file)) return null;
        GameExitSync journal;
        try { journal = Open(file); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { return null; }
        using (journal)
        {
            var state = journal.state;
            if (state.Revision == 0) return state.Message;
            if (prefs.AfterGame == ExitUploadMode.Off)
            {
                if (state.Running || state.Pending)
                {
                    state.Running = state.Pending = false;
                    journal.Save();
                }
                return null;
            }
            bool running = (gameRunning ?? GameFolders.GameRunning)(wtf);
            if (running != state.Running)
            {
                state.Running = running;
                if (!running) { state.Pending = true; state.RetryAfter = default; }
                journal.Save();
            }
            if (running || !state.Pending || state.RetryAfter > DateTimeOffset.UtcNow ||
                (prefs.AfterGame == ExitUploadMode.Ask && confirm == null)) return state.Message;
            token.ThrowIfCancellationRequested();
            string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                AccountArchive.PackAccount(wtf, AccountArchive.WholeFolder, temp);
                string content = ContentHash(temp);
                if (state.Content != content)
                {
                    if (prefs.AfterGame == ExitUploadMode.Ask)
                    {
                        bool? answer = await confirm!();
                        if (!answer.HasValue) return null;
                        if (!answer.Value)
                        {
                            state.Pending = false;
                            journal.Save();
                            return state.Message;
                        }
                    }
                    var current = Preferences.Load(prefs.Folder, prefs.ServiceAddress);
                    if (current.AfterGame != prefs.AfterGame || current.SavedToken != prefs.SavedToken ||
                        current.Wtf != prefs.Wtf || current.Username != prefs.Username)
                        return "Upload skipped because the sync profile changed. Check the active folder and sign-in.";
                    if (current.ReadToken() is not string bearer)
                        throw new SyncError(HttpStatusCode.Unauthorized, "Sign in again to upload.");
                    GameFolders.RequireGameClosed(wtf);
                    using var api = new SyncClient(current.ServiceAddress, bearer);
                    var uploaded = await api.Upload(AccountArchive.WholeFolder, state.Revision, temp, uploadProgress, token);
                    journal.Record(uploaded.Revision, content);
                    state.Message = $"Uploaded the WTF folder after WoW closed (revision {uploaded.Revision}).";
                }
                else state.Pending = false;
            }
            catch (SyncError e) when (e.Status is HttpStatusCode.Conflict or HttpStatusCode.Unauthorized)
            {
                state.Pending = false;
                if (e.Status == HttpStatusCode.Conflict) state.Revision = 0;
                state.Message = e.Status == HttpStatusCode.Conflict
                    ? "The cloud WTF folder has changed. Refresh and choose a sync direction."
                    : "Sign in again to resume uploads after WoW closes.";
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or TaskCanceledException or SyncError)
            {
                state.RetryAfter = DateTimeOffset.UtcNow.AddMinutes(5);
                state.Message = $"Could not upload the WTF folder. Retrying in five minutes. {e.Message}";
            }
            finally { File.Delete(temp); }
            journal.Save();
            return state.Message;
        }
    }

    public void Dispose() => gate.Dispose();
}
