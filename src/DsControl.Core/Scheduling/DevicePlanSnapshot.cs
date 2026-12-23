namespace DsControl.Core.Scheduling;

public sealed record DevicePlanSnapshot(
    Guid Id,
    Guid DeviceId,
    int DoorNumber,
    int PlanNumber,
    DateTimeOffset CapturedAt,
    IReadOnlyList<DevicePlanResource> Resources);

public interface IDevicePlanSnapshotStore
{
    Task SaveAsync(
        DevicePlanSnapshot snapshot,
        CancellationToken cancellationToken);
}
