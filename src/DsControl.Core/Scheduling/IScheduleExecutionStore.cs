using DsControl.Core.Devices;

namespace DsControl.Core.Scheduling;

public enum ScheduleOccurrenceOutcome
{
    Pending = 1,
    Completed = 2,
    Failed = 3,
    RetryRequested = 4,
    Unconfirmed = 5,
    Superseded = 6
}

public sealed record ScheduleExecutionItem(
    ScheduleDefinition Definition,
    long Revision);

public sealed record ScheduleOccurrenceRecord(
    Guid Id,
    Guid ScheduleId,
    string OccurrenceKey,
    DateTimeOffset DueAt,
    DesiredDoorState DesiredState,
    int Attempts,
    ScheduleOccurrenceOutcome Outcome,
    string? LastError,
    DateTimeOffset? CompletedAt);

public sealed record ScheduleCommandResult(
    bool Succeeded,
    string? SafeError,
    bool StateConfirmed = true);

public interface IScheduleExecutionStore
{
    Task<IReadOnlyList<ScheduleExecutionItem>> ListEnabledLocalAsync(
        CancellationToken cancellationToken);

    Task<ScheduleExecutionItem?> GetEnabledLocalAsync(Guid scheduleId, CancellationToken cancellationToken);

    Task<ScheduleOccurrenceRecord?> FindOccurrenceAsync(
        string occurrenceKey,
        CancellationToken cancellationToken);

    Task<bool> TryCreatePendingAsync(
        ScheduleOccurrenceRecord occurrence,
        CancellationToken cancellationToken);

    Task MarkCompletedAsync(
        string occurrenceKey,
        int attempts,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    Task MarkFailedAsync(
        string occurrenceKey,
        int attempts,
        string safeError,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    Task MarkUnconfirmedAsync(
        string occurrenceKey,
        int attempts,
        string safeError,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);

    Task MarkSupersededAsync(string occurrenceKey, int attempts, DateTimeOffset observedAt,
        CancellationToken cancellationToken);

    Task<bool> TryClaimRetryAsync(string occurrenceKey, CancellationToken cancellationToken);

    Task<bool> RequestRetryAsync(
        string occurrenceKey,
        CancellationToken cancellationToken);
}

public interface IScheduledDoorExecutor
{
    Task<ScheduleCommandResult> ExecuteAsync(
        Guid scheduleId,
        Guid deviceId,
        int doorNumber,
        DoorCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset? validUntilUtc = null,
        long? expectedRevision = null);
}

public interface IRetryDelay
{
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public interface IScheduleAlertStore
{
    Task ActivateAsync(
        string code,
        Guid? scheduleId,
        Guid? deviceId,
        string safeMessage,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);

    Task ResolveAsync(
        string code,
        Guid? scheduleId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
}
