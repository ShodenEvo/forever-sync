using System.IO;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Net.Http.Headers;

namespace ForeverSync;

internal record ReleaseFile(long Size, string Hash, Uri Url);
internal sealed record AppUpdate(Version Version, string Asset, long Size, string Hash, Uri Url) : ReleaseFile(Size, Hash, Url)
{
    internal ReleaseFile? Map { get; init; }
}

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
        ReleaseFile? FileFor(string name, long max)
        {
            var asset = release.Assets.SingleOrDefault(a => a.Name == name && a.State == "uploaded");
            if (asset == null) return null;
            if (asset.Digest is not string digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
                digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit) || asset.Size <= 0 || asset.Size > max)
                throw new InvalidDataException("The release has invalid download metadata.");
            return new(asset.Size, digest[7..], new Uri($"https://github.com/{Repository}/releases/download/{tag}/{name}"));
        }
        var file = FileFor(assetName, 536870912) ?? throw new InvalidDataException("The Windows download is missing.");
        return new(version, assetName, file.Size, file.Hash, file.Url) { Map = FileFor(UpdateBlockMap.AssetName, 2 * 1024 * 1024) };
    }

    internal static async Task<AppUpdate?> Check(CancellationToken token)
    {
        using var response = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // The repository may have previews only.
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<ReleaseInfo>(token)
            ?? throw new InvalidDataException("GitHub returned an empty release.");
        return Select(release, Executable, Current);
    }

    internal static async Task VerifyAndCopy(Stream input, Stream output, ReleaseFile update,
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

    internal static async Task Download(AppUpdate update, string installed, string path, IProgress<int> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true))
        {
            if (update.Map is { } mapFile)
            {
                using var buffer = new MemoryStream();
                await Fetch(mapFile, buffer, new Progress<int>(), timeout.Token);
                var map = JsonSerializer.Deserialize<UpdateBlockMap>(buffer.ToArray()) ?? throw new InvalidDataException("Empty update map.");
                map.Validate(update.Size, update.Hash);
                using var old = File.OpenRead(installed);
                await Rebuild(Http, old, file, map, update, progress, timeout.Token);
            }
            else await Fetch(update, file, progress, timeout.Token);
        }
        // Preserve Windows' normal checks for files downloaded from the Internet.
        await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", timeout.Token);
    }

    static async Task Fetch(ReleaseFile asset, Stream output, IProgress<int> progress, CancellationToken token)
    {
        using var response = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var source = await response.Content.ReadAsStreamAsync(token);
        await VerifyAndCopy(source, output, asset, progress, token);
    }

    internal static async Task Rebuild(HttpClient http, Stream old, Stream output, UpdateBlockMap map, AppUpdate target,
        IProgress<int> progress, CancellationToken token)
    {
        var offsets = new Dictionary<UpdateBlock, long>();
        long offset = 0;
        foreach (var block in UpdateBlockMap.Scan(old, token).Blocks)
        {
            offsets.TryAdd(block, offset);
            offset += block.Length;
        }
        var buffer = new byte[512 * 1024];
        int index = 0;
        while (index < map.Blocks.Count)
        {
            token.ThrowIfCancellationRequested();
            var block = map.Blocks[index++];
            if (offsets.TryGetValue(block, out long position))
            {
                old.Position = position;
                await old.ReadExactlyAsync(buffer.AsMemory(0, block.Length), token);
                await output.WriteAsync(buffer.AsMemory(0, block.Length), token);
            }
            else
            {
                long start = output.Position;
                long remaining = block.Length;
                while (index < map.Blocks.Count && !offsets.ContainsKey(map.Blocks[index]))
                    remaining += map.Blocks[index++].Length;
                long end = start + remaining - 1;
                using var request = new HttpRequestMessage(HttpMethod.Get, target.Url);
                request.Headers.Range = new RangeHeaderValue(start, end);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                using var input = await response.Content.ReadAsStreamAsync(token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    // Some mirrors ignore Range. Verify the full response already in flight.
                    output.SetLength(0);
                    output.Position = 0;
                    await VerifyAndCopy(input, output, target, progress, token);
                    return;
                }
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != start || range.To != end || range.Length != target.Size)
                    throw new InvalidDataException("The update server returned an unexpected byte range.");
                while (remaining > 0)
                {
                    int count = (int)Math.Min(remaining, buffer.Length);
                    await input.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    remaining -= count;
                    progress.Report((int)(100 * output.Position / target.Size));
                }
            }
            progress.Report((int)(100 * output.Position / target.Size));
        }
        output.Position = 0;
        if (output.Length != target.Size || !Convert.ToHexString(await SHA256.HashDataAsync(output, token)).Equals(target.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The reconstructed update failed its integrity check.");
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
