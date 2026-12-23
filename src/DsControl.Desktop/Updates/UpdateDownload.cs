using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace DsControl.Desktop.Updates;

internal sealed class UpdateDownload(UpdateFeed feed, string cache, string installed, Version current)
{
    public static UpdateDownload ForUser(UpdateFeed feed) => new(feed,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DsControl", "Updates"),
        AppContext.BaseDirectory,
        UpdateFeed.Current);

    public async Task<string> PrepareAsync(UpdateRelease release, IProgress<string> status,
        IProgress<double> progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Version.Parse(release.Version) <= current) throw new InvalidDataException("Outdated release.");
        Directory.CreateDirectory(cache);
        var output = Path.Combine(cache, release.Installer);
        var temp = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            status.Report("正在检查本机安装包…");
            if (File.Exists(output) && await MatchesAsync(output, release.Size, release.Sha256, cancellation))
                return output;
            var patched = false;
            if (release.Delta is { } delta && delta.From == current.ToString(3))
            {
                try
                {
                    patched = await TryPatchAsync(delta, release, temp, status, progress, cancellation);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or HttpRequestException or OperationCanceledException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    File.Delete(temp);
                }
            }
            if (!patched)
            {
                cancellation.ThrowIfCancellationRequested();
                status.Report("正在下载完整安装包…");
                progress.Report(0);
                await feed.DownloadAsync(release.Version, release.Installer, temp, release.Size, progress, cancellation);
                status.Report("正在校验安装包…");
                if (!await MatchesAsync(temp, release.Size, release.Sha256, cancellation))
                    throw new InvalidDataException("Installer hash mismatch.");
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, output, overwrite: true);
            return output;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private async Task<bool> TryPatchAsync(DeltaInfo delta, UpdateRelease release, string temp,
        IProgress<string> status, IProgress<double> progress, CancellationToken cancellation)
    {
        var desktopPath = Path.Combine(installed, "DsControl.Desktop.exe");
        var servicePath = Path.Combine(installed, "DsControl.Service.exe");
        if (!File.Exists(desktopPath) || !File.Exists(servicePath)) return false;
        await using var desktop = File.OpenRead(desktopPath);
        await using var service = File.OpenRead(servicePath);
        if (!await MatchesAsync(desktop, delta.DesktopSha256, cancellation) ||
            !await MatchesAsync(service, delta.ServiceSha256, cancellation))
            return false;
        var patch = temp + ".delta";
        try
        {
            status.Report("正在下载增量包…");
            await feed.DownloadAsync(release.Version, release.Patch, patch, delta.Size, progress, cancellation);
            await using var file = File.OpenRead(patch);
            if (file.Length != delta.Size || !await MatchesAsync(file, delta.Sha256, cancellation))
                throw new InvalidDataException("Patch hash mismatch.");
            status.Report("正在还原并校验安装包…");
            file.Position = 0;
            await Task.Run(() =>
            {
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
                DeltaPatch.Apply(desktop, service, file, output, release.Size, cancellation);
            }, cancellation);
            if (!await MatchesAsync(temp, release.Size, release.Sha256, cancellation))
                throw new InvalidDataException("Reconstructed package mismatch.");
            return true;
        }
        finally
        {
            File.Delete(patch);
        }
    }

    private static async Task<bool> MatchesAsync(string path, long size, string hash, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(path);
        return stream.Length == size && await MatchesAsync(stream, hash, cancellation);
    }

    private static async Task<bool> MatchesAsync(FileStream stream, string hash, CancellationToken cancellation) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)).Equals(hash, StringComparison.OrdinalIgnoreCase);
}

// Keep a read lock from the final verification through hand-off to Windows Installer.
internal sealed class PendingInstall : IDisposable
{
    private readonly FileStream _file;
    private PendingInstall(FileStream file) => _file = file;

    public static async Task<PendingInstall> VerifyAsync(string path, UpdateRelease release, CancellationToken cancellation)
    {
        var file = File.OpenRead(path);
        try
        {
            if (!Path.GetFileName(path).Equals(release.Installer, StringComparison.Ordinal) ||
                Version.Parse(release.Version) <= UpdateFeed.Current || file.Length != release.Size ||
                !Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation))
                    .Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installer changed.");
            return new PendingInstall(file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal ProcessStartInfo StartInfo => new(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
    {
        UseShellExecute = false,
        WorkingDirectory = Environment.SystemDirectory,
        ArgumentList = { "/i", _file.Name, "/norestart" },
    };

    public void Start()
    {
        using var process = Process.Start(StartInfo) ?? throw new InvalidOperationException();
    }

    public void Dispose() => _file.Dispose();
}
