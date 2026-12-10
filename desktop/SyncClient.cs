using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace ForeverSync;

public sealed record Session(string Username, string Token);
public sealed record Snapshot(string Name, int Revision, long Bytes, string Sha256, string Device, DateTimeOffset Updated);
public sealed record AccountList(Snapshot[] Accounts);
public sealed class SyncError(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

public sealed class SyncClient : IDisposable
{
    public const string DefaultEndpoint = "https://eits.io/wow-sync/api.php";
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };
    readonly Uri endpoint;
    public SyncClient(string address, string? token = null)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri)
            || !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException("The sync service configuration is invalid.");
        endpoint = uri;
        if (token != null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    Uri Url(string action) => new UriBuilder(endpoint) { Query = "action=" + action }.Uri;

    static async Task Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        string? message = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                if (json.RootElement.TryGetProperty("error", out var error)) message = error.GetString();
            }
            catch (JsonException) { }
        }
        throw new SyncError(response.StatusCode, message ??
            $"The sync server returned HTTP {(int)response.StatusCode}. Contact the service administrator if this continues.");
    }

    static async Task<T> Read<T>(HttpResponseMessage response)
    {
        await Check(response);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("The server did not return a sync response. Contact the service administrator if this continues.");
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new InvalidDataException("The sync response is empty.");
    }

    public async Task<Session> Authenticate(bool register, string username, string password)
    {
        using var response = await http.PostAsJsonAsync(Url(register ? "register" : "login"), new { username, password });
        var session = await Read<Session>(response);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        return session;
    }

    public async Task<Snapshot[]> List()
    {
        using var response = await http.GetAsync(Url("accounts&include_wtf=1"));
        var accounts = (await Read<AccountList>(response)).Accounts;
        if (accounts == null || accounts.Any(a => !GameFolders.ValidName(a.Name) || a.Bytes <= 0 ||
            a.Bytes > AccountArchive.MaxCompressed || a.Revision < 1 || a.Sha256?.Length != 64))
            throw new InvalidDataException("The server returned invalid account metadata.");
        return accounts.Where(a => GameFolders.IsAccountName(a.Name)).ToArray();
    }

    public Task<Snapshot> Upload(string name, int revision, string zip) => Upload(name, revision, zip, null);

    public async Task<Snapshot> Upload(string name, int revision, string zip, Action<long, long>? reportProgress, CancellationToken token = default)
    {
        await using var stream = File.OpenRead(zip);
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
        stream.Position = 0;
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(name), "name");
        form.Add(new StringContent(revision.ToString(System.Globalization.CultureInfo.InvariantCulture)), "revision");
        form.Add(new StringContent(Environment.MachineName), "device");
        form.Add(new StringContent(sha), "sha256");
        var file = new UploadContent(stream, reportProgress);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "archive", "settings.zip");
        reportProgress?.Invoke(0, stream.Length);
        using var response = await http.PostAsync(Url(name == AccountArchive.WholeFolder ? "upload&scope=wtf" : "upload"), form, token);
        return await Read<Snapshot>(response);
    }

    sealed class UploadContent(FileStream archive, Action<long, long>? reportProgress) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = archive.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream destination, TransportContext? context) =>
            SerializeToStreamAsync(destination, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream destination, TransportContext? context,
            CancellationToken cancellationToken)
        {
            archive.Position = 0;
            long total = archive.Length;
            long sent = 0;
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await archive.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                sent += count;
                reportProgress?.Invoke(sent, total);
            }
        }
    }

    public async Task Download(Snapshot snapshot, string destination)
    {
        string scope = snapshot.Name == AccountArchive.WholeFolder ? "&scope=wtf" : "";
        var url = Url($"download&name={Uri.EscapeDataString(snapshot.Name)}&revision={snapshot.Revision}{scope}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await Check(response);
        if (response.Content.Headers.ContentType?.MediaType != "application/zip")
            throw new InvalidDataException("The server returned an unexpected download.");
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, timeout.Token)) > 0)
        {
            total += count;
            if (total > AccountArchive.MaxCompressed || total > snapshot.Bytes)
                throw new InvalidDataException("The download size does not match the cloud copy.");
            hash.AppendData(buffer, 0, count);
            await file.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
        }
        if (total != snapshot.Bytes || !Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The download checksum did not match the cloud copy.");
    }

    public async Task Logout()
    {
        using var response = await http.PostAsync(Url("logout"), null);
        await Check(response);
    }

    public void Dispose() => http.Dispose();
}
