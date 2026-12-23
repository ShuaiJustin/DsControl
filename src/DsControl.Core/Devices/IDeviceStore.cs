namespace DsControl.Core.Devices;

public sealed class DeviceStoreConflictException : Exception
{
    public DeviceStoreConflictException()
        : base("The device configuration conflicts with an existing device.")
    {
    }

    public DeviceStoreConflictException(Exception innerException)
        : base(
            "The device configuration conflicts with an existing device.",
            innerException)
    {
    }
}

public sealed record DeviceConfiguration(
    Guid Id,
    string Name,
    string Scheme,
    string Address,
    int Port,
    string Username,
    string CredentialTarget,
    int DoorNumber,
    TimeSpan Timeout,
    string? TrustedCertificateSha256,
    DeviceIdentity? Identity,
    DeviceCapabilities? Capabilities,
    bool Enabled,
    DateTimeOffset? LastConnectedAt)
{
    public DeviceEndpoint ToEndpoint() => new(
        Id,
        Name,
        new UriBuilder(Scheme, Address, Port).Uri,
        Username,
        CredentialTarget,
        DoorNumber,
        TrustedCertificateSha256,
        Timeout);
}

public interface IDeviceStore
{
    Task<DeviceConfiguration?> FindVisibleAsync(CancellationToken cancellationToken);

    Task<DeviceConfiguration?> FindByIdAsync(
        Guid id,
        CancellationToken cancellationToken);

    Task UpsertAsync(
        DeviceConfiguration device,
        CancellationToken cancellationToken);
}
