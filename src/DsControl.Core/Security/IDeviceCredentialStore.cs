namespace DsControl.Core.Security;

public interface IDeviceCredentialStore
{
    Task WriteAsync(
        string target,
        string username,
        string password,
        CancellationToken cancellationToken);

    Task<string?> ReadPasswordAsync(string target, CancellationToken cancellationToken);

    Task DeleteAsync(string target, CancellationToken cancellationToken);
}
