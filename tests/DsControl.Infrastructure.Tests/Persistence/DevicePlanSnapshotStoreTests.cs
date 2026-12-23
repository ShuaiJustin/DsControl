using System.Text.Json;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class DevicePlanSnapshotStoreTests
{
    [Fact]
    public async Task Snapshot_store_persists_complete_ordered_resource_payload()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var store = new EfDevicePlanSnapshotStore(scope.ContextFactory);
        var snapshot = new DevicePlanSnapshot(
            Guid.NewGuid(),
            DsControl.TestSupport.Scheduling.ScheduleFixtures.DeviceId,
            1,
            1,
            new DateTimeOffset(2026, 7, 16, 3, 0, 0, TimeSpan.Zero),
            [
                new DevicePlanResource(DevicePlanResourceKind.WeekPlan, 1, "{\"week\":1}"),
                new DevicePlanResource(DevicePlanResourceKind.DoorAssignment, 1, "{\"door\":1}")
            ]);

        await store.SaveAsync(snapshot, cancellationToken);

        var entity = await scope.Db.DevicePlanSnapshots.FindAsync(
            [snapshot.Id],
            cancellationToken);
        entity.Should().NotBeNull();
        entity!.DeviceId.Should().Be(snapshot.DeviceId);
        entity.DoorNumber.Should().Be(1);
        entity.CapturedAt.Should().Be(snapshot.CapturedAt);
        var restored = JsonSerializer.Deserialize<DevicePlanSnapshot>(entity.PayloadJson);
        restored.Should().BeEquivalentTo(snapshot, options => options.WithStrictOrdering());
    }
}
