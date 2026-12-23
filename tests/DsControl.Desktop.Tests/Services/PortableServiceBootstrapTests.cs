using System.Diagnostics;
using System.IO;
using DsControl.Desktop.Services;
using FluentAssertions;

namespace DsControl.Desktop.Tests.Services;

public sealed class PortableServiceBootstrapTests
{
    [Fact]
    public void ResolveServicePath_prefers_same_directory()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dscontrol-portable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var servicePath = Path.Combine(baseDir, "DsControl.Service.exe");
        File.WriteAllBytes(servicePath, new byte[] { 0 });
        try
        {
            var bootstrap = new PortableServiceBootstrap(
                () => baseDir,
                File.Exists,
                static (_, _) => null,
                static _ => false, static () => false);

            bootstrap.ResolveServicePath().Should().Be(Path.GetFullPath(servicePath));
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveServicePath_finds_sibling_service_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "dscontrol-portable-" + Guid.NewGuid().ToString("N"));
        var desktopDir = Path.Combine(root, "desktop");
        var serviceDir = Path.Combine(root, "service");
        Directory.CreateDirectory(desktopDir);
        Directory.CreateDirectory(serviceDir);
        var servicePath = Path.Combine(serviceDir, "DsControl.Service.exe");
        File.WriteAllBytes(servicePath, new byte[] { 0 });
        try
        {
            var bootstrap = new PortableServiceBootstrap(
                () => desktopDir,
                File.Exists,
                static (_, _) => null,
                static _ => false, static () => false);

            bootstrap.ResolveServicePath().Should().Be(Path.GetFullPath(servicePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryStart_starts_process_when_service_missing()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "dscontrol-portable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var servicePath = Path.Combine(baseDir, "DsControl.Service.exe");
        File.WriteAllBytes(servicePath, new byte[] { 0 });
        ProcessStartInfo? captured = null;
        try
        {
            var bootstrap = new PortableServiceBootstrap(
                () => baseDir,
                File.Exists,
                (_, info) =>
                {
                    captured = info;
                    return new Process();
                },
                static _ => false, static () => false);

            bootstrap.TryStart(out var detail).Should().BeTrue();
            detail.Should().Be(Path.GetFullPath(servicePath));
            captured.Should().NotBeNull();
            captured!.FileName.Should().Be(Path.GetFullPath(servicePath));
            captured.CreateNoWindow.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void TryStart_skips_when_service_process_already_running()
    {
        var bootstrap = new PortableServiceBootstrap(
            () => AppContext.BaseDirectory,
            static _ => true,
            static (_, _) => throw new InvalidOperationException("should not start"),
            static _ => true, static () => false);

        bootstrap.TryStart(out var detail).Should().BeFalse();
        detail.Should().Be("service-process-already-running");
    }

    [Theory]
    [InlineData(true, "windows-service-registered")]
    [InlineData(false, "service-status-unavailable")]
    public void Never_launch_a_portable_service_when_installed_or_unknown(bool registered, string expected)
    {
        var bootstrap = new PortableServiceBootstrap(
            () => AppContext.BaseDirectory, static _ => true,
            static (_, _) => throw new InvalidOperationException("should not start"),
            static _ => false, () => registered ? true : throw new UnauthorizedAccessException());
        bootstrap.TryStart(out var detail).Should().BeFalse();
        detail.Should().Be(expected);
    }
}
