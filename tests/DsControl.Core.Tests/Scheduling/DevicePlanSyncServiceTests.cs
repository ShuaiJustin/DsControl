using System.Text;
using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Core.Tests.Scheduling;

public sealed class DevicePlanSyncServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disabling_uses_owned_unassignment_and_never_writes_active_resources(bool succeeds)
    {
        var fixture = DevicePlanSyncFixture.ForSchedule(
            ScheduleFixtures.WeekdaysOpen0830To1800(mode: ExecutionMode.Device) with { Enabled = false });
        fixture.Gateway.UnassignSucceeds = succeeds;

        var result = await fixture.Service.SyncAsync(fixture.Schedule, false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(succeeds ? ScheduleSyncState.Disabled : ScheduleSyncState.OutOfSync);
        fixture.Gateway.UnassignCalls.Should().ContainSingle();
        fixture.Gateway.WriteCalls.Should().BeEmpty();
        fixture.Gateway.DesiredScheduleRequests.Should().BeEmpty();
        if (!succeeds) result.SafeError.Should().Be(DevicePlanSyncService.UnassignFailedError);
    }

    [Fact]
    public async Task Temporary_override_updates_owned_assigned_slot_instead_of_free_slot()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.InventoryOverride = new DevicePlanInventory(new DeviceScheduleLimits(8, 1, 2),
            [new DevicePlanSlot(1, string.Empty, []), new DevicePlanSlot(2,
                DevicePlanOwnership.CreateName(fixture.Schedule.Id, "Owned", 100), [])], AssignedPlanNumber: 2);

        var result = await fixture.Service.SyncAsync(fixture.Schedule, false,
            TestContext.Current.CancellationToken, requireOwnedAssignment: true);

        result.State.Should().Be(ScheduleSyncState.Synced);
        result.PlanNumber.Should().Be(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Temporary_override_rejects_unknown_or_disabled_binding(int? assigned)
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.InventoryOverride = new DevicePlanInventory(DeviceScheduleLimits.Hikvision341,
            [new DevicePlanSlot(1, DevicePlanOwnership.CreateName(fixture.Schedule.Id, "Owned", 100), [])], assigned);

        var result = await fixture.Service.SyncAsync(fixture.Schedule, false,
            TestContext.Current.CancellationToken, requireOwnedAssignment: true);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        result.SafeError.Should().Be(DevicePlanSyncService.AssignmentChangedError);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Temporary_override_cannot_rebind_a_foreign_door_assignment(bool freeSlot)
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.InventoryOverride = new DevicePlanInventory(
            new DeviceScheduleLimits(8, 1, 2),
            [new DevicePlanSlot(1, freeSlot ? string.Empty
                : DevicePlanOwnership.CreateName(fixture.Schedule.Id, "Owned", 100), []),
             new DevicePlanSlot(2, "Other controller plan", [])], AssignedPlanNumber: 2);

        var result = await fixture.Service.SyncAsync(fixture.Schedule, false,
            TestContext.Current.CancellationToken, requireOwnedAssignment: true);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
        fixture.Snapshots.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public void Compact_device_owner_name_fits_limit_and_preserves_identity()
    {
        var scheduleId = Guid.Parse("6ad8ec11-ec59-4a54-a972-8ea695105863");

        var name = DevicePlanOwnership.CreateName(scheduleId, "工作日开放", 32);

        Encoding.UTF8.GetByteCount(name).Should().BeLessThanOrEqualTo(32);
        DevicePlanOwnership.IsOwned(name).Should().BeTrue();
        DevicePlanOwnership.IsOwnedBy(scheduleId, name).Should().BeTrue();
        DevicePlanOwnership.IsOwnedBy(Guid.NewGuid(), name).Should().BeFalse();
        DevicePlanOwnership.IsOwnedBy(
            scheduleId,
            $"DsControl:{scheduleId:N}:legacy")
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task Assigned_template_without_a_name_still_requires_adoption()
    {
        var fixture = DevicePlanSyncFixture.SingleOccupiedNonDsControlSlot();
        fixture.Gateway.TemplateName = " ";

        var result = await fixture.Service.SyncAsync(fixture.Schedule, false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.PendingAdoption);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
        fixture.Snapshots.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task Moving_a_foreign_assignment_to_a_free_slot_requires_adoption()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.InventoryOverride = new DevicePlanInventory(new DeviceScheduleLimits(8, 1, 2),
            [new DevicePlanSlot(1, "Other plan", []), new DevicePlanSlot(2, string.Empty, [])], 1);

        var result = await fixture.Service.SyncAsync(fixture.Schedule, false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.PendingAdoption);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DevicePlanResourceKind.HolidayGroup, false)]
    [InlineData(DevicePlanResourceKind.HolidayPlan, false)]
    [InlineData(DevicePlanResourceKind.HolidayGroup, true)]
    [InlineData(DevicePlanResourceKind.HolidayPlan, true)]
    public async Task Shared_holiday_resources_require_explicit_adoption_and_block_temporary_overrides(
        DevicePlanResourceKind kind, bool temporary)
    {
        var fixture = DevicePlanSyncFixture.Successful();
        var shared = new DevicePlanResource(kind, 1, "shared");
        fixture.Gateway.InventoryOverride = new DevicePlanInventory(new DeviceScheduleLimits(8, 1, 2),
            [new DevicePlanSlot(1, DevicePlanOwnership.CreateName(fixture.Schedule.Id, "Owned", 100), [shared]),
             new DevicePlanSlot(2, "Other controller plan", [shared])], AssignedPlanNumber: 1);

        var result = await fixture.Service.SyncAsync(fixture.Schedule, adoptionConfirmed: temporary,
            TestContext.Current.CancellationToken, requireOwnedAssignment: temporary);

        result.State.Should().Be(temporary ? ScheduleSyncState.OutOfSync : ScheduleSyncState.PendingAdoption);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
        fixture.Snapshots.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task Single_occupied_slot_requires_adoption_before_any_write()
    {
        var fixture = DevicePlanSyncFixture.SingleOccupiedNonDsControlSlot();

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.PendingAdoption);
        result.PlanNumber.Should().Be(1);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
        fixture.Gateway.RestoreCalls.Should().BeEmpty();
        fixture.Snapshots.Snapshots.Should().BeEmpty();
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Readback_mismatch_restores_snapshot_in_reverse_dependency_order()
    {
        var fixture = DevicePlanSyncFixture.ReadbackMismatch();

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        result.SafeError.Should().Be("DEVICE_PLAN_READBACK_MISMATCH");
        fixture.Gateway.Events.Take(2).Should().Equal("inspect", "snapshot");
        fixture.Gateway.WriteCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.HolidayPlan,
            DevicePlanResourceKind.HolidayGroup,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.DoorAssignment);
        fixture.Gateway.RestoreCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.DoorAssignment,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.HolidayGroup,
            DevicePlanResourceKind.HolidayPlan,
            DevicePlanResourceKind.WeekPlan);
        fixture.Snapshots.Snapshots.Should().ContainSingle();
        fixture.Alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(DevicePlanSyncService.OutOfSyncAlertCode);
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Matching_readback_marks_schedule_synced_without_restore()
    {
        var fixture = DevicePlanSyncFixture.Successful();

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.Synced);
        result.SafeError.Should().BeNull();
        fixture.Snapshots.Snapshots.Should().ContainSingle();
        fixture.Gateway.WriteCalls.Should().HaveCount(5);
        fixture.Gateway.ReadCalls.Should().HaveCount(5);
        fixture.Gateway.RestoreCalls.Should().BeEmpty();
        fixture.Alerts.Active.Should().BeEmpty();
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Successful_sync_is_not_changed_to_failure_when_audit_append_fails()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Audit.AppendException = new InvalidOperationException("audit unavailable");

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.Synced);
        fixture.Gateway.WriteCalls.Should().HaveCount(5);
    }

    [Fact]
    public async Task Successful_unassign_is_not_changed_to_failure_when_audit_append_fails()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Audit.AppendException = new InvalidOperationException("audit unavailable");

        var result = await fixture.Service.UnassignAsync(
            fixture.Schedule,
            TestContext.Current.CancellationToken);

        result.Should().BeTrue();
        fixture.Gateway.UnassignCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task Sync_excludes_expired_holidays_from_device_payload()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(
            mode: ExecutionMode.Device) with
        {
            Holidays =
            [
                ClosedHoliday(new DateOnly(2026, 7, 15)),
                ClosedHoliday(new DateOnly(2026, 7, 16)),
                ClosedHoliday(new DateOnly(2026, 7, 17))
            ]
        };
        var fixture = DevicePlanSyncFixture.ForSchedule(schedule);

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.Synced);
        fixture.Gateway.DesiredScheduleRequests.Should().ContainSingle();
        fixture.Gateway.DesiredScheduleRequests[0].Holidays
            .Select(holiday => holiday.BeginDate)
            .Should().Equal(
                new DateOnly(2026, 7, 16),
                new DateOnly(2026, 7, 17));
        fixture.Schedule.Holidays.Should().HaveCount(3);
    }

    [Fact]
    public async Task Snapshot_failure_prevents_first_write_and_returns_safe_failure()
    {
        var fixture = DevicePlanSyncFixture.SnapshotFails();

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        result.SafeError.Should().Be(DevicePlanSyncService.SyncFailedError);
        fixture.Gateway.WriteCalls.Should().BeEmpty();
        fixture.Gateway.RestoreCalls.Should().BeEmpty();
        fixture.Alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(DevicePlanSyncService.OutOfSyncAlertCode);
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Week_plan_write_failure_only_restores_the_attempted_resource()
    {
        var fixture = DevicePlanSyncFixture.WriteFails(DevicePlanResourceKind.WeekPlan);

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.SafeError.Should().Be(DevicePlanSyncService.SyncFailedError);
        fixture.Gateway.RestoreCalls.Select(resource => resource.Kind)
            .Should().Equal(DevicePlanResourceKind.WeekPlan);
    }

    [Fact]
    public async Task Free_slot_failure_restores_its_blank_snapshot_without_adoption()
    {
        var fixture = DevicePlanSyncFixture.FreeSlotWriteFails(
            DevicePlanResourceKind.Template);

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        fixture.Gateway.WriteCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.Template);
        fixture.Gateway.RestoreCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.WeekPlan);
    }

    [Fact]
    public async Task Free_slot_without_complete_snapshot_clears_new_resource_on_failure()
    {
        var fixture = DevicePlanSyncFixture.IncompleteFreeSlotSnapshot();

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        result.SafeError.Should().Be(DevicePlanSyncService.SyncFailedError);
        fixture.Gateway.WriteCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.Template);
        fixture.Gateway.ClearCalls.Select(resource => resource.Kind)
            .Should().Equal(DevicePlanResourceKind.Template);
        fixture.Gateway.RestoreCalls.Select(resource => resource.Kind)
            .Should().Equal(DevicePlanResourceKind.WeekPlan);
    }

    [Fact]
    public async Task Free_slot_failure_clears_new_holiday_resources()
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800(
            mode: ExecutionMode.Device) with
        {
            Holidays = [ClosedHoliday(new DateOnly(2026, 10, 1))]
        };
        var fixture = DevicePlanSyncFixture.FreeSlotWriteFails(
            DevicePlanResourceKind.Template,
            schedule);

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: false,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        fixture.Gateway.ClearCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.HolidayGroup,
            DevicePlanResourceKind.HolidayPlan);
        fixture.Gateway.RestoreCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.WeekPlan);
        fixture.Gateway.Events.Where(value =>
                value.StartsWith("restore:", StringComparison.Ordinal)
                || value.StartsWith("clear:", StringComparison.Ordinal))
            .Should().Equal(
                "restore:Template",
                "clear:HolidayGroup",
                "clear:HolidayPlan",
                "restore:WeekPlan");
    }

    [Theory]
    [InlineData(DevicePlanResourceKind.WeekPlan)]
    [InlineData(DevicePlanResourceKind.HolidayPlan)]
    [InlineData(DevicePlanResourceKind.HolidayGroup)]
    [InlineData(DevicePlanResourceKind.Template)]
    [InlineData(DevicePlanResourceKind.DoorAssignment)]
    public async Task Every_write_failure_restores_only_attempted_resources(
        DevicePlanResourceKind failingKind)
    {
        var fixture = DevicePlanSyncFixture.WriteFails(failingKind);

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        result.SafeError.Should().Be(DevicePlanSyncService.SyncFailedError);
        var orderedKinds = new[]
        {
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.HolidayPlan,
            DevicePlanResourceKind.HolidayGroup,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.DoorAssignment
        };
        var attemptedKinds = orderedKinds
            .TakeWhile(kind => kind != failingKind)
            .Append(failingKind)
            .Reverse();
        fixture.Gateway.RestoreCalls.Select(resource => resource.Kind)
            .Should().Equal(attemptedKinds);
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Rollback_failure_continues_remaining_restores_and_raises_critical_alert()
    {
        var fixture = DevicePlanSyncFixture.RollbackFails();

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.SafeError.Should().Be(
            "DEVICE_PLAN_ROLLBACK_FAILED; primary=DEVICE_PLAN_READBACK_MISMATCH; rollbackResource=Template");
        fixture.Gateway.RestoreCalls.Should().HaveCount(5);
        fixture.Alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(DevicePlanSyncService.RollbackFailedAlertCode);
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Cancellation_after_first_put_restores_snapshot_before_propagating()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        using var cancellation = new CancellationTokenSource();
        fixture.Gateway.CancelOnWrite(
            DevicePlanResourceKind.WeekPlan,
            cancellation);

        var act = () => fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        fixture.Gateway.RestoreCalls.Should().HaveCount(1);
        fixture.Audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Rejected_write_returns_resource_specific_safe_error()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.WriteFailure = new DevicePlanGatewayException(
            DevicePlanGatewayFailureReason.Rejected,
            DevicePlanResourceKind.HolidayPlan,
            1,
            400,
            "badJsonContent");

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.SafeError.Should().Be(
            "DEVICE_PLAN_WRITE_REJECTED; resource=HolidayPlan; status=400; deviceCode=badJsonContent");
        fixture.Gateway.RestoreCalls.Should().HaveCount(2);
    }

    [Fact]
    public async Task Readback_gateway_failure_restores_the_complete_snapshot()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.OmitHolidayResources = true;
        fixture.Gateway.ReadFailure = new DevicePlanGatewayException(
            DevicePlanGatewayFailureReason.Unavailable,
            DevicePlanResourceKind.WeekPlan,
            1,
            503,
            "deviceBusy");

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.SafeError.Should().Be(
            "DEVICE_PLAN_SYNC_FAILED; resource=WeekPlan; status=503; deviceCode=deviceBusy");
        fixture.Gateway.WriteCalls.Select(resource => resource.Kind).Should().Equal(
            DevicePlanResourceKind.WeekPlan,
            DevicePlanResourceKind.Template,
            DevicePlanResourceKind.DoorAssignment);
        fixture.Gateway.RestoreCalls.Should().HaveCount(5);
    }

    [Fact]
    public async Task Cancellation_after_gateway_failure_still_completes_rollback()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        using var cancellation = new CancellationTokenSource();
        fixture.Gateway.ReadFailure = new DevicePlanGatewayException(
            DevicePlanGatewayFailureReason.Unavailable,
            DevicePlanResourceKind.WeekPlan,
            1,
            503,
            "deviceBusy");
        fixture.Gateway.CancelOnReadKind = DevicePlanResourceKind.WeekPlan;
        fixture.Gateway.CancelOnReadSource = cancellation;

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            cancellation.Token);

        result.State.Should().Be(ScheduleSyncState.OutOfSync);
        fixture.Gateway.RestoreCalls.Should().HaveCount(5);
    }

    [Fact]
    public async Task Permission_denied_rollback_preserves_primary_and_restore_context()
    {
        var fixture = DevicePlanSyncFixture.Successful();
        fixture.Gateway.WriteFailure = new DevicePlanGatewayException(
            DevicePlanGatewayFailureReason.PermissionDenied,
            DevicePlanResourceKind.WeekPlan,
            1,
            403,
            "noPermission");
        fixture.Gateway.RestoreFailure = new DevicePlanGatewayException(
            DevicePlanGatewayFailureReason.PermissionDenied,
            DevicePlanResourceKind.WeekPlan,
            1,
            403,
            "noPermission");

        var result = await fixture.Service.SyncAsync(
            fixture.Schedule,
            adoptionConfirmed: true,
            TestContext.Current.CancellationToken);

        result.SafeError.Should().Be(
            "DEVICE_PLAN_ROLLBACK_FAILED; primary=DEVICE_PLAN_WRITE_FORBIDDEN; resource=WeekPlan; status=403; deviceCode=noPermission; rollbackResource=WeekPlan; rollbackStatus=403; rollbackDeviceCode=noPermission");
    }

    private static HolidayException ClosedHoliday(DateOnly date) => new(
        date,
        date,
        [ScheduleFixtures.Segment(
            "00:00:00",
            "24:00:00",
            DesiredDoorState.RemainClosed)]);
}
