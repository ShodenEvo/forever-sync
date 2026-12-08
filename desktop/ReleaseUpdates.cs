using System.IO;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace ForeverSync;

internal sealed record AppUpdate(Version Version, string Asset, long Size, string Hash, Uri Url);

internal static class ReleaseUpdates
{
    const string Repository = "ShodenEvo/forever-sync";
    internal const string Installer = "ForeverSync-Setup-x64.msi";
    internal const string Executable = "ForeverSync.exe";
    internal static readonly Version Current = Version.Parse(typeof(ReleaseUpdates).Assembly.GetName().Version!.ToString(3));
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "An empty assembly location identifies the bundled Windows client.")]
    internal static bool IsPackaged => typeof(ReleaseUpdates).Assembly.Location.Length == 0;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static ReleaseUpdates() => Http.DefaultRequestHeaders.UserAgent.ParseAdd($"ForeverSync/{Current}");

    internal static string AssetForCurrentEdition()
    {
        string directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\EITS\Forever Sync");
        return !File.Exists(Path.Combine(directory, "portable.flag")) &&
            key?.GetValue("InstallPath") is string installed &&
            string.Equals(directory, Path.TrimEndingDirectorySeparator(installed), StringComparison.OrdinalIgnoreCase)
            ? Installer : Executable;
    }

    internal sealed record AssetInfo(string Name, string? Digest, long Size, string State);
    internal sealed record ReleaseInfo([property: JsonPropertyName("tag_name")] string TagName,
        bool Draft, bool Prerelease, AssetInfo[] Assets);

    internal static AppUpdate? Select(ReleaseInfo release, string assetName, Version current)
    {
        if (release.Draft || release.Prerelease) return null;
        string tag = release.TagName;
        string number = tag.StartsWith('v') ? tag[1..] : tag;
        if (!Version.TryParse(number, out var version) || version.Build < 0 || version.Revision >= 0 || version.ToString() != number)
            throw new InvalidDataException("The published version number is invalid.");
        if (version <= current) return null;
        var asset = release.Assets.SingleOrDefault(a => a.Name == assetName && a.State == "uploaded");
        if (asset?.Digest is not string digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit) || asset.Size is <= 0 or > 536870912)
            throw new InvalidDataException("The release is missing a verified Windows download.");
        return new(version, assetName, asset.Size, digest[7..],
            new Uri($"https://github.com/{Repository}/releases/download/{tag}/{assetName}"));
    }

    internal static async Task<AppUpdate?> Check(CancellationToken token)
    {
        using var response = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // The repository may have previews only.
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<ReleaseInfo>(token)
            ?? throw new InvalidDataException("GitHub returned an empty release.");
        return Select(release, AssetForCurrentEdition(), Current);
    }

    internal static async Task VerifyAndCopy(Stream input, Stream output, AppUpdate update,
        IProgress<int> progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long received = 0;
        int previous = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            received += count;
            if (received > update.Size) throw new InvalidDataException("The update exceeded its published size.");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            int percent = (int)(received * 100 / update.Size);
            if (percent != previous) progress.Report(percent);
            previous = percent;
        }
        if (received != update.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(update.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update failed its integrity check. Try checking again.");
    }

    internal static async Task Download(AppUpdate update, string path, IProgress<int> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var response = await Http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            await VerifyAndCopy(source, file, update, progress, timeout.Token);
        // Preserve Windows' normal checks for files downloaded from the Internet.
        await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", timeout.Token);
    }

    internal static void ReplaceExecutable(string staged, string executable, Version version)
    {
        static Version FileVersion(string path)
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        }
        if (FileVersion(staged) != version) throw new InvalidDataException("The executable version differs from its release tag.");
        if (FileVersion(executable) < version)
            File.Replace(staged, executable, executable + ".previous");
    }
}
