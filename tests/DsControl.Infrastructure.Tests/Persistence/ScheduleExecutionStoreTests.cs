using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class ScheduleExecutionStoreTests
{
    [Fact]
    public async Task Enabled_local_schedules_are_loaded_with_their_revision()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var local = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(local, ScheduleSyncState.Synced, cancellationToken);
        var disabled = local with { Id = Guid.NewGuid(), Enabled = false };
        await repository.SaveAsync(disabled, ScheduleSyncState.Disabled, cancellationToken);
        var device = local with
        {
            Id = Guid.NewGuid(),
            Mode = ExecutionMode.Device
        };
        await repository.SaveAsync(device, ScheduleSyncState.Draft, cancellationToken);
        var store = new EfScheduleExecutionStore(scope.ContextFactory);

        var items = await store.ListEnabledLocalAsync(cancellationToken);

        items.Should().ContainSingle();
        items[0].Definition.Should().BeEquivalentTo(local, options => options.WithStrictOrdering());
        items[0].Revision.Should().Be(1);
    }

    [Fact]
    public async Task New_local_draft_is_not_executed_until_explicit_activation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(ct);
        var repository = new ScheduleRepository(scope.Db);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(schedule, ScheduleSyncState.Draft, ct);
        var store = new EfScheduleExecutionStore(scope.ContextFactory);

        (await store.ListEnabledLocalAsync(ct)).Should().BeEmpty();
        await repository.UpdateStateAsync(schedule.Id, ScheduleSyncState.Synced, null, ct);
        (await store.ListEnabledLocalAsync(ct)).Should().ContainSingle().Which.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Saved_local_draft_keeps_old_activation_after_context_restart_until_applied()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(ct);
        var repository = new ScheduleRepository(scope.Db);
        var old = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(old, ScheduleSyncState.Synced, ct);
        var draft = old with { Name = "New draft", Enabled = false, WeeklyRules = [] };
        await repository.SaveAsync(draft, ScheduleSyncState.Draft, ct);
        scope.Db.ChangeTracker.Clear();
        var store = new EfScheduleExecutionStore(scope.ContextFactory);

        var active = (await store.ListEnabledLocalAsync(ct)).Should().ContainSingle().Subject;
        active.Definition.Should().BeEquivalentTo(old, options => options.WithStrictOrdering());
        active.Revision.Should().Be(1);
        await repository.UpdateStateAsync(old.Id, ScheduleSyncState.Disabled, null, ct);
        (await store.ListEnabledLocalAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Applying_new_local_draft_replaces_only_the_activated_revision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(ct);
        var repository = new ScheduleRepository(scope.Db);
        var old = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(old, ScheduleSyncState.Synced, ct);
        var draft = old with { Name = "New rule", WeeklyRules = [] };
        await repository.SaveAsync(draft, ScheduleSyncState.Draft, ct);
        await repository.UpdateStateAsync(old.Id, ScheduleSyncState.Synced, null, ct);

        var active = (await new EfScheduleExecutionStore(scope.ContextFactory).ListEnabledLocalAsync(ct))
            .Should().ContainSingle().Subject;
        active.Definition.Should().BeEquivalentTo(draft, options => options.WithStrictOrdering());
        active.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Corrupt_activation_snapshot_skips_only_that_schedule_and_raises_an_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(ct);
        var repository = new ScheduleRepository(scope.Db);
        var healthy = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(healthy, ScheduleSyncState.Synced, ct);

        var corruptId = Guid.NewGuid();
        scope.Db.Schedules.Add(new ScheduleEntity
        {
            Id = corruptId,
            DeviceId = healthy.DeviceId,
            DoorNumber = healthy.DoorNumber,
            Name = "Corrupt schedule",
            Mode = ExecutionMode.Local,
            TimeZoneId = healthy.TimeZoneId,
            Enabled = true,
            SyncState = ScheduleSyncState.Synced,
            Revision = 1,
            ActiveLocalScheduleJson = "{ this is not a snapshot"
        });
        await scope.Db.SaveChangesAsync(ct);
        var persistedAlerts = new EfScheduleAlertStore(scope.ContextFactory);
        var store = new EfScheduleExecutionStore(scope.ContextFactory, persistedAlerts);

        var items = await store.ListEnabledLocalAsync(ct);

        items.Should().ContainSingle();
        items[0].Definition.Id.Should().Be(healthy.Id);
        var active = await scope.Db.Alerts.AsNoTracking()
            .Where(item => item.Active && item.Code == EfScheduleExecutionStore.CorruptAlertCode)
            .ToArrayAsync(ct);
        active.Should().ContainSingle().Which.ScheduleId.Should().Be(corruptId);

        scope.Db.Schedules.Remove(await scope.Db.Schedules.SingleAsync(item => item.Id == corruptId, ct));
        await scope.Db.SaveChangesAsync(ct);
        await store.ListEnabledLocalAsync(ct);
        (await scope.Db.Alerts.AsNoTracking()
            .Where(item => item.Active && item.Code == EfScheduleExecutionStore.CorruptAlertCode)
            .ToArrayAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_corrupt_alert_left_by_a_previous_process_is_resolved_on_restart()
    {
        // The in-memory corruption set starts empty after a restart; resolution must be driven
        // by the persisted alerts plus the current schedule state, not by process memory.
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(ct);
        var repository = new ScheduleRepository(scope.Db);
        var healthy = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(healthy, ScheduleSyncState.Synced, ct);
        // The schedule the alert points at was deleted while the service was down; its FK is
        // nulled by the delete cascade, which is exactly the persisted shape after a restart.
        var staleScheduleId = healthy.Id;
        var persistedAlerts = new EfScheduleAlertStore(scope.ContextFactory);
        await persistedAlerts.ActivateAsync(
            EfScheduleExecutionStore.CorruptAlertCode,
            staleScheduleId,
            null,
            "计划数据损坏，已跳过执行，请重新保存或停用该计划。",
            DateTimeOffset.UtcNow,
            ct);
        var store = new EfScheduleExecutionStore(scope.ContextFactory, persistedAlerts);

        var items = await store.ListEnabledLocalAsync(ct);

        items.Should().ContainSingle();
        (await scope.Db.Alerts.AsNoTracking()
            .Where(item => item.Active && item.Code == EfScheduleExecutionStore.CorruptAlertCode)
            .ToArrayAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Pending_occurrence_creation_is_atomic_and_round_trips_transitions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(schedule, ScheduleSyncState.Draft, cancellationToken);
        var store = new EfScheduleExecutionStore(scope.ContextFactory);
        var occurrence = CreateOccurrence(schedule.Id);

        (await store.TryCreatePendingAsync(occurrence, cancellationToken)).Should().BeTrue();
        (await store.TryCreatePendingAsync(
            occurrence with { Id = Guid.NewGuid() },
            cancellationToken)).Should().BeFalse();

        await store.MarkFailedAsync(
            occurrence.OccurrenceKey,
            3,
            "DEVICE_OFFLINE",
            occurrence.DueAt.AddMinutes(1),
            cancellationToken);
        var failed = await store.FindOccurrenceAsync(occurrence.OccurrenceKey, cancellationToken);
        failed.Should().NotBeNull();
        failed!.Outcome.Should().Be(ScheduleOccurrenceOutcome.Failed);
        failed.Attempts.Should().Be(3);
        failed.LastError.Should().Be("DEVICE_OFFLINE");

        (await store.RequestRetryAsync(occurrence.OccurrenceKey, cancellationToken)).Should().BeTrue();
        (await store.RequestRetryAsync(new string('F', 64), cancellationToken)).Should().BeFalse();
        (await store.FindOccurrenceAsync(occurrence.OccurrenceKey, cancellationToken))!
            .Outcome.Should().Be(ScheduleOccurrenceOutcome.RetryRequested);
        (await store.TryClaimRetryAsync(occurrence.OccurrenceKey, cancellationToken)).Should().BeTrue();
        (await store.TryClaimRetryAsync(occurrence.OccurrenceKey, cancellationToken)).Should().BeFalse();
        (await store.RequestRetryAsync(occurrence.OccurrenceKey, cancellationToken)).Should().BeFalse();
        (await store.FindOccurrenceAsync(occurrence.OccurrenceKey, cancellationToken))!
            .Outcome.Should().Be(ScheduleOccurrenceOutcome.Pending);

        await store.MarkCompletedAsync(
            occurrence.OccurrenceKey,
            1,
            occurrence.DueAt.AddMinutes(2),
            cancellationToken);
        var completed = await store.FindOccurrenceAsync(occurrence.OccurrenceKey, cancellationToken);
        completed.Should().NotBeNull();
        completed!.Outcome.Should().Be(ScheduleOccurrenceOutcome.Completed);
        completed.Attempts.Should().Be(1);
        completed.LastError.Should().BeNull();
    }

    [Fact]
    public async Task Alert_activation_updates_one_active_identity_and_resolve_closes_it()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scope = await SqliteTestScope.CreateAsync(cancellationToken);
        var repository = new ScheduleRepository(scope.Db);
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        await repository.SaveAsync(schedule, ScheduleSyncState.Draft, cancellationToken);
        var store = new EfScheduleAlertStore(scope.ContextFactory);
        var firstSeen = new DateTimeOffset(2026, 7, 16, 1, 0, 0, TimeSpan.Zero);

        await store.ActivateAsync(
            LocalScheduleRunner.FailureAlertCode,
            schedule.Id,
            schedule.DeviceId,
            "DEVICE_OFFLINE",
            firstSeen,
            cancellationToken);
        await store.ActivateAsync(
            LocalScheduleRunner.FailureAlertCode,
            schedule.Id,
            schedule.DeviceId,
            "DEVICE_TIMEOUT",
            firstSeen.AddMinutes(1),
            cancellationToken);

        var active = await scope.Db.Alerts.AsNoTracking().SingleAsync(cancellationToken);
        active.Active.Should().BeTrue();
        active.Severity.Should().Be("Critical");
        active.Message.Should().Be("DEVICE_TIMEOUT");
        active.FirstSeenAt.Should().Be(firstSeen);
        active.LastSeenAt.Should().Be(firstSeen.AddMinutes(1));

        await store.ResolveAsync(
            LocalScheduleRunner.FailureAlertCode,
            schedule.Id,
            firstSeen.AddMinutes(2),
            cancellationToken);

        var resolved = await scope.Db.Alerts.AsNoTracking().SingleAsync(cancellationToken);
        resolved.Active.Should().BeFalse();
        resolved.LastSeenAt.Should().Be(firstSeen.AddMinutes(2));
    }

    private static ScheduleOccurrenceRecord CreateOccurrence(Guid scheduleId) =>
        new(
            Guid.NewGuid(),
            scheduleId,
            new string('A', 64),
            new DateTimeOffset(2026, 7, 16, 1, 0, 0, TimeSpan.Zero),
            DesiredDoorState.RemainOpen,
            0,
            ScheduleOccurrenceOutcome.Pending,
            null,
            null);
}
