using DsControl.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed class EfScheduleExecutionStore(
    IDbContextFactory<DsControlDbContext> contextFactory,
    IScheduleAlertStore? alerts = null)
    : IScheduleExecutionStore
{
    public const string CorruptAlertCode = "LOCAL_SCHEDULE_CORRUPT";

    private const string CorruptAlertMessage = "计划数据损坏，已跳过执行，请重新保存或停用该计划。";

    private readonly HashSet<Guid> _reportedCorruption = [];

    public async Task<IReadOnlyList<ScheduleExecutionItem>> ListEnabledLocalAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var schedules = await context.Schedules
            .AsNoTracking()
            .Where(schedule => schedule.ActiveLocalScheduleJson != null
                || schedule.Enabled && schedule.Mode == ExecutionMode.Local && schedule.SyncState == ScheduleSyncState.Synced)
            .Include(schedule => schedule.WeeklyRules)
                .ThenInclude(rule => rule.Segments)
            .Include(schedule => schedule.HolidayExceptions)
                .ThenInclude(holiday => holiday.Segments)
            .OrderBy(schedule => schedule.Id)
            .ToArrayAsync(cancellationToken);

        var items = new List<ScheduleExecutionItem>(schedules.Length);
        var stillCorrupt = new HashSet<Guid>();
        var scheduleIds = new HashSet<Guid>(schedules.Select(schedule => schedule.Id));
        foreach (var schedule in schedules)
        {
            ScheduleExecutionItem? item;
            try
            {
                item = ScheduleRepository.MapActiveLocal(schedule);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One corrupt activation snapshot used to abort the whole query, which silently
                // stopped every other door's schedule. Skip the broken row and make it visible.
                stillCorrupt.Add(schedule.Id);
                await ReportCorruptionAsync(schedule.Id, cancellationToken);
                continue;
            }

            if (item is not null)
            {
                items.Add(item);
            }
        }

        // Stale LOCAL_SCHEDULE_CORRUPT alerts must be cleared for schedules that became healthy,
        // were disabled, or were deleted — including alerts persisted by a previous process,
        // because the in-memory set starts empty after every restart. This query is the source
        // of truth, so resolution no longer depends on remembering what was reported. Deleting
        // the schedule nulls the alert's ScheduleId, so null-id alerts are resolved too unless
        // the current round still reports corruption.
        if (alerts is not null)
        {
            await using var alertContext = await contextFactory.CreateDbContextAsync(cancellationToken);
            var staleAlerts = await alertContext.Alerts
                .AsNoTracking()
                .Where(item => item.Active && item.Code == CorruptAlertCode)
                .Select(item => new { item.Id, item.ScheduleId })
                .ToArrayAsync(cancellationToken);
            foreach (var stale in staleAlerts
                .Where(item => item.ScheduleId is null || !stillCorrupt.Contains(item.ScheduleId.Value)
                    || !scheduleIds.Contains(item.ScheduleId.Value)))
            {
                await ClearCorruptionAsync(stale.ScheduleId, cancellationToken);
            }
        }

        return items;
    }

    private async Task ReportCorruptionAsync(Guid scheduleId, CancellationToken cancellationToken)
    {
        bool added;
        lock (_reportedCorruption)
        {
            added = _reportedCorruption.Add(scheduleId);
        }

        // Always attempt the write, even when the id was seen before: a previous attempt may
        // have failed, and the in-memory set must never become the reason a corrupt schedule
        // silently runs without its alert. EfScheduleAlertStore.ActivateAsync is idempotent.
        if (alerts is null)
        {
            return;
        }

        _ = added;

        try
        {
            await alerts.ActivateAsync(
                CorruptAlertCode,
                scheduleId,
                null,
                CorruptAlertMessage,
                DateTimeOffset.UtcNow,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Alerting must never turn a corrupt row back into a full scheduling outage.
        }
    }

    private async Task ClearCorruptionAsync(Guid? scheduleId, CancellationToken cancellationToken)
    {
        if (scheduleId is not null)
        {
            lock (_reportedCorruption)
            {
                _reportedCorruption.Remove(scheduleId.Value);
            }
        }

        if (alerts is null)
        {
            return;
        }

        try
        {
            await alerts.ResolveAsync(CorruptAlertCode, scheduleId, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Same as above: alert bookkeeping is not allowed to stop scheduling.
        }
    }

    public async Task<ScheduleExecutionItem?> GetEnabledLocalAsync(Guid scheduleId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Schedules.AsNoTracking()
            .Include(schedule => schedule.WeeklyRules).ThenInclude(rule => rule.Segments)
            .Include(schedule => schedule.HolidayExceptions).ThenInclude(holiday => holiday.Segments)
            .SingleOrDefaultAsync(schedule => schedule.Id == scheduleId, cancellationToken);
        return entity is null ? null : ScheduleRepository.MapActiveLocal(entity);
    }

    public Task MarkSupersededAsync(string occurrenceKey, int attempts, DateTimeOffset observedAt,
        CancellationToken cancellationToken) => UpdateOccurrenceAsync(occurrenceKey, attempts,
            ScheduleOccurrenceOutcome.Superseded, null, observedAt, cancellationToken);

    public async Task<ScheduleOccurrenceRecord?> FindOccurrenceAsync(
        string occurrenceKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(occurrenceKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var occurrence = await context.ScheduleOccurrences
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.OccurrenceKey == occurrenceKey,
                cancellationToken);
        return occurrence is null ? null : MapOccurrence(occurrence);
    }

    public async Task<bool> TryCreatePendingAsync(
        ScheduleOccurrenceRecord occurrence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.ScheduleOccurrences.Add(new ScheduleOccurrenceEntity
        {
            Id = occurrence.Id,
            ScheduleId = occurrence.ScheduleId,
            OccurrenceKey = occurrence.OccurrenceKey,
            DueAt = occurrence.DueAt,
            DesiredState = occurrence.DesiredState,
            Attempts = occurrence.Attempts,
            Outcome = ScheduleOccurrenceOutcome.Pending.ToString(),
            LastError = null,
            CompletedAt = null
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (IsOccurrenceKeyConflict(exception))
        {
            return false;
        }
    }

    public Task MarkCompletedAsync(
        string occurrenceKey,
        int attempts,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken) =>
        UpdateOccurrenceAsync(
            occurrenceKey,
            attempts,
            ScheduleOccurrenceOutcome.Completed,
            null,
            completedAt,
            cancellationToken);

    public Task MarkFailedAsync(
        string occurrenceKey,
        int attempts,
        string safeError,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken) =>
        UpdateOccurrenceAsync(
            occurrenceKey,
            attempts,
            ScheduleOccurrenceOutcome.Failed,
            safeError,
            completedAt,
            cancellationToken);

    public Task MarkUnconfirmedAsync(
        string occurrenceKey,
        int attempts,
        string safeError,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken) =>
        UpdateOccurrenceAsync(
            occurrenceKey,
            attempts,
            ScheduleOccurrenceOutcome.Unconfirmed,
            safeError,
            observedAt,
            cancellationToken);

    public Task<bool> RequestRetryAsync(string occurrenceKey, CancellationToken cancellationToken) =>
        TransitionRetryAsync(occurrenceKey, ScheduleOccurrenceOutcome.Failed,
            ScheduleOccurrenceOutcome.RetryRequested, cancellationToken);

    public Task<bool> TryClaimRetryAsync(string occurrenceKey, CancellationToken cancellationToken) =>
        TransitionRetryAsync(occurrenceKey, ScheduleOccurrenceOutcome.RetryRequested,
            ScheduleOccurrenceOutcome.Pending, cancellationToken);

    private async Task<bool> TransitionRetryAsync(string occurrenceKey, ScheduleOccurrenceOutcome expected,
        ScheduleOccurrenceOutcome next, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(occurrenceKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var from = expected.ToString();
        var to = next.ToString();
        return await context.ScheduleOccurrences
            .Where(item => item.OccurrenceKey == occurrenceKey && item.Outcome == from)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Outcome, to)
                .SetProperty(item => item.CompletedAt, (DateTimeOffset?)null), cancellationToken) == 1;
    }

    private async Task UpdateOccurrenceAsync(
        string occurrenceKey,
        int attempts,
        ScheduleOccurrenceOutcome outcome,
        string? safeError,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(occurrenceKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var occurrence = await context.ScheduleOccurrences.SingleOrDefaultAsync(
            item => item.OccurrenceKey == occurrenceKey,
            cancellationToken) ?? throw new InvalidOperationException("Schedule occurrence was not found.");
        occurrence.Attempts = attempts;
        occurrence.Outcome = outcome.ToString();
        occurrence.LastError = safeError;
        occurrence.CompletedAt = completedAt;
        await context.SaveChangesAsync(cancellationToken);
    }

    private static ScheduleOccurrenceRecord MapOccurrence(
        ScheduleOccurrenceEntity occurrence)
    {
        if (!Enum.TryParse<ScheduleOccurrenceOutcome>(occurrence.Outcome, out var outcome))
        {
            throw new InvalidDataException("Schedule occurrence outcome is invalid.");
        }

        return new ScheduleOccurrenceRecord(
            occurrence.Id,
            occurrence.ScheduleId,
            occurrence.OccurrenceKey,
            occurrence.DueAt,
            occurrence.DesiredState,
            occurrence.Attempts,
            outcome,
            occurrence.LastError,
            occurrence.CompletedAt);
    }

    private static bool IsOccurrenceKeyConflict(DbUpdateException exception) =>
        exception.InnerException is SqliteException { SqliteErrorCode: 19 } sqliteException
        && sqliteException.Message.Contains(
            "ScheduleOccurrences.OccurrenceKey",
            StringComparison.Ordinal);
}

public sealed class EfScheduleAlertStore(
    IDbContextFactory<DsControlDbContext> contextFactory)
    : IScheduleAlertStore
{
    public async Task ActivateAsync(
        string code,
        Guid? scheduleId,
        Guid? deviceId,
        string safeMessage,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var matchingAlerts = await context.Alerts
            .Where(item => item.Code == code
                && item.ScheduleId == scheduleId
                && item.DeviceId == deviceId)
            .ToArrayAsync(cancellationToken);
        var alert = matchingAlerts
            .OrderByDescending(item => item.Active)
            .ThenByDescending(item => item.LastSeenAt)
            .FirstOrDefault();
        if (alert is null)
        {
            alert = new AlertEntity
            {
                Id = Guid.NewGuid(),
                Code = code,
                Severity = "Critical",
                Message = safeMessage,
                DeviceId = deviceId,
                ScheduleId = scheduleId,
                Active = true,
                FirstSeenAt = observedAt,
                LastSeenAt = observedAt
            };
            context.Alerts.Add(alert);
        }
        else
        {
            alert.Active = true;
            alert.Message = safeMessage;
            alert.LastSeenAt = observedAt;
            alert.AcknowledgedAt = null;
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task ResolveAsync(
        string code,
        Guid? scheduleId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var alerts = await context.Alerts
            .Where(item => item.Active
                && item.Code == code
                && item.ScheduleId == scheduleId)
            .ToArrayAsync(cancellationToken);
        foreach (var alert in alerts)
        {
            alert.Active = false;
            alert.LastSeenAt = observedAt;
        }

        if (alerts.Length > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
