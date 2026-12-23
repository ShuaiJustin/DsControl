namespace DsControl.Core.Devices;

public interface IHikvisionGateway
{
    Task<string> ObserveCertificateSha256Async(
        DeviceEndpoint endpoint,
        CancellationToken cancellationToken);

    Task<(DeviceIdentity Identity, DeviceCapabilities Capabilities)> ProbeAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken);

    Task<DoorStatus> GetDoorStatusAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken);

    Task<GatewayCommandResult> ExecuteAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset? validUntilUtc = null);
}
