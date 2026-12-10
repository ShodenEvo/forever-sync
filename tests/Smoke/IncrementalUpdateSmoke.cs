using ForeverSync;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

internal static class IncrementalUpdateSmoke
{
    public static async Task Run()
    {
        var previous = new byte[4 * 1024 * 1024];
        new Random(43).NextBytes(previous);
        byte[] next = [.. previous[..900000], 1, 2, 3, .. previous[900000..]];
        var map = UpdateBlockMap.Scan(new MemoryStream(next));
        var update = new AppUpdate(new Version(2, 0, 0), ReleaseUpdates.Executable, next.Length, map.Sha256, new Uri("https://example.invalid/update"));
        map.Validate(update.Size, update.Hash);
        foreach (var behavior in new[] { "ranges", "full", "corrupt", "truncated" })
        {
            var handler = new AssetHandler(next, behavior);
            using var http = new HttpClient(handler);
            using var result = new MemoryStream();
            try
            {
                await ReleaseUpdates.Rebuild(http, new MemoryStream(previous), result, map, update, new Progress<int>(), default);
                if (behavior is "corrupt" or "truncated" || !result.ToArray().SequenceEqual(next)) throw new Exception("Invalid reconstruction.");
                if (behavior == "ranges" && (handler.Sent == 0 || handler.Sent >= next.Length / 2)) throw new Exception("Too little block reuse.");
            }
            catch (InvalidDataException) when (behavior == "corrupt") { }
            catch (EndOfStreamException) when (behavior == "truncated") { }
        }
        Console.WriteLine("PASS incremental reconstruction, shifted blocks, full-response fallback, corrupt and interrupted downloads");
    }

    sealed class AssetHandler(byte[] data, string behavior) : HttpMessageHandler
    {
        internal long Sent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var range = request.Headers.Range!.Ranges.Single();
            int start = (int)range.From!.Value, end = (int)range.To!.Value;
            byte[] bytes = behavior == "full" ? data : data[start..(end + 1)];
            if (behavior == "corrupt") bytes[0] ^= 1;
            if (behavior == "truncated") bytes = bytes[..^1];
            Sent += bytes.Length;
            var response = new HttpResponseMessage(behavior == "full" ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes) };
            if (behavior != "full") response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
            return Task.FromResult(response);
        }
    }
}
