using DsControl.Core.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed record ScheduleRecord(
    ScheduleDefinition Definition,
    ScheduleSyncState SyncState,
    string? LastError,
    long Revision,
    ScheduleExecutionItem? ActiveLocalSchedule = null);

public sealed class ScheduleRepository(DsControlDbContext dbContext)
{
    public async Task<IReadOnlyList<ScheduleRecord>> ListAsync(
        CancellationToken cancellationToken)
    {
        var entities = await QuerySchedules()
            .AsNoTracking()
            .OrderBy(schedule => schedule.Name)
            .ThenBy(schedule => schedule.Id)
            .ToArrayAsync(cancellationToken);
        return entities.Select(Map).ToArray();
    }

    public async Task<ScheduleRecord?> GetAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var entity = await QuerySchedules()
            .AsNoTracking()
            .SingleOrDefaultAsync(schedule => schedule.Id == id, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<ScheduleRecord> SaveAsync(
        ScheduleDefinition definition,
        ScheduleSyncState syncState,
        CancellationToken cancellationToken,
        string? lastError = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken);
        var entity = await dbContext.Schedules
            .Include(schedule => schedule.WeeklyRules)
                .ThenInclude(rule => rule.Segments)
            .Include(schedule => schedule.HolidayExceptions)
                .ThenInclude(holiday => holiday.Segments)
            .SingleOrDefaultAsync(
                schedule => schedule.Id == definition.Id,
                cancellationToken);
        if (entity is null)
        {
            entity = new ScheduleEntity
            {
                Id = definition.Id,
                DeviceId = definition.DeviceId,
                DoorNumber = definition.DoorNumber,
                Name = definition.Name,
                Mode = definition.Mode,
                TimeZoneId = definition.TimeZoneId,
                Enabled = definition.Enabled,
                SyncState = syncState,
                LastError = lastError,
                Revision = 1
            };
            dbContext.Schedules.Add(entity);
        }
        else
        {
            ScheduleExecutionItem? active;
            try
            {
                // A corrupt snapshot here used to abort the save, which blocked the very
                // repair flow (re-save or disable) the corruption alert tells the operator
                // to use. Treat it as "no active local schedule" and let the save proceed.
                active = MapActiveLocal(entity);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                active = null;
            }

            if (active is not null)
            {
                if (definition.Mode != ExecutionMode.Local || definition.DeviceId != active.Definition.DeviceId
                    || definition.DoorNumber != active.Definition.DoorNumber)
                    throw new InvalidOperationException("Deactivate the local schedule before changing its target or mode.");
                entity.ActiveLocalScheduleJson ??= LocalScheduleSnapshot.Serialize(active.Definition, active.Revision);
            }
            dbContext.ScheduleSegments.RemoveRange(
                entity.WeeklyRules.SelectMany(rule => rule.Segments));
            dbContext.ScheduleSegments.RemoveRange(
                entity.HolidayExceptions.SelectMany(holiday => holiday.Segments));
            dbContext.WeeklyRules.RemoveRange(entity.WeeklyRules);
            dbContext.HolidayExceptions.RemoveRange(entity.HolidayExceptions);
            await dbContext.SaveChangesAsync(cancellationToken);

            entity.DeviceId = definition.DeviceId;
            entity.DoorNumber = definition.DoorNumber;
            entity.Name = definition.Name;
            entity.Mode = definition.Mode;
            entity.TimeZoneId = definition.TimeZoneId;
            entity.Enabled = definition.Enabled;
            entity.SyncState = syncState;
            entity.LastError = lastError;
            entity.Revision = checked(entity.Revision + 1);
        }

        AddChildren(entity, definition);
        if (syncState == ScheduleSyncState.Synced && definition.Mode == ExecutionMode.Local && definition.Enabled)
            entity.ActiveLocalScheduleJson = LocalScheduleSnapshot.Serialize(definition, entity.Revision);
        else if (syncState == ScheduleSyncState.Disabled)
            entity.ActiveLocalScheduleJson = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var entity = await dbContext.Schedules.SingleOrDefaultAsync(
            schedule => schedule.Id == id,
            cancellationToken);
        if (entity is null)
        {
            return false;
        }

        dbContext.Schedules.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> UpdateStateAsync(
        Guid id,
        ScheduleSyncState syncState,
        string? lastError,
        CancellationToken cancellationToken)
    {
        var entity = await QuerySchedules().SingleOrDefaultAsync(
            schedule => schedule.Id == id,
            cancellationToken);
        if (entity is null)
        {
            return false;
        }

        entity.SyncState = syncState;
        entity.LastError = lastError;
        if (syncState == ScheduleSyncState.Synced && entity.Mode == ExecutionMode.Local && entity.Enabled)
            entity.ActiveLocalScheduleJson = LocalScheduleSnapshot.Serialize(MapDefinition(entity), entity.Revision);
        else if (syncState is ScheduleSyncState.Disabled || entity.Mode == ExecutionMode.Device)
            entity.ActiveLocalScheduleJson = null;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    private IQueryable<ScheduleEntity> QuerySchedules() =>
        dbContext.Schedules
            .Include(schedule => schedule.WeeklyRules)
                .ThenInclude(rule => rule.Segments)
            .Include(schedule => schedule.HolidayExceptions)
                .ThenInclude(holiday => holiday.Segments);

    private static void AddChildren(
        ScheduleEntity entity,
        ScheduleDefinition definition)
    {
        entity.WeeklyRules.Clear();
        foreach (var rule in definition.WeeklyRules)
        {
            entity.WeeklyRules.Add(new WeeklyRuleEntity
            {
                DayOfWeek = rule.Day,
                Segments = rule.Segments
                    .Select((segment, index) => MapSegment(segment, index))
                    .ToArray()
            });
        }

        entity.HolidayExceptions.Clear();
        foreach (var holiday in definition.Holidays)
        {
            entity.HolidayExceptions.Add(new HolidayExceptionEntity
            {
                BeginDate = holiday.BeginDate,
                EndDate = holiday.EndDate,
                Name = holiday.Name,
                Segments = holiday.Segments
                    .Select((segment, index) => MapSegment(segment, index))
                    .ToArray()
            });
        }
    }

    private static ScheduleSegmentEntity MapSegment(
        ScheduleSegment segment,
        int index) =>
        new()
        {
            BeginSeconds = segment.Begin.Seconds,
            EndSeconds = segment.End.Seconds,
            DesiredState = segment.State,
            SortOrder = index
        };

    private static ScheduleRecord Map(ScheduleEntity entity)
    {
        // A corrupt activation snapshot must not take down list/get/save flows: the operator
        // needs those flows working to repair or disable the schedule the alert points at.
        ScheduleExecutionItem? activeLocal;
        try
        {
            activeLocal = MapActiveLocal(entity);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            activeLocal = null;
        }

        return new ScheduleRecord(MapDefinition(entity), entity.SyncState, entity.LastError,
            entity.Revision, activeLocal);
    }

    internal static ScheduleExecutionItem? MapActiveLocal(ScheduleEntity entity)
    {
        if (entity.ActiveLocalScheduleJson is { } json)
        {
            var active = LocalScheduleSnapshot.Deserialize(json);
            if (active.Definition.Id != entity.Id || active.Definition.DeviceId != entity.DeviceId
                || active.Definition.DoorNumber != entity.DoorNumber || entity.Mode != ExecutionMode.Local
                || active.Revision > entity.Revision)
                throw new InvalidDataException("Local activation snapshot identity is invalid.");
            return active;
        }
        // Old synchronized local plans remain active; old drafts never gain activation.
        return entity.Mode == ExecutionMode.Local && entity.Enabled && entity.SyncState == ScheduleSyncState.Synced
            ? new ScheduleExecutionItem(MapDefinition(entity), entity.Revision) : null;
    }

    private static ScheduleDefinition MapDefinition(ScheduleEntity entity) => new(
            entity.Id,
            entity.DeviceId,
            entity.DoorNumber,
            entity.Name,
            entity.Mode,
            entity.TimeZoneId,
            entity.Enabled,
            entity.WeeklyRules
                .OrderBy(rule => rule.DayOfWeek)
                .Select(rule => new WeeklyRule(
                    rule.DayOfWeek,
                    rule.Segments
                        .OrderBy(segment => segment.SortOrder)
                        .Select(MapSegment))),
            entity.HolidayExceptions
                .OrderBy(holiday => holiday.BeginDate)
                .ThenBy(holiday => holiday.EndDate)
                .Select(holiday => new HolidayException(
                    holiday.BeginDate,
                    holiday.EndDate,
                    holiday.Segments
                        .OrderBy(segment => segment.SortOrder)
                        .Select(MapSegment),
                    holiday.Name)));

    private static ScheduleSegment MapSegment(ScheduleSegmentEntity entity) =>
        new(
            new LocalTime(entity.BeginSeconds),
            new LocalTime(entity.EndSeconds),
            entity.DesiredState);
}
