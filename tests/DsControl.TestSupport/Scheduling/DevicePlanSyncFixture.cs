using DsControl.Core.Auditing;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Time;

namespace DsControl.TestSupport.Scheduling;

public sealed class DevicePlanSyncFixture
{
    private DevicePlanSyncFixture(
        bool readbackMismatch,
        bool snapshotFails = false,
        DevicePlanResourceKind? failWriteKind = null,
        DevicePlanResourceKind? failRestoreKind = null,
        ScheduleDefinition? schedule = null,
        bool freeSlot = false,
        bool incompleteFreeSlotSnapshot = false)
    {
        Schedule = schedule ?? ScheduleFixtures.WeekdaysOpen0830To1800(
            mode: ExecutionMode.Device);
        Gateway = new RecordingDevicePlanGateway(
            readbackMismatch,
            failWriteKind,
            failRestoreKind,
            freeSlot,
            incompleteFreeSlotSnapshot);
        Snapshots = new RecordingDevicePlanSnapshotStore(Gateway.Events);
        Snapshots.Fail = snapshotFails;
        Audit = new AuditLogDouble();
        Alerts = new InMemoryScheduleAlertStore();
        Service = new DevicePlanSyncService(
            Gateway,
            Snapshots,
            Audit,
            Alerts,
            new DeviceOperationLock(),
            new FakeTimeProvider(
                new DateTimeOffset(2026, 7, 16, 2, 0, 0, TimeSpan.Zero)));
    }

    public ScheduleDefinition Schedule { get; }

    public RecordingDevicePlanGateway Gateway { get; }

    public RecordingDevicePlanSnapshotStore Snapshots { get; }

    public AuditLogDouble Audit { get; }

    public InMemoryScheduleAlertStore Alerts { get; }

    public DevicePlanSyncService Service { get; }

    public static DevicePlanSyncFixture SingleOccupiedNonDsControlSlot() => new(false);

    public static DevicePlanSyncFixture ReadbackMismatch() => new(true);

    public static DevicePlanSyncFixture Successful() => new(false);

    public static DevicePlanSyncFixture ForSchedule(ScheduleDefinition schedule) => new(
        readbackMismatch: false,
        schedule: schedule);

    public static DevicePlanSyncFixture SnapshotFails() => new(false, snapshotFails: true);

    public static DevicePlanSyncFixture WriteFails(DevicePlanResourceKind kind) =>
        new(false, failWriteKind: kind);

    public static DevicePlanSyncFixture FreeSlotWriteFails(DevicePlanResourceKind kind) =>
        new(false, failWriteKind: kind, freeSlot: true);

    public static DevicePlanSyncFixture IncompleteFreeSlotSnapshot() =>
        new(false,
            failWriteKind: DevicePlanResourceKind.Template,
            freeSlot: true,
            incompleteFreeSlotSnapshot: true);

    public static DevicePlanSyncFixture FreeSlotWriteFails(
        DevicePlanResourceKind kind,
        ScheduleDefinition schedule) =>
        new(false, failWriteKind: kind, schedule: schedule, freeSlot: true);

    public static DevicePlanSyncFixture RollbackFails() => new(
        readbackMismatch: true,
        failRestoreKind: DevicePlanResourceKind.Template);
}

public sealed class RecordingDevicePlanGateway(
    bool readbackMismatch,
    DevicePlanResourceKind? failWriteKind,
    DevicePlanResourceKind? failRestoreKind,
    bool freeSlot = false,
    bool incompleteFreeSlotSnapshot = false) : IDevicePlanGateway
{
    private readonly IReadOnlyList<DevicePlanResource> _existing = Resources("existing");
    private readonly IReadOnlyList<DevicePlanResource> _desired = Resources("desired");
    private DevicePlanResourceKind? _cancelOnWriteKind;
    private CancellationTokenSource? _cancellationSource;

    public List<string> Events { get; } = [];

    public List<DevicePlanResource> WriteCalls { get; } = [];

    public List<DevicePlanResource> ReadCalls { get; } = [];

    public List<DevicePlanResource> RestoreCalls { get; } = [];

    public List<DevicePlanResource> ClearCalls { get; } = [];

    public List<ScheduleDefinition> DesiredScheduleRequests { get; } = [];

    public List<ScheduleDefinition> UnassignCalls { get; } = [];

    public bool UnassignSucceeds { get; set; } = true;

    public string TemplateName { get; set; } = "Existing device plan";

    public DevicePlanInventory? InventoryOverride { get; set; }

    public Action<DevicePlanResource>? ReadObserver { get; set; }

    public bool OmitHolidayResources { get; set; }

    public DevicePlanGatewayException? WriteFailure { get; set; }

    public DevicePlanGatewayException? RestoreFailure { get; set; }

    public DevicePlanGatewayException? ClearFailure { get; set; }

    public DevicePlanGatewayException? ReadFailure { get; set; }

    public CancellationTokenSource? CancelOnReadSource { get; set; }

    public DevicePlanResourceKind? CancelOnReadKind { get; set; }

    public void CancelOnWrite(
        DevicePlanResourceKind kind,
        CancellationTokenSource cancellationSource)
    {
        _cancelOnWriteKind = kind;
        _cancellationSource = cancellationSource;
    }

    public Task<DevicePlanInventory> InspectAsync(
        Guid deviceId,
        int doorNumber,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Events.Add("inspect");
        return Task.FromResult(InventoryOverride ?? new DevicePlanInventory(
            DeviceScheduleLimits.Hikvision341,
            [new DevicePlanSlot(
                1,
                freeSlot ? string.Empty : TemplateName,
                incompleteFreeSlotSnapshot
                    ? _existing.Where(resource => resource.Kind is
                        DevicePlanResourceKind.WeekPlan or
                        DevicePlanResourceKind.DoorAssignment).ToArray()
                    : freeSlot
                        ? _existing.Where(resource => resource.Kind is
                            DevicePlanResourceKind.WeekPlan or
                            DevicePlanResourceKind.Template or
                            DevicePlanResourceKind.DoorAssignment).ToArray()
                        : _existing)], AssignedPlanNumber: freeSlot ? 0 : 1));
    }

    public Task<IReadOnlyList<DevicePlanResource>> CreateDesiredResourcesAsync(
        ScheduleDefinition schedule,
        int planNumber,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DesiredScheduleRequests.Add(schedule);
        var desired = (freeSlot && schedule.Holidays.Count == 0) || OmitHolidayResources
            ? _desired.Where(resource => resource.Kind is
                DevicePlanResourceKind.WeekPlan or
                DevicePlanResourceKind.Template or
                DevicePlanResourceKind.DoorAssignment).ToArray()
            : _desired;
        return Task.FromResult<IReadOnlyList<DevicePlanResource>>(desired);
    }

    public Task<(DevicePlanResource? Snapshot, bool RequiresAdoption)> InspectUnreferencedAsync(
        Guid deviceId, DevicePlanResource target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // This simulated device only contains the entries returned in its inventory.
        return Task.FromResult<(DevicePlanResource?, bool)>((null, false));
    }

    public Task WriteAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteCalls.Add(resource);
        Events.Add("write:" + resource.Kind);
        if (resource.Kind == _cancelOnWriteKind)
        {
            _cancellationSource!.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (resource.Kind == WriteFailure?.ResourceKind)
        {
            throw WriteFailure;
        }

        if (resource.Kind == failWriteKind)
        {
            throw new InvalidOperationException("synthetic write failure");
        }

        return Task.CompletedTask;
    }

    public Task<DevicePlanResource> ReadAsync(
        Guid deviceId,
        DevicePlanResource expected,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadCalls.Add(expected);
        ReadObserver?.Invoke(expected);
        Events.Add("read:" + expected.Kind);
        if (expected.Kind == CancelOnReadKind)
        {
            CancelOnReadSource!.Cancel();
        }

        if (expected.Kind == ReadFailure?.ResourceKind)
        {
            throw ReadFailure;
        }

        var result = readbackMismatch && expected.Kind == DevicePlanResourceKind.Template
            ? expected with { CanonicalPayload = "mismatch" }
            : expected;
        return Task.FromResult(result);
    }

    public Task RestoreAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RestoreCalls.Add(resource);
        Events.Add("restore:" + resource.Kind);
        if (resource.Kind == RestoreFailure?.ResourceKind)
        {
            throw RestoreFailure;
        }

        if (resource.Kind == failRestoreKind)
        {
            throw new InvalidOperationException("synthetic restore failure");
        }

        return Task.CompletedTask;
    }

    public Task ClearAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ClearCalls.Add(resource);
        Events.Add("clear:" + resource.Kind);
        if (resource.Kind == ClearFailure?.ResourceKind)
        {
            throw ClearFailure;
        }

        return Task.CompletedTask;
    }

    public Task<bool> UnassignOwnedAsync(
        ScheduleDefinition schedule,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UnassignCalls.Add(schedule);
        Events.Add("unassign");
        return Task.FromResult(UnassignSucceeds);
    }

    private static IReadOnlyList<DevicePlanResource> Resources(string prefix) =>
    [
        new(DevicePlanResourceKind.WeekPlan, 1, prefix + ":week"),
        new(DevicePlanResourceKind.HolidayPlan, 1, prefix + ":holiday"),
        new(DevicePlanResourceKind.HolidayGroup, 1, prefix + ":group"),
        new(DevicePlanResourceKind.Template, 1, prefix + ":template"),
        new(DevicePlanResourceKind.DoorAssignment, 1, prefix + ":door")
    ];
}

public sealed class RecordingDevicePlanSnapshotStore(List<string> events)
    : IDevicePlanSnapshotStore
{
    public List<DevicePlanSnapshot> Snapshots { get; } = [];

    public bool Fail { get; set; }

    public Task SaveAsync(
        DevicePlanSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        events.Add("snapshot");
        if (Fail)
        {
            throw new InvalidOperationException("synthetic snapshot failure");
        }

        Snapshots.Add(snapshot);
        return Task.CompletedTask;
    }
}
