namespace DsControl.Contracts;

/// <summary>
/// Well-known location of the one-time bootstrap credential that authorizes creation of the
/// first administrator. The service writes the file with a DACL that grants only the service
/// identity, SYSTEM and BUILTIN\Administrators, so the request that consumes it proves the
/// caller could already act as a local administrator. This is what stops an arbitrary local
/// user from claiming the administrator account before the operator does.
/// </summary>
public static class BootstrapTokenFile
{
    public const string FileName = "bootstrap.token";

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DsControl");

    public static string DefaultPath => Path.Combine(DefaultDirectory, FileName);

    /// <summary>
    /// Reads the bootstrap credential. Returns <see langword="null"/> when the file is missing
    /// or unreadable, which is the expected outcome for a caller without administrator rights.
    /// </summary>
    public static string? TryRead(string? path = null)
    {
        try
        {
            var file = path ?? DefaultPath;
            if (!File.Exists(file))
            {
                return null;
            }

            var value = File.ReadAllText(file).Trim();
            return value.Length == 0 ? null : value;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
