using DsControl.Contracts;
using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Backup;
using DsControl.Service.Composition;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using DsControl.Service.Rpc;
using DsControl.Service.Scheduling;
using DsControl.TestSupport.Authentication;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Scheduling;
using DsControl.TestSupport.Time;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using StreamJsonRpc;

namespace DsControl.Service.Tests.Rpc;

public sealed partial class ScheduleRpcTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Device_stop_not_confirmed_cannot_release_its_door_to_a_local_plan(bool tryStop, bool saveNew)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await fixture.CreateAdministratorAsync(ct);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), ct);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), ct);
        ScheduleDto? local = null;
        if (!saveNew)
            local = await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with
                { Id = Guid.NewGuid(), ExecutionMode = "Local", Revision = 0 }), ct);
        var stop = await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with { Enabled = false }), ct);
        if (tryStop)
        {
            fixture.PlanGateway.UnassignSucceeds = false;
            (await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, false, stop.Revision), ct))
                .SyncState.Should().Be("OutOfSync");
        }
        Func<Task<ScheduleDto>> apply = saveNew
            ? () => fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with
                { Id = Guid.NewGuid(), ExecutionMode = "Local", WeeklyRules = [], Revision = 0 }), ct)
            : () => fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, local!.Id, false, local.Revision), ct);

        await apply.Should().ThrowAsync<LocalRpcException>();
        if (local is not null) (await fixture.Rpc.GetScheduleAsync(token, local.Id, ct))!.SyncState.Should().Be("Draft");
        fixture.Gateway.ExecuteCount.Should().Be(0);
    }

    [Fact]
    public async Task Manual_device_override_checks_local_activation_even_with_a_disabled_draft()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(ct,
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(ct);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), ct);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), ct);
        fixture.PlanGateway.TemplateName = DevicePlanOwnership.CreateName(saved.Id, saved.Name, 100);
        var local = await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with
            { Id = Guid.NewGuid(), ExecutionMode = "Local", Revision = 0 }), ct);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, local.Id, false, local.Revision), ct);
        await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, local with { Enabled = false }), ct);
        fixture.PlanGateway.WriteCalls.Clear();

        var close = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), ct);

        close.Outcome.Should().Be(CommandOutcome.Failed);
        fixture.PlanGateway.WriteCalls.Should().BeEmpty();
        fixture.Gateway.ExecuteCount.Should().Be(0);
        (await fixture.Rpc.GetScheduleAsync(token, saved.Id, ct))!.Holidays.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Local")]
    public async Task Sync_rejects_a_revision_changed_since_user_confirmation(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await fixture.CreateAdministratorAsync(ct);
        var request = fixture.ValidDeviceSchedule(token);
        var saved = await fixture.Rpc.SaveScheduleAsync(request with
            { Schedule = request.Schedule with { ExecutionMode = mode } }, ct);
        await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with { Name = "Changed" }), ct);

        var sync = () => fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true, saved.Revision), ct);

        await sync.Should().ThrowAsync<LocalRpcException>();
        fixture.PlanGateway.WriteCalls.Should().BeEmpty();
        (await fixture.Rpc.GetScheduleAsync(token, saved.Id, ct))!.SyncState.Should().Be("Draft");
    }

    [Fact]
    public async Task Local_save_is_a_draft_and_overview_keeps_the_old_active_rule_until_apply()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(ct,
            new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(ct);
        var request = fixture.ValidDeviceSchedule(token);
        var saved = await fixture.Rpc.SaveScheduleAsync(request with
            { Schedule = request.Schedule with { ExecutionMode = "Local" } }, ct);
        (await fixture.Rpc.GetOverviewAsync(token, ct)).TodayPlan.Single().CurrentState.Should().Be("Inactive");
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, false, saved.Revision), ct);
        var draft = await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with
            { Enabled = false, WeeklyRules = [] }), ct);

        var overview = await fixture.Rpc.GetOverviewAsync(token, ct);
        overview.TodayPlan.Should().ContainSingle().Which.CurrentState.Should().Be("RemainOpen");
        draft.SyncState.Should().Be("Draft");
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, draft.Id, false, draft.Revision), ct);
        (await fixture.Rpc.GetOverviewAsync(token, ct)).TodayPlan.Should().BeEmpty();
    }

    [Fact]
    public async Task Local_deactivation_serializes_with_dispatch_and_rejects_queued_old_revision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await fixture.CreateAdministratorAsync(ct);
        var request = fixture.ValidDeviceSchedule(token);
        var saved = await fixture.Rpc.SaveScheduleAsync(request with
            { Schedule = request.Schedule with { ExecutionMode = "Local" } }, ct);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, false, saved.Revision), ct);
        var disabled = await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with { Enabled = false }), ct);
        var latch = fixture.Gateway.EnqueueExecuteLatch();
        var command = fixture.LocalExecutor.ExecuteAsync(saved.Id, saved.DeviceId, 1, DoorCommand.AlwaysOpen,
            ct, fixture.Time.GetUtcNow().AddHours(1), saved.Revision);
        await latch.WaitUntilEnteredAsync();
        var deactivate = fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, false, disabled.Revision), ct);
        try { deactivate.IsCompleted.Should().BeFalse(); }
        finally { latch.Release(); }
        (await command).Succeeded.Should().BeTrue();
        (await deactivate).SyncState.Should().Be("Disabled");

        var late = await fixture.LocalExecutor.ExecuteAsync(saved.Id, saved.DeviceId, 1, DoorCommand.AlwaysOpen,
            ct, fixture.Time.GetUtcNow().AddHours(1), saved.Revision);
        late.SafeError.Should().Be(DoorControlSafeErrors.CommandExpired);
        fixture.Gateway.ExecuteCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_close_expires_before_dispatch_when_credential_read_crosses_period(bool repeat)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(
            cancellationToken, new DateTimeOffset(2026, 7, 13, 17, 59, 58, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        fixture.PlanGateway.TemplateName = DevicePlanOwnership.CreateName(saved.Id, saved.Name, 100);
        var request = new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false);
        if (repeat) await fixture.Rpc.ExecuteDoorCommandAsync(request, cancellationToken);
        var previousCommands = fixture.Gateway.ExecuteCount;
        fixture.Credentials.ReadObserver = () => fixture.Time.Advance(TimeSpan.FromSeconds(3));

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(request, cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.Error.Should().Be(RpcSafeErrors.ManualCloseOverrideExpired);
        fixture.Gateway.ExecuteCount.Should().Be(previousCommands);
        fixture.Audit.Entries.Should().Contain(entry => entry.Action == "Close"
            && entry.Outcome == "Failed" && entry.CorrelationId == result.CorrelationId);
    }

    [Theory]
    [InlineData(10, "18:00:00")]
    [InlineData(20, "24:00:00")]
    public async Task Manual_close_overrides_only_remaining_device_period_with_normal_access(
        int hour,
        string expectedEnd)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(
            cancellationToken, new DateTimeOffset(2026, 7, 13, hour, 0, 0, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        fixture.PlanGateway.TemplateName = DevicePlanOwnership.CreateName(saved.Id, saved.Name, 100);

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Succeeded);
        var updated = await fixture.Rpc.GetScheduleAsync(token, saved.Id, cancellationToken);
        updated!.SyncState.Should().Be("Synced");
        updated.WeeklyRules.Should().BeEquivalentTo(saved.WeeklyRules);
        var holiday = updated.Holidays.Should().ContainSingle().Subject;
        holiday.BeginDate.Should().Be("2026-07-13");
        holiday.EndDate.Should().Be(holiday.BeginDate);
        holiday.Segments.Should().Contain(segment => segment.State == "Normal"
            && segment.BeginTime == $"{hour:00}:00:00" && segment.EndTime == expectedEnd);
        fixture.PlanGateway.DesiredScheduleRequests.Should().HaveCount(2);
        fixture.Gateway.ExecuteCalls.Should().ContainSingle().Which.Command.Should().Be(DoorCommand.Close);
        fixture.Audit.Entries.Should().Contain(entry => entry.Action == "ManualCloseOverride" && entry.UserId != null);

        await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);
        fixture.PlanGateway.DesiredScheduleRequests.Should().HaveCount(2, "repeated close must not add another override");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_close_does_not_execute_when_override_sync_or_ownership_fails(bool failSync)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(
            cancellationToken, new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        if (failSync)
        {
            fixture.PlanGateway.TemplateName = DevicePlanOwnership.CreateName(saved.Id, saved.Name, 100);
            fixture.PlanGateway.WriteFailure = new DevicePlanGatewayException(
                DevicePlanGatewayFailureReason.Rejected, DevicePlanResourceKind.HolidayPlan, 1, 400, null);
        }
        fixture.PlanGateway.WriteCalls.Clear();

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.Error.Should().NotBeNullOrWhiteSpace();
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.Audit.Entries.Should().Contain(entry => entry.Action == "Close"
            && entry.Source == "manual" && entry.Outcome == "Failed"
            && entry.CorrelationId == result.CorrelationId);
        var updated = await fixture.Rpc.GetScheduleAsync(token, saved.Id, cancellationToken);
        updated!.SyncState.Should().Be("OutOfSync");
        if (!failSync) fixture.PlanGateway.WriteCalls.Should().BeEmpty("manual close cannot adopt another owner's plan");
        else fixture.PlanGateway.RestoreCalls.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Manual_close_does_not_run_after_period_expires_during_sync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(
            cancellationToken, new DateTimeOffset(2026, 7, 13, 17, 59, 58, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        fixture.PlanGateway.TemplateName = DevicePlanOwnership.CreateName(saved.Id, saved.Name, 100);
        fixture.PlanGateway.ReadObserver = _ =>
        {
            fixture.Time.Advance(TimeSpan.FromSeconds(3));
            fixture.PlanGateway.ReadObserver = null;
        };

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.Error.Should().Be(RpcSafeErrors.ManualCloseOverrideExpired);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        (await fixture.Rpc.GetScheduleAsync(token, saved.Id, cancellationToken))!.SyncState.Should().Be("Synced");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_close_rejects_capacity_or_conflicting_local_plan_before_writes(bool exceedCapacity)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(
            cancellationToken, new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var draft = fixture.ValidDeviceSchedule(token);
        if (exceedCapacity)
        {
            draft = draft with { Schedule = draft.Schedule with
            {
                WeeklyRules = [new WeeklyRuleDto("Monday", Enumerable.Range(0, 8)
                    .Select(index => new ScheduleSegmentDto($"{index * 3:00}:00:00", $"{(index + 1) * 3:00}:00:00",
                        index % 2 == 0 ? "RemainOpen" : "RemainClosed")).ToArray())]
            } };
        }
        var saved = await fixture.Rpc.SaveScheduleAsync(draft, cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        fixture.PlanGateway.TemplateName = DevicePlanOwnership.CreateName(saved.Id, saved.Name, 100);
        if (!exceedCapacity)
            await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, saved with
            {
                Id = Guid.NewGuid(), ExecutionMode = "Local"
            }), cancellationToken);
        fixture.PlanGateway.WriteCalls.Clear();

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Failed);
        result.Error.Should().Be(RpcSafeErrors.ManualCloseOverrideFailed);
        fixture.PlanGateway.WriteCalls.Should().BeEmpty();
        fixture.Gateway.ExecuteCount.Should().Be(0);
        (await fixture.Rpc.GetScheduleAsync(token, saved.Id, cancellationToken))!.Holidays.Should().BeEmpty();
    }

    [Fact]
    public async Task Manual_close_of_normal_period_does_not_rewrite_plan()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.Succeeded);
        fixture.PlanGateway.DesiredScheduleRequests.Should().ContainSingle();
        (await fixture.Rpc.GetScheduleAsync(token, saved.Id, cancellationToken))!.Holidays.Should().BeEmpty();
    }

    [Fact]
    public async Task Manual_close_requires_resync_of_edited_device_plan()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        await fixture.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token,
            saved with { Name = "Edited plan" }), cancellationToken);

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);

        result.Error.Should().Be(DevicePlanSyncService.RequiresResyncError);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.PlanGateway.DesiredScheduleRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task Rejected_close_audit_failure_blocks_subsequent_commands()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(
            cancellationToken, new DateTimeOffset(2026, 7, 13, 10, 0, 0, TimeSpan.FromHours(8)));
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(fixture.ValidDeviceSchedule(token), cancellationToken);
        await fixture.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, saved.Id, true), cancellationToken);
        fixture.Audit.AppendException = new InvalidOperationException("synthetic audit failure");

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Close, false), cancellationToken);
        var next = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(token, saved.DeviceId, 1, DoorCommand.Open, false), cancellationToken);

        result.Error.Should().Be(RpcSafeErrors.AuditUnavailable);
        next.Error.Should().Be(RpcSafeErrors.AuditUnavailable);
        fixture.Gateway.ExecuteCount.Should().Be(0);
    }

    [Fact]
    public async Task Save_validates_then_syncs_only_when_requested()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var draft = fixture.ValidDeviceSchedule(sessionToken);

        var saved = await fixture.Rpc.SaveScheduleAsync(draft, cancellationToken);

        saved.SyncState.Should().Be("Draft");
        fixture.PlanGateway.WriteCalls.Should().BeEmpty();

        var synced = await fixture.Rpc.SyncScheduleAsync(
            new SyncScheduleRequest(sessionToken, saved.Id, AdoptionConfirmed: true),
            cancellationToken);

        synced.SyncState.Should().Be("Synced");
        fixture.PlanGateway.WriteCalls.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Saved_schedule_is_returned_when_audit_append_fails()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        fixture.Audit.AppendException = new InvalidOperationException("audit unavailable");

        var saved = await fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule(sessionToken),
            cancellationToken);

        saved.SyncState.Should().Be("Draft");
        (await fixture.Rpc.GetScheduleAsync(sessionToken, saved.Id, cancellationToken))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task Schedule_operations_require_valid_session()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);

        var act = () => fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule("invalid-session"),
            cancellationToken);

        var exception = await act.Should().ThrowAsync<LocalRpcException>();
        exception.Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
    }

    [Fact]
    public async Task Audit_export_and_alert_acknowledgement_use_safe_persisted_views()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var now = AuthenticationTestFactory.DefaultNow;
        await fixture.PersistedAudit.AppendAsync(new AuditLogEntry(
            now,
            null,
            ScheduleFixtures.DeviceId,
            1,
            "manual",
            "Open",
            "Succeeded",
            null,
            Guid.NewGuid()), cancellationToken);
        await fixture.PersistedAlerts.ActivateAsync(
            "TEST_ALERT",
            null,
            null,
            "SAFE_MESSAGE",
            now,
            cancellationToken);
        var query = new AuditQueryRequest(
            sessionToken,
            now.AddMinutes(-1),
            now.AddMinutes(1),
            null,
            null,
            null,
            null,
            null);

        var page = await fixture.Rpc.QueryAuditAsync(query, cancellationToken);
        var csv = await fixture.Rpc.ExportAuditCsvAsync(query, cancellationToken);
        var alerts = await fixture.Rpc.ListActiveAlertsAsync(sessionToken, cancellationToken);
        var acknowledged = await fixture.Rpc.AcknowledgeAlertAsync(
            new AcknowledgeAlertRequest(sessionToken, alerts.Single().Id),
            cancellationToken);

        page.Items.Should().ContainSingle().Which.Action.Should().Be("Open");
        csv.Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
        alerts.Should().ContainSingle().Which.Message.Should().Be("SAFE_MESSAGE");
        acknowledged.Should().BeTrue();
        (await fixture.Rpc.ListActiveAlertsAsync(sessionToken, cancellationToken))
            .Single().AcknowledgedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Schedule_storage_failure_is_not_reported_as_invalid_input()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        await fixture.BreakStorageAsync();

        var act = () => fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule(sessionToken),
            cancellationToken);

        var exception = await act.Should().ThrowAsync<LocalRpcException>();
        exception.Which.ErrorCode.Should().Be(RpcErrorCodes.ServiceUnhealthy);
    }

    [Fact]
    public async Task Synced_device_schedule_is_unassigned_before_delete()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule(sessionToken),
            cancellationToken);
        _ = await fixture.Rpc.SyncScheduleAsync(
            new SyncScheduleRequest(sessionToken, saved.Id, true),
            cancellationToken);

        var deleted = await fixture.Rpc.DeleteScheduleAsync(
            sessionToken,
            saved.Id,
            cancellationToken);

        deleted.Should().BeTrue();
        fixture.PlanGateway.UnassignCalls.Should().ContainSingle()
            .Which.Id.Should().Be(saved.Id);
        (await fixture.Rpc.GetScheduleAsync(sessionToken, saved.Id, cancellationToken))
            .Should().BeNull();
    }

    [Fact]
    public async Task Editing_synced_device_schedule_requires_resync_without_losing_ownership()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var initial = fixture.ValidDeviceSchedule(sessionToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(initial, cancellationToken);
        _ = await fixture.Rpc.SyncScheduleAsync(
            new SyncScheduleRequest(sessionToken, saved.Id, true),
            cancellationToken);
        var edited = initial with
        {
            Schedule = initial.Schedule with
            {
                Id = saved.Id,
                Name = "Updated device schedule"
            }
        };

        var result = await fixture.Rpc.SaveScheduleAsync(edited, cancellationToken);

        result.SyncState.Should().Be("OutOfSync");
        fixture.PlanGateway.UnassignCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Synced_device_schedule_cannot_change_its_device_binding_before_unassignment()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var initial = fixture.ValidDeviceSchedule(sessionToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(initial, cancellationToken);
        _ = await fixture.Rpc.SyncScheduleAsync(
            new SyncScheduleRequest(sessionToken, saved.Id, true),
            cancellationToken);
        var changedMode = initial with
        {
            Schedule = initial.Schedule with
            {
                Id = saved.Id,
                ExecutionMode = "Local"
            }
        };

        var act = () => fixture.Rpc.SaveScheduleAsync(changedMode, cancellationToken);

        var exception = await act.Should().ThrowAsync<LocalRpcException>();
        exception.Which.ErrorCode.Should().Be(RpcErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task Failed_device_unassignment_keeps_the_schedule_record()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule(sessionToken),
            cancellationToken);
        _ = await fixture.Rpc.SyncScheduleAsync(
            new SyncScheduleRequest(sessionToken, saved.Id, true),
            cancellationToken);
        fixture.PlanGateway.UnassignSucceeds = false;

        var deleted = await fixture.Rpc.DeleteScheduleAsync(
            sessionToken,
            saved.Id,
            cancellationToken);

        deleted.Should().BeFalse();
        fixture.PlanGateway.UnassignCalls.Should().ContainSingle();
        (await fixture.Rpc.GetScheduleAsync(sessionToken, saved.Id, cancellationToken))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task Concurrent_conflicting_saves_accept_exactly_one_schedule()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var first = fixture.ValidDeviceSchedule(sessionToken) with
        {
            Schedule = fixture.ValidDeviceSchedule(sessionToken).Schedule with
            {
                Id = Guid.NewGuid(),
                Name = "Concurrent open",
                ExecutionMode = "Local"
            }
        };
        var second = first with
        {
            Schedule = first.Schedule with
            {
                Id = Guid.NewGuid(),
                Name = "Concurrent closed",
                WeeklyRules =
                [
                    new WeeklyRuleDto(
                        "Monday",
                        [new ScheduleSegmentDto(
                            "00:00:00",
                            "24:00:00",
                            "RemainClosed")])
                ]
            }
        };
        var start = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<int> SaveAfterStartAsync(SaveScheduleRequest request)
        {
            await start.Task;
            try
            {
                _ = await fixture.Rpc.SaveScheduleAsync(request, cancellationToken);
                return 0;
            }
            catch (LocalRpcException exception)
            {
                return exception.ErrorCode;
            }
        }

        var saves = new[]
        {
            Task.Run(() => SaveAfterStartAsync(first), cancellationToken),
            Task.Run(() => SaveAfterStartAsync(second), cancellationToken)
        };
        start.SetResult();
        var results = await Task.WhenAll(saves);

        results.Should().ContainSingle(code => code == 0);
        results.Should().ContainSingle(code => code == RpcErrorCodes.InvalidRequest);
        (await fixture.Rpc.ListSchedulesAsync(sessionToken, cancellationToken))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task Overview_returns_health_today_plan_recent_events_and_alert_summary()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await ScheduleRpcFixture.CreateAsync(cancellationToken);
        var sessionToken = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.Rpc.SaveScheduleAsync(
            fixture.ValidDeviceSchedule(sessionToken),
            cancellationToken);
        var now = AuthenticationTestFactory.DefaultNow;
        await fixture.PersistedAudit.AppendAsync(new AuditLogEntry(
            now,
            null,
            ScheduleFixtures.DeviceId,
            1,
            "manual",
            "Open",
            "Succeeded",
            null,
            Guid.Parse("60000000-0000-0000-0000-000000000001")),
            cancellationToken);
        await fixture.PersistedAlerts.ActivateAsync(
            "LOCAL_SCHEDULE_FAILED",
            saved.Id,
            ScheduleFixtures.DeviceId,
            "计划执行失败",
            now,
            cancellationToken);

        var result = await fixture.Rpc.GetOverviewAsync(sessionToken, cancellationToken);

        result.ServiceHealthy.Should().BeTrue();
        result.NetworkState.Should().Be("Online");
        result.RefreshedAt.Should().Be(now);
        result.TodayPlan.Should().ContainSingle().Which.ScheduleId.Should().Be(saved.Id);
        result.RecentEvents.Should().ContainSingle().Which.Action.Should().Be("Open");
        result.ActiveAlertCount.Should().Be(1);
        result.HighestAlertSeverity.Should().Be("Critical");
    }

    [Fact]
    public async Task Pending_adoption_keeps_the_door_reserved_until_unassignment_is_verified()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await f.CreateAdministratorAsync(ct);
        var first = await f.Rpc.SaveScheduleAsync(f.ValidDeviceSchedule(token), ct);
        var pending = await f.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, first.Id, false, first.Revision), ct);
        pending.SyncState.Should().Be("PendingAdoption");
        var disabled = await f.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, pending with { Enabled = false }), ct);
        disabled.SyncState.Should().Be("PendingAdoption");
        f.PlanGateway.UnassignCalls.Should().BeEmpty();
        var newLocal = first with { Id = Guid.NewGuid(), Name = "Local", ExecutionMode = "Local", WeeklyRules = [], Revision = 0 };
        foreach (var candidate in new[] { newLocal, newLocal with { Id = first.Id, Revision = disabled.Revision } })
        {
            var save = () => f.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token, candidate), ct);
            (await save.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.InvalidRequest);
        }
        f.PlanGateway.UnassignSucceeds = false;
        (await f.Rpc.DeleteScheduleAsync(token, first.Id, ct)).Should().BeFalse();
        f.PlanGateway.UnassignCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task Alert_query_failure_must_not_return_a_healthy_empty_overview()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await f.CreateAdministratorAsync(ct);
        await f.PersistedAlerts.ActivateAsync("LOCAL_SCHEDULE_FAILED", null, ScheduleFixtures.DeviceId,
            "Test failure", f.Time.GetUtcNow(), ct);
        (await f.Rpc.GetOverviewAsync(token, ct)).ActiveAlertCount.Should().Be(1);
        await f.FailAlertReadsAsync(ct);
        var refresh = () => f.Rpc.GetOverviewAsync(token, ct);
        (await refresh.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.StorageUnavailable);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("door")]
    [InlineData("certificate")]
    [InlineData("address")]
    public async Task Offline_state_is_scoped_to_observed_endpoint_and_time(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await f.CreateAdministratorAsync(ct);
        var first = await f.Rpc.GetOverviewAsync(token, ct);
        first.DoorStatus.Should().NotBeNull();
        var device = (await f.Devices.FindVisibleAsync(ct))!;
        f.Devices.Seed(change switch
        {
            "door" => device with { DoorNumber = 2 },
            "certificate" => device with { TrustedCertificateSha256 = new string('B', 64) },
            "address" => device with { Address = "second.test" },
            _ => device
        });
        f.Time.Advance(TimeSpan.FromMinutes(2));
        f.Gateway.GetStatusHandler = (_, _, _) => throw new TimeoutException();
        var second = await f.Rpc.GetOverviewAsync(token, ct);
        second.NetworkState.Should().Be("Offline");
        if (change == "same")
        {
            second.DoorStatus.Should().Be(first.DoorStatus);
            second.RefreshedAt.Should().Be(first.RefreshedAt);
        }
        else second.DoorStatus.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_device_sync_preserves_reservation_even_if_rollback_fails(bool failRollback)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await f.CreateAdministratorAsync(ct);
        var first = await f.Rpc.SaveScheduleAsync(f.ValidDeviceSchedule(token), ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        f.PlanGateway.CancelOnWrite(DevicePlanResourceKind.WeekPlan, cancel);
        if (failRollback)
            f.PlanGateway.RestoreFailure = new DevicePlanGatewayException(
                DevicePlanGatewayFailureReason.PermissionDenied, DevicePlanResourceKind.WeekPlan, 1, 403, "noPermission");
        var sync = () => f.Rpc.SyncScheduleAsync(new SyncScheduleRequest(token, first.Id, true, first.Revision), cancel.Token);
        await sync.Should().ThrowAsync<OperationCanceledException>();
        var saved = await f.Rpc.GetScheduleAsync(token, first.Id, ct);
        saved!.SyncState.Should().Be("OutOfSync");
        var local = () => f.Rpc.SaveScheduleAsync(new SaveScheduleRequest(token,
            first with { ExecutionMode = "Local", WeeklyRules = [] }), ct);
        (await local.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.InvalidRequest);
    }

    private sealed class ScheduleRpcFixture : IAsyncDisposable
    {
        internal const string BootstrapToken = "test-bootstrap-token";

        private readonly SqliteConnection _connection;
        private readonly DsControlDbContext _db;

        private ScheduleRpcFixture(
            SqliteConnection connection,
            DsControlDbContext db,
            DsControlRpcService rpc,
            RecordingDevicePlanGateway planGateway,
            HikvisionGatewayDouble gateway,
            DeviceCredentialStoreDouble credentials,
            FakeTimeProvider time,
            AuditLogDouble audit,
            EfAuditLog persistedAudit,
            EfScheduleAlertStore persistedAlerts,
            ScheduledDoorExecutor localExecutor)
        {
            _connection = connection;
            _db = db;
            Rpc = rpc;
            PlanGateway = planGateway;
            Gateway = gateway;
            Credentials = credentials;
            Time = time;
            Audit = audit;
            PersistedAudit = persistedAudit;
            PersistedAlerts = persistedAlerts;
            LocalExecutor = localExecutor;
        }

        public DeviceStoreDouble Devices { get; private set; } = null!;

        public DsControlRpcService Rpc { get; }

        public RecordingDevicePlanGateway PlanGateway { get; }

        public HikvisionGatewayDouble Gateway { get; }

        public DeviceCredentialStoreDouble Credentials { get; }

        public FakeTimeProvider Time { get; }

        public AuditLogDouble Audit { get; }

        public EfAuditLog PersistedAudit { get; }

        public EfScheduleAlertStore PersistedAlerts { get; }

        public ScheduledDoorExecutor LocalExecutor { get; }

        public static async Task<ScheduleRpcFixture> CreateAsync(
            CancellationToken cancellationToken,
            DateTimeOffset? now = null,
            IBackupService? backups = null,
            MaintenanceGate? maintenance = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync(cancellationToken);
            var options = new DbContextOptionsBuilder<DsControlDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new DsControlDbContext(options);
            await db.Database.EnsureCreatedAsync(cancellationToken);
            db.Devices.Add(new DeviceEntity
            {
                Id = ScheduleFixtures.DeviceId,
                Name = "Test controller",
                Scheme = "https",
                Address = "controller.test",
                Port = 443,
                DoorNumber = 1,
                Username = "device-user",
                CredentialTarget = "DsControl.Tests/device",
                Enabled = true
            });
            await db.SaveChangesAsync(cancellationToken);
            var factory = new TestContextFactory(options);
            var time = new FakeTimeProvider(now ?? AuthenticationTestFactory.DefaultNow);
            var users = new InMemoryUserStore();
            var authentication = new AuthenticationService(users, new FastPasswordHasher(), time);
            var sessions = new SessionStore(time);
            var devices = new DeviceStoreDouble();
            var device = new DeviceConfiguration(
                ScheduleFixtures.DeviceId,
                "Test controller",
                "https",
                "controller.test",
                443,
                "device-user",
                "DsControl.Tests/device",
                1,
                TimeSpan.FromSeconds(3),
                new string('A', 64),
                null,
                null,
                true,
                null);
            devices.Seed(device);
            var credentials = new DeviceCredentialStoreDouble();
            credentials.Seed(device.CredentialTarget, "test-password");
            var gateway = new HikvisionGatewayDouble();
            var audit = new AuditLogDouble();
            var operationLock = new DeviceOperationLock();
            var configuration = new DeviceConfigurationService(
                devices, credentials, gateway, time, operationLock: operationLock);
            var door = new DoorControlService(
                devices, credentials, gateway, audit, time, operationLock: operationLock);
            var planGateway = new RecordingDevicePlanGateway(false, null, null);
            var snapshotStore = new RecordingDevicePlanSnapshotStore(planGateway.Events);
            var alerts = new InMemoryScheduleAlertStore();
            var planSync = new DevicePlanSyncService(
                planGateway,
                snapshotStore,
                audit,
                alerts,
                operationLock,
                time);
            var scheduleStore = new EfScheduleStore(factory);
            var executionStore = new EfScheduleExecutionStore(factory);
            var persistedAudit = new EfAuditLog(factory);
            var persistedAlerts = new EfScheduleAlertStore(factory);
            var rpc = new DsControlRpcService(
                users,
                authentication,
                sessions,
                configuration,
                door,
                devices,
                credentials,
                gateway,
                scheduleStore,
                executionStore,
                planSync,
                new ScheduleValidator(),
                new LocalScheduleWakeSignal(),
                new EfAuditQueryStore(factory),
                new AuditCsvExporter(new EfAuditQueryStore(factory)),
                new EfAlertQueryStore(factory),
                audit,
                time,
                operationLock,
                new InMemoryBootstrapTokenStore(BootstrapToken),
                new RpcTestHost.AvailableProvisioner(), backups, maintenance);
            return new ScheduleRpcFixture(
                connection,
                db,
                rpc,
                planGateway,
                gateway,
                credentials,
                time,
                audit,
                persistedAudit,
                persistedAlerts,
                new ScheduledDoorExecutor(door, executionStore)) { Devices = devices };
        }

        public async Task<string> CreateAdministratorAsync(CancellationToken cancellationToken)
        {
            var response = await Rpc.CreateAdministratorAsync(
                new CreateAdministratorRequest("operator", "test-password", BootstrapToken),
                cancellationToken);
            return response.SessionToken!;
        }

        public SaveScheduleRequest ValidDeviceSchedule(string sessionToken) => new(
            sessionToken,
            new ScheduleDto(
                Guid.NewGuid(),
                ScheduleFixtures.DeviceId,
                1,
                "工作日开放",
                "Device",
                "China Standard Time",
                true,
                [
                    new WeeklyRuleDto(
                        "Monday",
                        [
                            new ScheduleSegmentDto("00:00:00", "08:30:00", "RemainClosed"),
                            new ScheduleSegmentDto("08:30:00", "18:00:00", "RemainOpen"),
                            new ScheduleSegmentDto("18:00:00", "24:00:00", "RemainClosed")
                        ])
                ],
                [],
                "Draft",
                null,
                0));

        public Task FailAlertReadsAsync(CancellationToken ct) =>
            _db.Database.ExecuteSqlRawAsync("ALTER TABLE Alerts RENAME TO UnavailableAlerts", ct);

        public Task BreakStorageAsync() => _connection.CloseAsync();

        public async ValueTask DisposeAsync()
        {
            await _db.DisposeAsync();
            await _connection.DisposeAsync();
        }

        private sealed class TestContextFactory(
            DbContextOptions<DsControlDbContext> options)
            : IDbContextFactory<DsControlDbContext>
        {
            public DsControlDbContext CreateDbContext() => new(options);

            public Task<DsControlDbContext> CreateDbContextAsync(
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(CreateDbContext());
            }
        }
    }
}
