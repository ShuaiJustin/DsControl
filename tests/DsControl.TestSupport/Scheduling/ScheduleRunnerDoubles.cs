using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.TestSupport.Time;

namespace DsControl.TestSupport.Scheduling;

public sealed class RecordingScheduledDoorExecutor : IScheduledDoorExecutor
{
    private readonly Queue<ScheduleCommandResult> _results = new();

    public List<DoorCommand> Commands { get; } = [];

    public List<DateTimeOffset?> Deadlines { get; } = [];

    public int CallCount => Commands.Count;

    public void EnqueueResult(ScheduleCommandResult result) => _results.Enqueue(result);

    public Task<ScheduleCommandResult> ExecuteAsync(
        Guid scheduleId,
        Guid deviceId,
        int doorNumber,
        DoorCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset? validUntilUtc = null,
        long? expectedRevision = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Commands.Add(command);
        Deadlines.Add(validUntilUtc);
        return Task.FromResult(
            _results.TryDequeue(out var result)
                ? result
                : new ScheduleCommandResult(true, null));
    }
}

public sealed class RecordingRetryDelay : IRetryDelay
{
    public List<TimeSpan> Delays { get; } = [];

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delays.Add(delay);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryScheduleExecutionStore : IScheduleExecutionStore
{
    private readonly Dictionary<string, ScheduleOccurrenceRecord> _occurrences =
        new(StringComparer.Ordinal);

    public List<ScheduleExecutionItem> Schedules { get; } = [];

    public IReadOnlyCollection<ScheduleOccurrenceRecord> Occurrences =>
        _occurrences.Values.ToArray();

    public Task<IReadOnlyList<ScheduleExecutionItem>> ListEnabledLocalAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ScheduleExecutionItem>>(
            Schedules.Where(item => item.Definition.Enabled
                && item.Definition.Mode == ExecutionMode.Local).ToArray());
    }

    public Task<ScheduleExecutionItem?> GetEnabledLocalAsync(Guid scheduleId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Schedules.SingleOrDefault(item => item.Definition.Id == scheduleId
            && item.Definition.Enabled && item.Definition.Mode == ExecutionMode.Local));
    }

    public Task MarkSupersededAsync(string occurrenceKey, int attempts, DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _occurrences[occurrenceKey] = _occurrences[occurrenceKey] with
        {
            Attempts = attempts, Outcome = ScheduleOccurrenceOutcome.Superseded, CompletedAt = observedAt
        };
        return Task.CompletedTask;
    }

    public Task<ScheduleOccurrenceRecord?> FindOccurrenceAsync(
        string occurrenceKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_occurrences.GetValueOrDefault(occurrenceKey));
    }

    public Task<bool> TryCreatePendingAsync(
        ScheduleOccurrenceRecord occurrence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_occurrences.TryAdd(occurrence.OccurrenceKey, occurrence));
    }

    public Task MarkCompletedAsync(
        string occurrenceKey,
        int attempts,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _occurrences[occurrenceKey] = _occurrences[occurrenceKey] with
        {
            Attempts = attempts,
            Outcome = ScheduleOccurrenceOutcome.Completed,
            LastError = null,
            CompletedAt = completedAt
        };
        return Task.CompletedTask;
    }

    public Task MarkFailedAsync(
        string occurrenceKey,
        int attempts,
        string safeError,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _occurrences[occurrenceKey] = _occurrences[occurrenceKey] with
        {
            Attempts = attempts,
            Outcome = ScheduleOccurrenceOutcome.Failed,
            LastError = safeError,
            CompletedAt = completedAt
        };
        return Task.CompletedTask;
    }

    public Task MarkUnconfirmedAsync(
        string occurrenceKey,
        int attempts,
        string safeError,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _occurrences[occurrenceKey] = _occurrences[occurrenceKey] with
        {
            Attempts = attempts,
            Outcome = ScheduleOccurrenceOutcome.Unconfirmed,
            LastError = safeError,
            CompletedAt = observedAt
        };
        return Task.CompletedTask;
    }

    public Task<bool> TryClaimRetryAsync(string occurrenceKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_occurrences.TryGetValue(occurrenceKey, out var occurrence)
            || occurrence.Outcome != ScheduleOccurrenceOutcome.RetryRequested)
            return Task.FromResult(false);
        _occurrences[occurrenceKey] = occurrence with { Outcome = ScheduleOccurrenceOutcome.Pending };
        return Task.FromResult(true);
    }

    public Task<bool> RequestRetryAsync(
        string occurrenceKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_occurrences.TryGetValue(occurrenceKey, out var occurrence))
        {
            return Task.FromResult(false);
        }

        _occurrences[occurrenceKey] = occurrence with
        {
            Outcome = ScheduleOccurrenceOutcome.RetryRequested,
            CompletedAt = null
        };
        return Task.FromResult(true);
    }

    public void Seed(ScheduleOccurrenceRecord occurrence) =>
        _occurrences[occurrence.OccurrenceKey] = occurrence;

    public void RequestRetry(string occurrenceKey) =>
        RequestRetryAsync(occurrenceKey, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
}

public sealed class InMemoryScheduleAlertStore : IScheduleAlertStore
{
    public List<(string Code, Guid? ScheduleId, string SafeMessage)> Active { get; } = [];

    public Task ActivateAsync(
        string code,
        Guid? scheduleId,
        Guid? deviceId,
        string safeMessage,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Active.RemoveAll(item => item.Code == code && item.ScheduleId == scheduleId);
        Active.Add((code, scheduleId, safeMessage));
        return Task.CompletedTask;
    }

    public Task ResolveAsync(
        string code,
        Guid? scheduleId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Active.RemoveAll(item => item.Code == code && item.ScheduleId == scheduleId);
        return Task.CompletedTask;
    }
}

public sealed class ScheduleRunnerFixture
{
    private ScheduleRunnerFixture(bool alwaysFail)
    {
        Time = new FakeTimeProvider(
            new DateTimeOffset(2026, 7, 15, 10, 0, 0, TimeSpan.FromHours(8)));
        Store = new InMemoryScheduleExecutionStore();
        Executor = new RecordingScheduledDoorExecutor();
        Delay = new RecordingRetryDelay();
        Alerts = new InMemoryScheduleAlertStore();
        Schedule = ScheduleFixtures.WeekdaysOpen0830To1800();
        Store.Schedules.Add(new ScheduleExecutionItem(Schedule, 1));
        if (alwaysFail)
        {
            for (var index = 0; index < 6; index++)
            {
                Executor.EnqueueResult(new ScheduleCommandResult(false, "DEVICE_OFFLINE"));
            }
        }

        Runner = new LocalScheduleRunner(
            Store,
            Executor,
            Alerts,
            Delay,
            new ScheduleEvaluator(),
            Time);
    }

    public FakeTimeProvider Time { get; }

    public InMemoryScheduleExecutionStore Store { get; }

    public RecordingScheduledDoorExecutor Executor { get; }

    public RecordingRetryDelay Delay { get; }

    public InMemoryScheduleAlertStore Alerts { get; }

    public ScheduleDefinition Schedule { get; }

    public LocalScheduleRunner Runner { get; }

    public static ScheduleRunnerFixture Successful() => new(alwaysFail: false);

    public static ScheduleRunnerFixture AlwaysFails() => new(alwaysFail: true);

    public string CurrentOccurrenceKey()
    {
        var evaluation = new ScheduleEvaluator().Evaluate(Schedule, Time.GetUtcNow());
        return OccurrenceKey.Create(
            Schedule.Id,
            1,
            evaluation.LocalDate,
            evaluation.State,
            evaluation.SegmentBeginSeconds);
    }
}
