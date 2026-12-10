using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ForeverSync;

internal enum CloseBehavior { Ask, Background, Exit }
internal enum UpdateBehavior { Notify, Manual, InstallWhenIdle }
internal enum ExitUploadMode { Ask, Automatic, Off }

internal sealed class Preferences
{
    string folder = "";
    string FilePath => Path.Combine(folder, "settings.json");
    internal string ServiceAddress { get; private set; } = SyncClient.DefaultEndpoint;
    public string Username { get; set; } = "";
    public string? Wtf { get; set; }
    public string? LastAccount { get; set; }
    public string? SavedToken { get; set; }
    public string? SavedPassword { get; set; }
    public CloseBehavior WhenClosed { get; set; }
    public UpdateBehavior Updates { get; set; } = UpdateBehavior.InstallWhenIdle;
    public ExitUploadMode AfterGame { get; set; }
    internal string Folder => folder;

    internal static string ProfileFolder(string appDirectory) =>
        File.Exists(Path.Combine(appDirectory, "portable.flag"))
            ? Path.Combine(appDirectory, "Data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ForeverSync");

    public static Preferences Load(string? profileFolder = null, string serviceAddress = SyncClient.DefaultEndpoint)
    {
        var initial = new Preferences { ServiceAddress = serviceAddress, folder = profileFolder ?? ProfileFolder(AppContext.BaseDirectory) };
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(initial.FilePath));
            var saved = document.RootElement.Deserialize<Preferences>() ?? initial;
            saved.folder = initial.folder;
            saved.ServiceAddress = serviceAddress;
            if (!Enum.IsDefined(saved.WhenClosed)) saved.WhenClosed = CloseBehavior.Ask;
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("Endpoint", out var legacy))
            {
                if (legacy.ValueKind != JsonValueKind.String || legacy.GetString() != serviceAddress)
                {
                    saved.SavedToken = null;
                    saved.SavedPassword = null;
                }
                saved.Save();
            }
            return saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return initial; }
    }

    public void Save()
    {
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, FilePath, true);
        }
        finally { File.Delete(temp); }
    }

    // Preserve the original token entropy so existing production sessions survive an upgrade.
    public void StoreToken(string token) => SavedToken = Protect(token, ServiceAddress);
    public string? ReadToken() => Unprotect(SavedToken, ServiceAddress);

    string PasswordScope => $"ForeverSync/password/{ServiceAddress}/{Username.ToUpperInvariant()}";
    public void StorePassword(string? password) => SavedPassword = password == null ? null : Protect(password, PasswordScope);
    public string? ReadPassword() => Unprotect(SavedPassword, PasswordScope);

    static string Protect(string value, string scope)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return Convert.ToBase64String(ProtectedData.Protect(bytes, Encoding.UTF8.GetBytes(scope), DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    static string? Unprotect(string? ciphertext, string scope)
    {
        if (ciphertext == null) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ciphertext), Encoding.UTF8.GetBytes(scope), DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
    }
}
