using System.Security.Cryptography;
using System.Text;

namespace DsControl.Infrastructure.Security;

/// <summary>
/// Owns the one-time credential that authorizes creation of the first administrator.
/// </summary>
public interface IBootstrapTokenStore
{
    string TokenPath { get; }

    /// <summary>
    /// Creates the credential when it is missing, or replaces a credential that existed before
    /// this process secured the containing directory (a pre-existing file cannot be trusted:
    /// anyone with prior write access could have planted a value they know). Must only run
    /// after the directory has been protected. Returns false when an untrusted credential was
    /// replaced, true when the existing or freshly written credential is trusted.
    /// </summary>
    Task<bool> EnsureTrustedAsync(CancellationToken cancellationToken);

    bool Matches(string? candidate);

    void Delete();
}

public sealed class FileBootstrapTokenStore : IBootstrapTokenStore
{
    private const int TokenByteLength = 32;
    private const int TokenHexLength = TokenByteLength * 2;

    private readonly string _path;
    private string? _trustedToken;

    public FileBootstrapTokenStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    public string TokenPath => _path;

    public async Task<bool> EnsureTrustedAsync(CancellationToken cancellationToken)
    {
        // A credential this process created (or re-read and validated after creation) is held
        // in memory; Matches never re-establishes trust from a mutable path.
        if (_trustedToken is not null && File.Exists(_path))
        {
            return true;
        }

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Anything found on disk is untrusted: it predates this process's ACL work, so the
        // only safe move is to overwrite it with a fresh random value under the new ACL.
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenByteLength));
        await using (var stream = new FileStream(
            _path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(token), cancellationToken);
        }

        _trustedToken = token;
        return false;
    }

    public bool Matches(string? candidate)
    {
        if (_trustedToken is null || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(_trustedToken),
            Encoding.UTF8.GetBytes(candidate.Trim()));
    }

    public void Delete()
    {
        _trustedToken = null;
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
            // A stale credential is harmless once an administrator exists: bootstrap is refused.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above; the caller cannot create a second administrator.
        }
    }
}
