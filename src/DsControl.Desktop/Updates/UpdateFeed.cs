using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DsControl.Desktop.Updates;

internal sealed record DeltaInfo(string From, string DesktopSha256, string ServiceSha256, long Size, string Sha256);

internal sealed record UpdateRelease(string Version, string Notes, long Size, string Sha256, DeltaInfo? Delta)
{
    public string Installer => $"DsControl-{Version}.msi";
    public string Patch => $"DsControl-{Delta!.From}-to-{Version}.delta";
}

internal sealed class UpdateFeed
{
    internal const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEGuSWF4IXfvQIqYgMcm28UnlgQPDVF2vi5lyDRnDSbInsFhirjNAs5fp4hTWcR5XCRLBzcTndadGOEIbV8+UL6g==";
    private const string Root = "https://github.com/ShuaiJustin/DsControl/releases/";
    private const int ManifestLimit = 65536;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http;
    private readonly string _publicKey;

    internal UpdateFeed(HttpClient? http = null, string publicKey = PublicKey)
    {
        _http = http ?? Client;
        _publicKey = publicKey;
    }

    public static Version Current { get; } = Version.Parse(typeof(UpdateFeed).Assembly.GetName().Version!.ToString(3));

    public async Task<UpdateRelease?> CheckAsync(Version current, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var data = new MemoryStream();
        await ReadAsync("latest/download/update.json", data, ManifestLimit, null, timeout.Token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(data.ToArray(), new JsonDocumentOptions { MaxDepth = 5 });
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("release", out var payload) ||
            !json.RootElement.TryGetProperty("signature", out var signature) ||
            signature.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Missing signed update.");
        using var signer = ECDsa.Create();
        signer.ImportSubjectPublicKeyInfo(Convert.FromBase64String(_publicKey), out _);
        if (!signer.VerifyData(Encoding.UTF8.GetBytes(payload.GetRawText()),
                signature.GetBytesFromBase64(), HashAlgorithmName.SHA256))
            throw new InvalidDataException("Invalid signature.");

        var release = payload.Deserialize<UpdateRelease>(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (release is null || !ValidVersion(release.Version) ||
            string.IsNullOrWhiteSpace(release.Notes) || release.Notes.Length > 4000 ||
            release.Size is <= 0 or > 512 * 1024 * 1024 || !ValidHash(release.Sha256))
            throw new InvalidDataException("Invalid release.");
        var version = Version.Parse(release.Version);
        if (release.Delta is { } delta &&
            (!ValidVersion(delta.From) || Version.Parse(delta.From) >= version ||
             !ValidHash(delta.DesktopSha256) || !ValidHash(delta.ServiceSha256) || !ValidHash(delta.Sha256) ||
             delta.Size <= 0 || delta.Size >= release.Size))
            throw new InvalidDataException("Invalid patch.");
        return version > current ? release : null;
    }

    private static bool ValidVersion(string value) =>
        Version.TryParse(value, out var v) && v.ToString() == value && v.Revision == -1 &&
        v.Major <= 255 && v.Minor <= 255 && v.Build is >= 0 and <= 65535;

    private static bool ValidHash(string hash) =>
        hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    public async Task DownloadAsync(string version, string asset, string output, long size,
        IProgress<double>? progress, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        await ReadAsync($"download/v{version}/{asset}", file, size, progress, timeout.Token).ConfigureAwait(false);
        if (file.Length != size) throw new InvalidDataException("Incomplete download.");
    }

    private async Task ReadAsync(string relative, Stream destination, long limit, IProgress<double>? progress,
        CancellationToken cancellation)
    {
        var uri = new Uri(Root + relative);
        for (var hops = 0; hops <= 5; hops++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo != "" ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("Unexpected update origin.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("DsControl-Updater/1");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Oversized asset.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var buffer = new byte[65536];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                total += count;
                if (total > limit) throw new InvalidDataException("Oversized download.");
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                progress?.Report(100.0 * total / limit);
            }
            return;
        }
        throw new InvalidDataException("Too many redirects.");
    }
}
