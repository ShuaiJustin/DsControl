using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DsControl.Desktop.Updates;
using FluentAssertions;

namespace DsControl.Desktop.Tests.Services;

public sealed class UpdateTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "DsControl.Update." + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly byte[] Desktop = Enumerable.Repeat((byte)5, 80).ToArray();
    private static readonly byte[] Service = Enumerable.Repeat((byte)7, 80).ToArray();
    private static readonly byte[] Package = [.. Desktop, .. Service, 42];
    private readonly List<Uri> _requests = [];
    private readonly HttpClient _http;
    private readonly Dictionary<string, byte[]> _assets = [];
    private readonly UpdateFeed _feed;
    private readonly UpdateDownload _download;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    internal sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    public UpdateTests()
    {
        Directory.CreateDirectory(_folder);
        _http = new HttpClient(new Handler(uri =>
        {
            _requests.Add(uri);
            return _assets.TryGetValue(uri.Segments[^1], out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        _feed = new UpdateFeed(_http, Convert.ToBase64String(_publisher.ExportSubjectPublicKeyInfo()));
        _download = new UpdateDownload(_feed, _folder, _folder, new Version(1, 0, 9));
    }

    private void Sign(string version, string notes = "改进门禁计划")
    {
        var payload = JsonSerializer.Serialize(new { version, notes, size = Package.Length, sha256 = Hash(Package) });
        var signature = _publisher.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256);
        _assets["update.json"] = Encoding.UTF8.GetBytes(
            "{\"release\":" + payload + ",\"signature\":\"" + Convert.ToBase64String(signature) + "\"}");
    }

    [Theory]
    [InlineData("1.0.10", true)]
    [InlineData("1.1.0", true)]
    [InlineData("1.0.9", false)]
    [InlineData("1.0.1", false)]
    public async Task Only_higher_numeric_versions_are_offered(string version, bool newer)
    {
        Sign(version);
        var release = await _feed.CheckAsync(new Version(1, 0, 9), Token);
        (release is not null).Should().Be(newer);
        _requests.Single().AbsoluteUri.Should().Be("https://github.com/ShuaiJustin/DsControl/releases/latest/download/update.json");
        if (newer) release!.Notes.Should().Be("改进门禁计划");
    }

    [Theory]
    [InlineData("256.0.0")]
    [InlineData("1.0.65536")]
    [InlineData("1.0.9.1")]
    [InlineData("1.2.0-beta")]
    [InlineData("1.02.0")]
    [InlineData("1.0")]
    [InlineData("../test")]
    public async Task Reject_invalid_signed_versions(string version)
    {
        Sign(version);
        await Assert.ThrowsAsync<InvalidDataException>(() => _feed.CheckAsync(UpdateFeed.Current, Token));
    }

    [Fact]
    public async Task Reject_wrong_key_and_tampering()
    {
        Sign("2.0.0");
        await Assert.ThrowsAsync<InvalidDataException>(() => new UpdateFeed(_http).CheckAsync(UpdateFeed.Current, Token));
        _assets["update.json"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_assets["update.json"]).Replace("2.0.0", "3.0.0"));
        await Assert.ThrowsAsync<InvalidDataException>(() => _feed.CheckAsync(UpdateFeed.Current, Token));
    }

    [Theory]
    [InlineData("https://evil.example/installer")]
    [InlineData("http://github.com/installer")]
    [InlineData("https://github.com:444/installer")]
    public async Task Reject_untrusted_redirects_before_following(string location)
    {
        using var http = new HttpClient(new Handler(uri =>
        {
            _requests.Add(uri);
            return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location) } };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new UpdateFeed(http).CheckAsync(UpdateFeed.Current, Token));
        _requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Manifest_download_is_bounded()
    {
        _assets["update.json"] = new byte[65537];
        await Assert.ThrowsAsync<InvalidDataException>(() => _feed.CheckAsync(UpdateFeed.Current, Token));
    }

    private UpdateRelease Prepare(string scenario)
    {
        File.WriteAllBytes(Path.Combine(_folder, "DsControl.Desktop.exe"), Desktop);
        File.WriteAllBytes(Path.Combine(_folder, "DsControl.Service.exe"), scenario == "base" ? Desktop : Service);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x31445344);
        foreach (var id in new byte[] { 1, 2 })
        {
            writer.Write(id);
            writer.Write(80);
            writer.Write(scenario == "range" ? -1 : 0);
        }
        writer.Write((byte)0);
        writer.Write(1);
        writer.Write(scenario == "target" ? (byte)0 : (byte)42);
        var bytes = stream.ToArray();
        var patch = new DeltaInfo("1.0.9", Hash(Desktop), Hash(Service), bytes.Length, Hash(bytes));
        var release = new UpdateRelease("2.1.0", "更新", Package.Length, Hash(Package), patch);
        if (scenario != "404") _assets[release.Patch] = scenario == "hash" ? new byte[bytes.Length] : bytes;
        _assets[release.Installer] = Package;
        return release;
    }

    private Task<string> Download(UpdateRelease release) =>
        _download.PrepareAsync(release, new Progress<string>(), new Progress<double>(), Token);

    [Theory]
    [InlineData("valid", 1)]
    [InlineData("base", 1)]
    [InlineData("hash", 2)]
    [InlineData("range", 2)]
    [InlineData("target", 2)]
    [InlineData("404", 2)]
    public async Task Reconstruct_exact_msi_or_fall_back_to_verified_full_package(string scenario, int count)
    {
        var release = Prepare(scenario);
        var path = await Download(release);
        File.ReadAllBytes(path).Should().Equal(Package);
        _requests.Should().HaveCount(count);
        _requests.Last().AbsolutePath.Should().Be("/ShuaiJustin/DsControl/releases/download/v2.1.0/" +
            (scenario == "valid" ? release.Patch : release.Installer));
        Directory.GetFiles(_folder, "*.part*").Should().BeEmpty();
        (await Download(release)).Should().Be(path);
        _requests.Should().HaveCount(count);
    }

    [Fact]
    public async Task Cancellation_cannot_start_a_fallback_or_leave_an_installer()
    {
        var release = Prepare("valid");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var http = new HttpClient(new Handler(uri =>
        {
            _requests.Add(uri);
            cts.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        var download = new UpdateDownload(new UpdateFeed(http), _folder, _folder, new Version(1, 0, 9));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            download.PrepareAsync(release, new Progress<string>(), new Progress<double>(), cts.Token));
        _requests.Should().ContainSingle();
        Directory.GetFiles(_folder, "*.msi").Should().BeEmpty();
        Directory.GetFiles(_folder, "*.part*").Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(161)]
    [InlineData(162)]
    public async Task Invalid_full_package_never_becomes_installable(int size)
    {
        var release = Prepare("base");
        _assets[release.Installer] = new byte[size];
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(release));
        Directory.GetFiles(_folder, "*.msi").Should().BeEmpty();
        Directory.GetFiles(_folder, "*.part*").Should().BeEmpty();
    }

    [Fact]
    public async Task Installer_handoff_checks_again_and_uses_interactive_system_installer()
    {
        var release = Prepare("valid");
        var path = await Download(release);
        using (var pending = await PendingInstall.VerifyAsync(path, release, Token))
        {
            pending.StartInfo.FileName.Should().Be(Path.Combine(Environment.SystemDirectory, "msiexec.exe"));
            pending.StartInfo.ArgumentList.Should().Equal("/i", path, "/norestart");
            Assert.Throws<IOException>(() => File.WriteAllBytes(path, Package));
        }
        File.WriteAllBytes(path, new byte[Package.Length]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PendingInstall.VerifyAsync(path, release, Token));
    }

    public void Dispose()
    {
        _http.Dispose();
        _publisher.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}
