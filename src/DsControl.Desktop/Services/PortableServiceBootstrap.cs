using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DsControl.Desktop.Services;

public interface IPortableServiceBootstrap
{
    /// <summary>
    /// When the local named-pipe service is down, start a co-located portable
    /// DsControl.Service.exe if one is found next to the desktop client.
    /// Returns true when a process was started (caller should retry connect).
    /// </summary>
    bool TryStart(out string? detail);
}

/// <summary>
/// Portable layout support:
/// - same folder as Desktop.exe
/// - sibling service\ folder (publish output)
/// - parent service\ folder
/// Does not install a Windows service and does not stop the process on exit.
/// </summary>
public sealed class PortableServiceBootstrap : IPortableServiceBootstrap
{
    public static readonly string ServiceFileName = "DsControl.Service.exe";

    private readonly Func<string> _baseDirectory;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, ProcessStartInfo, Process?> _startProcess;
    private readonly Func<string, bool> _isProcessRunning;
    private readonly Func<bool> _isServiceRegistered;

    public PortableServiceBootstrap()
        : this(
            ResolveHostDirectory,
            File.Exists,
            static (path, info) => Process.Start(info),
            static name => Process.GetProcessesByName(name).Length > 0,
            static () =>
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DsControl Service");
                return key is not null;
            })
    {
    }

    private static string ResolveHostDirectory()
    {
        // Single-file publish: ProcessPath points at the host EXE; BaseDirectory can be an extract dir.
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var dir = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return dir;
            }
        }

        return AppContext.BaseDirectory;
    }

    public PortableServiceBootstrap(
        Func<string> baseDirectory,
        Func<string, bool> fileExists,
        Func<string, ProcessStartInfo, Process?> startProcess,
        Func<string, bool> isProcessRunning,
        Func<bool> isServiceRegistered)
    {
        _baseDirectory = baseDirectory ?? throw new ArgumentNullException(nameof(baseDirectory));
        _fileExists = fileExists ?? throw new ArgumentNullException(nameof(fileExists));
        _startProcess = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
        _isProcessRunning = isProcessRunning ?? throw new ArgumentNullException(nameof(isProcessRunning));
        _isServiceRegistered = isServiceRegistered ?? throw new ArgumentNullException(nameof(isServiceRegistered));
    }

    public bool TryStart(out string? detail)
    {
        // MSI also places both executables together. A stopped installed service must not
        // be replaced by a scheduler running as the interactive user.
        try
        {
            if (_isServiceRegistered())
            {
                detail = "windows-service-registered";
                return false;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            detail = "service-status-unavailable";
            return false;
        }

        if (_isProcessRunning("DsControl.Service"))
        {
            detail = "service-process-already-running";
            return false;
        }

        var path = ResolveServicePath();
        if (path is null)
        {
            detail = "portable-service-not-found";
            return false;
        }

        var workingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory;
        var info = new ProcessStartInfo
        {
            FileName = path,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        try
        {
            var process = _startProcess(path, info);
            if (process is null)
            {
                detail = "portable-service-start-failed";
                return false;
            }

            detail = path;
            return true;
        }
        catch (Exception)
        {
            detail = "portable-service-start-failed";
            return false;
        }
    }

    public string? ResolveServicePath()
    {
        var baseDir = _baseDirectory();
        foreach (var candidate in CandidatePaths(baseDir))
        {
            if (_fileExists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    public static IEnumerable<string> CandidatePaths(string baseDirectory)
    {
        yield return Path.Combine(baseDirectory, ServiceFileName);
        yield return Path.Combine(baseDirectory, "service", ServiceFileName);
        var parent = Directory.GetParent(baseDirectory)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            yield return Path.Combine(parent, "service", ServiceFileName);
            yield return Path.Combine(parent, ServiceFileName);
        }
    }
}
