using DsControl.Core.Devices;

namespace DsControl.Core.Scheduling;

public sealed class LocalScheduleRunner
{
    public const string FailureAlertCode = "LOCAL_SCHEDULE_FAILED";
    public const string UnconfirmedAlertCode = "LOCAL_SCHEDULE_UNCONFIRMED";
    public const string ReconcileFailureAlertCode = "LOCAL_SCHEDULE_RECONCILE_FAILED";
    private const string UnconfirmedFailure = "SCHEDULE_STATE_UNCONFIRMED";
    private const string ReconcileFailure = "SCHEDULE_RECONCILE_FAILED";
    private const string DefaultFailure = "SCHEDULE_COMMAND_FAILED";
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15)
    ];

    private readonly IScheduleExecutionStore _store;
    private readonly IScheduledDoorExecutor _executor;
    private readonly IScheduleAlertStore _alerts;
    private readonly IRetryDelay _retryDelay;
    private readonly ScheduleEvaluator _evaluator;
    private readonly TimeProvider _timeProvider;

    public LocalScheduleRunner(
        IScheduleExecutionStore store,
        IScheduledDoorExecutor executor,
        IScheduleAlertStore alerts,
        IRetryDelay retryDelay,
        ScheduleEvaluator evaluator,
        TimeProvider timeProvider)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _alerts = alerts ?? throw new ArgumentNullException(nameof(alerts));
        _retryDelay = retryDelay ?? throw new ArgumentNullException(nameof(retryDelay));
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var schedules = await _store.ListEnabledLocalAsync(cancellationToken);
        foreach (var item in schedules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReconcileScheduleAsync(item, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // ponytail: one broken schedule (unknown time zone, corrupted
                // definition, store failure) must not stop the remaining schedules;
                // without this the loop aborts every round at the same item.
                await TryActivateReconcileAlertAsync(item, cancellationToken);
            }
        }
    }

    private async Task TryActivateReconcileAlertAsync(
        ScheduleExecutionItem item,
        CancellationToken cancellationToken)
    {
        try
        {
            var observedAt = _timeProvider.GetUtcNow();
            await _alerts.ActivateAsync(
                ReconcileFailureAlertCode,
                item.Definition.Id,
                item.Definition.DeviceId,
                ReconcileFailure,
                observedAt,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Alert activation is best-effort; a failing alert store must not
            // prevent the remaining schedules from being reconciled.
        }
    }

    private async Task ReconcileScheduleAsync(
        ScheduleExecutionItem item,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var evaluation = _evaluator.Evaluate(item.Definition, now);
        var occurrenceKey = OccurrenceKey.Create(
            item.Definition.Id,
            item.Revision,
            evaluation.LocalDate,
            evaluation.State,
            evaluation.SegmentBeginSeconds,
            evaluation.OccurrenceIndex);
        var existing = await _store.FindOccurrenceAsync(
            occurrenceKey,
            cancellationToken);
        if (existing?.Outcome is ScheduleOccurrenceOutcome.Completed
            or ScheduleOccurrenceOutcome.Failed
            or ScheduleOccurrenceOutcome.Unconfirmed
            or ScheduleOccurrenceOutcome.Superseded)
        {
            return;
        }

        if (existing?.Outcome == ScheduleOccurrenceOutcome.Pending)
        {
            var observedAt = _timeProvider.GetUtcNow();
            await _store.MarkUnconfirmedAsync(
                occurrenceKey,
                existing.Attempts,
                UnconfirmedFailure,
                observedAt,
                cancellationToken);
            await _alerts.ActivateAsync(
                UnconfirmedAlertCode,
                item.Definition.Id,
                item.Definition.DeviceId,
                UnconfirmedFailure,
                observedAt,
                cancellationToken);
            return;
        }

        var command = MapCommand(evaluation.State);
        var validUntilUtc = ManualCloseOverride.GetPeriodEndUtc(item.Definition, now);
        string? lastError = null;
        for (var attempt = 1; attempt <= RetryDelays.Length; attempt++)
        {
            await _retryDelay.DelayAsync(RetryDelays[attempt - 1], cancellationToken);
            // Reload one activation by primary key, not the whole list, on every retry.
            var current = await _store.GetEnabledLocalAsync(item.Definition.Id, cancellationToken);
            var dispatchAt = _timeProvider.GetUtcNow();
            if (current is null || current.Revision != item.Revision || dispatchAt >= validUntilUtc
                || _evaluator.Evaluate(current.Definition, dispatchAt) != evaluation)
            {
                if (attempt > 1 || existing is not null)
                    await _store.MarkSupersededAsync(occurrenceKey, attempt - 1, dispatchAt, cancellationToken);
                return;
            }
            // Claim only after the initial delay. A surviving Pending may already have reached the door.
            if (attempt == 1)
            {
                var claimed = existing is null
                    ? await _store.TryCreatePendingAsync(
                        new ScheduleOccurrenceRecord(Guid.NewGuid(), item.Definition.Id, occurrenceKey,
                            now, evaluation.State, 0, ScheduleOccurrenceOutcome.Pending, null, null),
                        cancellationToken)
                    : await _store.TryClaimRetryAsync(occurrenceKey, cancellationToken);
                if (!claimed) return;
            }
            ScheduleCommandResult result;
            try
            {
                result = await _executor.ExecuteAsync(
                    item.Definition.Id,
                    item.Definition.DeviceId,
                    item.Definition.DoorNumber,
                    command,
                    cancellationToken,
                    validUntilUtc,
                    item.Revision);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                result = new ScheduleCommandResult(false, DefaultFailure);
            }

            if (result.SafeError == DoorControlSafeErrors.CommandExpired)
            {
                await _store.MarkSupersededAsync(occurrenceKey, attempt, _timeProvider.GetUtcNow(), cancellationToken);
                return;
            }

            if (result.Succeeded)
            {
                var completedAt = _timeProvider.GetUtcNow();
                if (!result.StateConfirmed)
                {
                    await _store.MarkUnconfirmedAsync(
                        occurrenceKey,
                        attempt,
                        result.SafeError ?? UnconfirmedFailure,
                        completedAt,
                        cancellationToken);
                    await _alerts.ActivateAsync(
                        UnconfirmedAlertCode,
                        item.Definition.Id,
                        item.Definition.DeviceId,
                        result.SafeError ?? UnconfirmedFailure,
                        completedAt,
                        cancellationToken);
                    return;
                }

                await _store.MarkCompletedAsync(occurrenceKey, attempt, completedAt, cancellationToken);
                await _alerts.ResolveAsync(UnconfirmedAlertCode, item.Definition.Id, completedAt, cancellationToken);
                await _alerts.ResolveAsync(
                    FailureAlertCode,
                    item.Definition.Id,
                    completedAt,
                    cancellationToken);
                await _alerts.ResolveAsync(
                    ReconcileFailureAlertCode,
                    item.Definition.Id,
                    completedAt,
                    cancellationToken);
                return;
            }

            lastError = IsSafeError(result.SafeError)
                ? result.SafeError
                : DefaultFailure;
        }

        var failedAt = _timeProvider.GetUtcNow();
        await _store.MarkFailedAsync(
            occurrenceKey,
            RetryDelays.Length,
            lastError ?? DefaultFailure,
            failedAt,
            cancellationToken);
        await _alerts.ActivateAsync(
            FailureAlertCode,
            item.Definition.Id,
            item.Definition.DeviceId,
            lastError ?? DefaultFailure,
            failedAt,
            cancellationToken);
    }

    private static DoorCommand MapCommand(DesiredDoorState state) => state switch
    {
        DesiredDoorState.RemainOpen => DoorCommand.AlwaysOpen,
        DesiredDoorState.RemainClosed => DoorCommand.AlwaysClosed,
        DesiredDoorState.Normal => DoorCommand.Close,
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    private static bool IsSafeError(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character)
            || character is '_' or '-');
}
