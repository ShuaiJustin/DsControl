using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;

namespace DsControl.Core.Tests.Scheduling;

public sealed class LocalScheduleRunnerTests
{
    [Theory]
    [InlineData(DesiredDoorState.RemainOpen)]
    [InlineData(DesiredDoorState.RemainClosed)]
    public async Task Delay_crossing_holiday_end_never_dispatches_the_expired_state(DesiredDoorState state)
    {
        var time = new DsControl.TestSupport.Time.FakeTimeProvider(
            new DateTimeOffset(2026, 10, 1, 23, 59, 59, TimeSpan.FromHours(8)));
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays =
            [
                new HolidayException(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 1),
                    [ScheduleFixtures.Segment("00:00:00", "24:00:00", state)]),
                new HolidayException(new DateOnly(2026, 10, 2), new DateOnly(2026, 10, 2),
                    [ScheduleFixtures.Segment("00:00:00", "24:00:00", DesiredDoorState.Normal)])
            ]
        };
        var store = new InMemoryScheduleExecutionStore();
        store.Schedules.Add(new ScheduleExecutionItem(schedule, 1));
        var executor = new RecordingScheduledDoorExecutor();
        var runner = new LocalScheduleRunner(store, executor, new InMemoryScheduleAlertStore(),
            new ObservingDelay(delay => time.Advance(delay)), new ScheduleEvaluator(), time);

        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        executor.Commands.Should().BeEmpty();
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        executor.Commands.Should().Equal(DoorCommand.Close);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delay_that_removes_or_replaces_activation_cannot_execute_old_revision(bool replace)
    {
        var fixture = ScheduleRunnerFixture.Successful();
        var runner = new LocalScheduleRunner(fixture.Store, fixture.Executor, fixture.Alerts,
            new ObservingDelay(_ =>
            {
                fixture.Store.Schedules.Clear();
                if (replace) fixture.Store.Schedules.Add(new ScheduleExecutionItem(
                    fixture.Schedule with { WeeklyRules = [] }, 2));
            }), new ScheduleEvaluator(), fixture.Time);

        await runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.Commands.Should().BeEmpty();
        fixture.Alerts.Active.Should().BeEmpty();
    }

    private sealed class ObservingDelay(Action<TimeSpan> observe) : IRetryDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            observe(delay);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Recovery_executes_only_current_desired_state()
    {
        var fixture = ScheduleRunnerFixture.Successful();

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.Commands.Should().Equal(DoorCommand.AlwaysOpen);
        fixture.Store.Occurrences.Should().ContainSingle()
            .Which.Outcome.Should().Be(ScheduleOccurrenceOutcome.Completed);
    }

    [Fact]
    public async Task Explicit_closed_segment_executes_always_closed()
    {
        var fixture = ScheduleRunnerFixture.Successful();
        fixture.Time.Advance(TimeSpan.FromHours(9));

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.Commands.Should().Equal(DoorCommand.AlwaysClosed);
        fixture.Store.Occurrences.Should().ContainSingle()
            .Which.DesiredState.Should().Be(DesiredDoorState.RemainClosed);
    }

    [Fact]
    public async Task Existing_completed_occurrence_prevents_duplicate_command()
    {
        var fixture = ScheduleRunnerFixture.Successful();
        fixture.Store.Seed(new ScheduleOccurrenceRecord(
            Guid.NewGuid(),
            fixture.Schedule.Id,
            fixture.CurrentOccurrenceKey(),
            fixture.Time.GetUtcNow(),
            DesiredDoorState.RemainOpen,
            1,
            ScheduleOccurrenceOutcome.Completed,
            null,
            fixture.Time.GetUtcNow()));

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.Commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DesiredDoorState.Normal, DoorCommand.Close)]
    [InlineData(DesiredDoorState.RemainClosed, DoorCommand.AlwaysClosed)]
    public async Task Holiday_uses_explicit_access_mode_and_restores_weekly_rule_after_end(
        DesiredDoorState holidayState,
        DoorCommand expectedCommand)
    {
        var schedule = ScheduleFixtures.WeekdaysOpen0830To1800() with
        {
            Holidays = [new HolidayException(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 7),
                [ScheduleFixtures.Segment("00:00:00", "24:00:00", holidayState)], "国庆节")]
        };
        var time = new DsControl.TestSupport.Time.FakeTimeProvider(
            new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.FromHours(8)));
        var store = new InMemoryScheduleExecutionStore();
        store.Schedules.Add(new ScheduleExecutionItem(schedule, 1));
        var executor = new RecordingScheduledDoorExecutor();
        var runner = new LocalScheduleRunner(store, executor, new InMemoryScheduleAlertStore(),
            new RecordingRetryDelay(), new ScheduleEvaluator(), time);

        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);

        executor.Commands.Should().Equal(expectedCommand);
        store.Occurrences.Should().ContainSingle().Which.DesiredState.Should().Be(holidayState);
        time.Advance(TimeSpan.FromDays(7));
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);

        executor.Commands.Should().Equal(expectedCommand, DoorCommand.AlwaysOpen);
        store.Occurrences.Should().HaveCount(2)
            .And.OnlyContain(item => item.Outcome == ScheduleOccurrenceOutcome.Completed);
    }

    [Fact]
    public async Task Existing_pending_occurrence_is_marked_unconfirmed_after_service_restart()
    {
        var fixture = ScheduleRunnerFixture.Successful();
        fixture.Store.Seed(new ScheduleOccurrenceRecord(
            Guid.NewGuid(),
            fixture.Schedule.Id,
            fixture.CurrentOccurrenceKey(),
            fixture.Time.GetUtcNow(),
            DesiredDoorState.RemainOpen,
            0,
            ScheduleOccurrenceOutcome.Pending,
            null,
            null));

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.Commands.Should().BeEmpty();
        fixture.Store.Occurrences.Should().ContainSingle()
            .Which.Outcome.Should().Be(ScheduleOccurrenceOutcome.Unconfirmed);
        fixture.Alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(LocalScheduleRunner.UnconfirmedAlertCode);
    }

    [Fact]
    public async Task Accepted_but_unconfirmed_command_is_not_marked_completed()
    {
        var fixture = ScheduleRunnerFixture.Successful();
        fixture.Executor.EnqueueResult(new ScheduleCommandResult(
            true,
            "ACCEPTED_UNCONFIRMED",
            StateConfirmed: false));

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Store.Occurrences.Should().ContainSingle()
            .Which.Outcome.Should().Be(ScheduleOccurrenceOutcome.Unconfirmed);
        fixture.Alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(LocalScheduleRunner.UnconfirmedAlertCode);
    }

    [Fact]
    public async Task Failure_retries_exactly_three_times_then_activates_alert()
    {
        var fixture = ScheduleRunnerFixture.AlwaysFails();

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.CallCount.Should().Be(3);
        fixture.Delay.Delays.Should().Equal(
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(15));
        fixture.Store.Occurrences.Should().ContainSingle()
            .Which.Outcome.Should().Be(ScheduleOccurrenceOutcome.Failed);
        fixture.Alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(LocalScheduleRunner.FailureAlertCode);
    }

    [Fact]
    public async Task Failed_occurrence_runs_again_only_after_explicit_retry_request()
    {
        var fixture = ScheduleRunnerFixture.AlwaysFails();
        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);
        var key = fixture.CurrentOccurrenceKey();

        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);
        fixture.Executor.CallCount.Should().Be(3);

        fixture.Store.RequestRetry(key);
        await fixture.Runner.ReconcileAsync(TestContext.Current.CancellationToken);

        fixture.Executor.CallCount.Should().Be(6);
    }

    [Fact]
    public async Task Separate_uncovered_gaps_on_the_same_day_execute_separate_commands()
    {
        var schedule = ScheduleFixtures.WithMondaySegments(
            ScheduleFixtures.Segment(
                "08:30:00",
                "18:00:00",
                DesiredDoorState.RemainOpen));
        var time = new DsControl.TestSupport.Time.FakeTimeProvider(
            new DateTimeOffset(2026, 7, 13, 8, 0, 0, TimeSpan.FromHours(8)));
        var store = new InMemoryScheduleExecutionStore();
        store.Schedules.Add(new ScheduleExecutionItem(schedule, 1));
        var executor = new RecordingScheduledDoorExecutor();
        var runner = new LocalScheduleRunner(
            store,
            executor,
            new InMemoryScheduleAlertStore(),
            new RecordingRetryDelay(),
            new ScheduleEvaluator(),
            time);

        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromHours(1));
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromHours(10));
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);
        await runner.ReconcileAsync(TestContext.Current.CancellationToken);

        executor.Commands.Should().Equal(
            DoorCommand.Close,
            DoorCommand.AlwaysOpen,
            DoorCommand.Close);
        store.Occurrences.Should().HaveCount(3);
    }

    [Fact]
    public async Task Broken_schedule_does_not_stop_reconciliation_of_other_schedules()
    {
        var time = new DsControl.TestSupport.Time.FakeTimeProvider(
            new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.FromHours(8)));
        var broken = ScheduleFixtures.WeekdaysOpen0830To1800(Guid.NewGuid()) with
        {
            TimeZoneId = "Not/AZone"
        };
        var healthy = ScheduleFixtures.WeekdaysOpen0830To1800(Guid.NewGuid());
        var store = new InMemoryScheduleExecutionStore();
        store.Schedules.Add(new ScheduleExecutionItem(broken, 1));
        store.Schedules.Add(new ScheduleExecutionItem(healthy, 1));
        var executor = new RecordingScheduledDoorExecutor();
        var alerts = new InMemoryScheduleAlertStore();
        var runner = new LocalScheduleRunner(store, executor, alerts,
            new RecordingRetryDelay(), new ScheduleEvaluator(), time);

        await runner.ReconcileAsync(TestContext.Current.CancellationToken);

        executor.Commands.Should().ContainSingle();
        store.Occurrences.Should().ContainSingle()
            .Which.ScheduleId.Should().Be(healthy.Id);
        alerts.Active.Should().ContainSingle()
            .Which.Code.Should().Be(LocalScheduleRunner.ReconcileFailureAlertCode);
    }

    [Fact]
    public void Occurrence_key_is_deterministic_and_revision_sensitive()
    {
        var date = new DateOnly(2026, 7, 15);
        var first = OccurrenceKey.Create(
            Guid.Parse("BE7E67E7-8259-44C9-8DB5-A20AC81CCEC5"),
            1,
            date,
            DesiredDoorState.RemainOpen,
            30_600);
        var same = OccurrenceKey.Create(
            Guid.Parse("BE7E67E7-8259-44C9-8DB5-A20AC81CCEC5"),
            1,
            date,
            DesiredDoorState.RemainOpen,
            30_600);
        var nextRevision = OccurrenceKey.Create(
            Guid.Parse("BE7E67E7-8259-44C9-8DB5-A20AC81CCEC5"),
            2,
            date,
            DesiredDoorState.RemainOpen,
            30_600);

        first.Should().Be(same);
        first.Should().HaveLength(64).And.MatchRegex("^[0-9A-F]{64}$");
        nextRevision.Should().NotBe(first);
    }

    [Fact]
    public void Occurrence_key_distinguishes_repeated_local_times_during_fall_back()
    {
        var date = new DateOnly(2026, 11, 1);
        var id = Guid.Parse("BE7E67E7-8259-44C9-8DB5-A20AC81CCEC5");

        var firstPass = OccurrenceKey.Create(id, 1, date, DesiredDoorState.RemainOpen, 3_600, 0);
        var secondPass = OccurrenceKey.Create(id, 1, date, DesiredDoorState.RemainOpen, 3_600, 1);
        var unindexed = OccurrenceKey.Create(id, 1, date, DesiredDoorState.RemainOpen, 3_600);

        // The second showing of the same wall-clock label must be a distinct occurrence;
        // without this, a completed 01:00 RemainOpen would suppress the post-fall-back 01:00.
        secondPass.Should().NotBe(firstPass);
        // Existing databases were written without the index; it must stay compatible.
        unindexed.Should().Be(firstPass);
    }
    [Fact]
    public async Task Shutdown_before_dispatch_leaves_current_period_executable_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = ScheduleRunnerFixture.Successful();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runner = new LocalScheduleRunner(f.Store, f.Executor, f.Alerts, new ObservingDelay(_ => cancel.Cancel()),
            new ScheduleEvaluator(), f.Time);
        var interrupted = () => runner.ReconcileAsync(cancel.Token);
        await interrupted.Should().ThrowAsync<OperationCanceledException>();
        f.Executor.CallCount.Should().Be(0);
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.Runner.ReconcileAsync(ct);
        await f.Runner.ReconcileAsync(ct);
        f.Executor.CallCount.Should().Be(1);
        f.Store.Occurrences.Should().ContainSingle().Which.Outcome.Should().Be(ScheduleOccurrenceOutcome.Completed);
        f.Alerts.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task Confirmed_next_period_resolves_previous_unconfirmed_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = ScheduleRunnerFixture.Successful();
        f.Executor.EnqueueResult(new ScheduleCommandResult(true, "UNCONFIRMED", false));
        await f.Runner.ReconcileAsync(ct);
        f.Alerts.Active.Should().ContainSingle().Which.Code.Should().Be(LocalScheduleRunner.UnconfirmedAlertCode);
        f.Time.Advance(TimeSpan.FromHours(9));
        await f.Runner.ReconcileAsync(ct);
        f.Executor.CallCount.Should().Be(2);
        f.Alerts.Active.Should().BeEmpty();
    }
}
