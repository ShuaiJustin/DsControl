using DsControl.Core.Auditing;
using DsControl.Core.Devices;

namespace DsControl.Core.Scheduling;

public sealed record DevicePlanSyncResult(
    ScheduleSyncState State,
    int? PlanNumber,
    string? SafeError,
    Guid CorrelationId);

public sealed class DevicePlanSyncService
{
    public const string OutOfSyncAlertCode = "DEVICE_SCHEDULE_OUT_OF_SYNC";
    public const string RollbackFailedAlertCode = "DEVICE_SCHEDULE_ROLLBACK_FAILED";
    public const string ReadbackMismatchError = "DEVICE_PLAN_READBACK_MISMATCH";
    public const string SyncFailedError = "DEVICE_PLAN_SYNC_FAILED";
    public const string WriteForbiddenError = "DEVICE_PLAN_WRITE_FORBIDDEN";
    public const string WriteRejectedError = "DEVICE_PLAN_WRITE_REJECTED";
    public const string RollbackFailedError = "DEVICE_PLAN_ROLLBACK_FAILED";
    public const string UnassignFailedError = "DEVICE_PLAN_UNASSIGN_FAILED";
    public const string RequiresResyncError = "DEVICE_PLAN_REQUIRES_RESYNC";
    public const string AssignmentChangedError = "DEVICE_PLAN_ASSIGNMENT_CHANGED";

    private readonly IDevicePlanGateway _gateway;
    private readonly IDevicePlanSnapshotStore _snapshots;
    private readonly IAuditLog _audit;
    private readonly IScheduleAlertStore _alerts;
    private readonly DeviceOperationLock _operationLock;
    private readonly TimeProvider _timeProvider;

    public DevicePlanSyncService(
        IDevicePlanGateway gateway,
        IDevicePlanSnapshotStore snapshots,
        IAuditLog audit,
        IScheduleAlertStore alerts,
        DeviceOperationLock operationLock,
        TimeProvider timeProvider)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _alerts = alerts ?? throw new ArgumentNullException(nameof(alerts));
        _operationLock = operationLock ?? throw new ArgumentNullException(nameof(operationLock));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task<DevicePlanSyncResult> SyncAsync(
        ScheduleDefinition schedule,
        bool adoptionConfirmed,
        CancellationToken cancellationToken,
        bool requireOwnedAssignment = false)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var correlationId = Guid.NewGuid();
        if (!schedule.Enabled && schedule.Mode == ExecutionMode.Device)
        {
            var unassigned = await UnassignAsync(schedule, cancellationToken);
            return new DevicePlanSyncResult(
                unassigned ? ScheduleSyncState.Disabled : ScheduleSyncState.OutOfSync,
                null, unassigned ? null : UnassignFailedError, correlationId);
        }
        DevicePlanSyncResult? result = null;
        await using var lease = await _operationLock.AcquireAsync(
            schedule.DeviceId,
            cancellationToken);
        try
        {
            if (schedule.Mode != ExecutionMode.Device || schedule.DoorNumber < 1)
            {
                return result = new DevicePlanSyncResult(
                    ScheduleSyncState.OutOfSync,
                    null,
                    SyncFailedError,
                    correlationId);
            }

            var inventory = await _gateway.InspectAsync(
                schedule.DeviceId,
                schedule.DoorNumber,
                cancellationToken);
            var selected = requireOwnedAssignment
                ? (PlanNumber: inventory.AssignedPlanNumber ?? 0,
                    Existing: inventory.Slots.SingleOrDefault(slot => slot.PlanNumber == inventory.AssignedPlanNumber))
                : SelectPlan(inventory, schedule.Id);
            if (requireOwnedAssignment
                && (inventory.AssignedPlanNumber != selected.PlanNumber
                    || selected.Existing is null
                    || !DevicePlanOwnership.IsOwnedBy(schedule.Id, selected.Existing.TemplateName)))
            {
                return result = new DevicePlanSyncResult(
                    ScheduleSyncState.OutOfSync, selected.PlanNumber, AssignmentChangedError, correlationId);
            }

            var assigned = inventory.Slots.SingleOrDefault(slot => slot.PlanNumber == inventory.AssignedPlanNumber);
            if (selected.Existing is null || inventory.AssignedPlanNumber is null
                || inventory.AssignedPlanNumber != 0 && assigned is null)
                throw new InvalidDataException("Cannot determine the current device plan assignment.");
            if (!adoptionConfirmed &&
                (assigned is not null && !DevicePlanOwnership.IsOwnedBy(schedule.Id, assigned.TemplateName)
                || !IsFree(selected.Existing, inventory)
                    && !DevicePlanOwnership.IsOwnedBy(schedule.Id, selected.Existing.TemplateName)))
            {
                return result = new DevicePlanSyncResult(
                    ScheduleSyncState.PendingAdoption,
                    selected.PlanNumber,
                    null,
                    correlationId);
            }

            var desired = (await _gateway.CreateDesiredResourcesAsync(
                    CurrentDeviceSchedule(schedule),
                    selected.PlanNumber,
                    cancellationToken))
                .OrderBy(resource => resource.Kind)
                .ThenBy(resource => resource.Number)
                .ToArray();
            // The previous template may reference a different group or noncontiguous holiday IDs.
            // O(S + D) lookup work, one extra read for each previously unreferenced target.
            var originals = selected.Existing.SnapshotResources.ToDictionary(item => (item.Kind, item.Number));
            var otherSlots = inventory.Slots.Where(slot => slot.PlanNumber != selected.PlanNumber);
            // Template 2 can reference week 1 even though its own slot snapshot contains week 2.
            var otherWeeks = otherSlots.Select(slot => slot.WeekPlanNo).ToHashSet();
            var otherHolidays = otherSlots
                .SelectMany(slot => slot.SnapshotResources)
                .Where(item => item.Kind is DevicePlanResourceKind.HolidayPlan or DevicePlanResourceKind.HolidayGroup)
                .ToLookup(item => (item.Kind, item.Number));
            foreach (var target in desired)
            {
                var key = (target.Kind, target.Number);
                var sharedWeek = target.Kind == DevicePlanResourceKind.WeekPlan && otherWeeks.Contains(target.Number);
                var previous = sharedWeek ? originals.GetValueOrDefault(key) : otherHolidays[key].FirstOrDefault();
                var occupied = sharedWeek || previous is not null;
                if (!occupied)
                {
                    if (originals.ContainsKey(key)) continue;
                    (previous, occupied) = await _gateway.InspectUnreferencedAsync(
                        schedule.DeviceId, target, cancellationToken);
                }
                if (occupied && (requireOwnedAssignment || !adoptionConfirmed))
                    return result = requireOwnedAssignment
                        ? new DevicePlanSyncResult(ScheduleSyncState.OutOfSync, selected.PlanNumber,
                            AssignmentChangedError, correlationId)
                        : new DevicePlanSyncResult(ScheduleSyncState.PendingAdoption, selected.PlanNumber,
                            null, correlationId);
                if (occupied && previous is null)
                    throw new InvalidDataException("Cannot snapshot an occupied resource.");
                if (previous is not null)
                {
                    if ((previous.Kind, previous.Number) != key)
                        throw new InvalidDataException("Snapshot does not match the intended resource.");
                    if (!originals.TryAdd(key, previous) && originals[key] != previous)
                        throw new InvalidDataException("Conflicting device plan snapshots.");
                }
            }
            var snapshotResources = originals.Values
                .OrderBy(resource => resource.Kind)
                .ThenBy(resource => resource.Number)
                .ToArray();
            var snapshot = new DevicePlanSnapshot(
                Guid.NewGuid(),
                schedule.DeviceId,
                schedule.DoorNumber,
                selected.PlanNumber,
                _timeProvider.GetUtcNow(),
                snapshotResources);
            await _snapshots.SaveAsync(snapshot, cancellationToken);

            var attemptedResources = new List<DevicePlanResource>();
            var restoreFullSnapshot = false;
            try
            {
                foreach (var resource in desired)
                {
                    attemptedResources.Add(resource);
                    await _gateway.WriteAsync(
                        schedule.DeviceId,
                        resource,
                        cancellationToken);
                }
                // Restoring untouched resources is itself a write and may affect another template.
                // Only an explicitly adopted, non-temporary sync may restore the whole snapshot.
                restoreFullSnapshot = adoptionConfirmed && !requireOwnedAssignment;

                foreach (var expected in desired)
                {
                    var actual = await _gateway.ReadAsync(
                        schedule.DeviceId,
                        expected,
                        cancellationToken);
                    if (actual != expected)
                    {
                        throw new DevicePlanReadbackException();
                    }
                }

                var completedAt = _timeProvider.GetUtcNow();
                await TryResolveAlertAsync(
                    OutOfSyncAlertCode,
                    schedule.Id,
                    completedAt,
                    cancellationToken);
                await TryResolveAlertAsync(
                    RollbackFailedAlertCode,
                    schedule.Id,
                    completedAt,
                    cancellationToken);
                return result = new DevicePlanSyncResult(
                    ScheduleSyncState.Synced,
                    selected.PlanNumber,
                    null,
                    correlationId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var rollback = await RestoreSnapshotAsync(
                    schedule.DeviceId,
                    snapshotResources,
                    attemptedResources,
                    restoreFullSnapshot,
                    CancellationToken.None);
                var safeError = rollback.Failed
                    ? RollbackSafeError(SyncFailedError, rollback)
                    : SyncFailedError;
                var failedAt = _timeProvider.GetUtcNow();
                await TryActivateAlertAsync(
                    rollback.Failed ? RollbackFailedAlertCode : OutOfSyncAlertCode,
                    schedule.Id,
                    schedule.DeviceId,
                    safeError,
                    failedAt,
                    CancellationToken.None);
                result = new DevicePlanSyncResult(
                    ScheduleSyncState.OutOfSync,
                    selected.PlanNumber,
                    safeError,
                    correlationId);
                throw;
            }
            catch (Exception exception)
            {
                var safeError = exception switch
                {
                    DevicePlanReadbackException => ReadbackMismatchError,
                    DevicePlanGatewayException gatewayException =>
                        GatewaySafeError(gatewayException),
                    _ => SyncFailedError
                };
                var rollback = await RestoreSnapshotAsync(
                    schedule.DeviceId,
                    snapshotResources,
                    attemptedResources,
                    restoreFullSnapshot,
                    CancellationToken.None);
                if (rollback.Failed)
                {
                    safeError = RollbackSafeError(safeError, rollback);
                }

                var failedAt = _timeProvider.GetUtcNow();
                await TryActivateAlertAsync(
                    rollback.Failed ? RollbackFailedAlertCode : OutOfSyncAlertCode,
                    schedule.Id,
                    schedule.DeviceId,
                    safeError,
                    failedAt,
                    CancellationToken.None);
                return result = new DevicePlanSyncResult(
                    ScheduleSyncState.OutOfSync,
                    selected.PlanNumber,
                    safeError,
                    correlationId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            var failedAt = _timeProvider.GetUtcNow();
            await TryActivateAlertAsync(
                OutOfSyncAlertCode,
                schedule.Id,
                schedule.DeviceId,
                SyncFailedError,
                failedAt,
                cancellationToken);
            return result = new DevicePlanSyncResult(
                ScheduleSyncState.OutOfSync,
                null,
                SyncFailedError,
                correlationId);
        }
        finally
        {
            var audited = result ?? new DevicePlanSyncResult(
                ScheduleSyncState.OutOfSync,
                null,
                SyncFailedError,
                correlationId);
            await TryAppendAuditAsync(
                schedule.Id,
                new AuditLogEntry(
                    _timeProvider.GetUtcNow(),
                    null,
                    schedule.DeviceId,
                    schedule.DoorNumber,
                    DoorControlSources.DeviceSchedule,
                    "SyncSchedule",
                    audited.State.ToString(),
                    audited.SafeError,
                    correlationId));
        }
    }

    public async Task<bool> UnassignAsync(
        ScheduleDefinition schedule,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var correlationId = Guid.NewGuid();
        var succeeded = false;
        string? safeError = null;
        await using var lease = await _operationLock.AcquireAsync(
            schedule.DeviceId,
            cancellationToken);
        try
        {
            succeeded = await _gateway.UnassignOwnedAsync(schedule, cancellationToken);
            if (succeeded)
            {
                var completedAt = _timeProvider.GetUtcNow();
                await TryResolveAlertAsync(
                    OutOfSyncAlertCode,
                    schedule.Id,
                    completedAt,
                    cancellationToken);
                await TryResolveAlertAsync(
                    RollbackFailedAlertCode,
                    schedule.Id,
                    completedAt,
                    cancellationToken);
                return true;
            }

            safeError = UnassignFailedError;
            await TryActivateAlertAsync(
                OutOfSyncAlertCode,
                schedule.Id,
                schedule.DeviceId,
                safeError,
                _timeProvider.GetUtcNow(),
                cancellationToken);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            safeError = UnassignFailedError;
            await TryActivateAlertAsync(
                OutOfSyncAlertCode,
                schedule.Id,
                schedule.DeviceId,
                safeError,
                _timeProvider.GetUtcNow(),
                cancellationToken);
            return false;
        }
        finally
        {
            await TryAppendAuditAsync(
                schedule.Id,
                new AuditLogEntry(
                    _timeProvider.GetUtcNow(),
                    null,
                    schedule.DeviceId,
                    schedule.DoorNumber,
                    DoorControlSources.DeviceSchedule,
                    "UnassignSchedule",
                    succeeded ? "Succeeded" : "Failed",
                    safeError,
                    correlationId));
        }
    }

    private async Task TryAppendAuditAsync(Guid scheduleId, AuditLogEntry entry)
    {
        try
        {
            await _audit.AppendAsync(entry, CancellationToken.None);
        }
        catch (Exception)
        {
            await TryActivateAlertAsync(
                OutOfSyncAlertCode,
                scheduleId,
                entry.DeviceId ?? Guid.Empty,
                DoorControlSafeErrors.AuditUnavailable,
                _timeProvider.GetUtcNow(),
                CancellationToken.None);
        }
    }

    private async Task TryActivateAlertAsync(
        string code,
        Guid scheduleId,
        Guid deviceId,
        string safeError,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            await _alerts.ActivateAsync(
                code,
                scheduleId,
                deviceId,
                safeError,
                observedAt,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private async Task TryResolveAlertAsync(
        string code,
        Guid scheduleId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            await _alerts.ResolveAsync(
                code,
                scheduleId,
                observedAt,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private async Task<SnapshotRestoreResult> RestoreSnapshotAsync(
        Guid deviceId,
        IReadOnlyList<DevicePlanResource> snapshotResources,
        IReadOnlyList<DevicePlanResource> attemptedResources,
        bool restoreFullSnapshot,
        CancellationToken cancellationToken)
    {
        var failed = false;
        DevicePlanGatewayException? gatewayFailure = null;
        var targets = RollbackTargets(
            snapshotResources,
            attemptedResources,
            restoreFullSnapshot);
        foreach (var target in targets
                     .OrderByDescending(item => item.Resource.Kind)
                     .ThenByDescending(item => item.Resource.Number))
        {
            var resource = target.Resource;
            try
            {
                if (target.HasSnapshot)
                {
                    await _gateway.RestoreAsync(deviceId, resource, cancellationToken);
                }
                else
                {
                    await _gateway.ClearAsync(deviceId, resource, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DevicePlanGatewayException exception)
            {
                failed = true;
                gatewayFailure ??= exception;
            }
            catch (Exception exception)
            {
                failed = true;
                gatewayFailure ??= new DevicePlanGatewayException(
                    DevicePlanGatewayFailureReason.Unavailable,
                    resource.Kind,
                    resource.Number,
                    null,
                    null,
                    exception);
            }
        }

        return new SnapshotRestoreResult(failed, gatewayFailure);
    }

    private ScheduleDefinition CurrentDeviceSchedule(ScheduleDefinition schedule)
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), timeZone);
        var localDate = DateOnly.FromDateTime(localNow.DateTime);
        return schedule with
        {
            Holidays = schedule.Holidays
                .Where(holiday => holiday.EndDate >= localDate)
                .ToArray()
        };
    }

    private static string GatewaySafeError(DevicePlanGatewayException exception)
    {
        var code = exception.Reason switch
        {
            DevicePlanGatewayFailureReason.PermissionDenied => WriteForbiddenError,
            DevicePlanGatewayFailureReason.Rejected => WriteRejectedError,
            _ => SyncFailedError
        };
        var details = new List<string>
        {
            code,
            $"resource={exception.ResourceKind}"
        };
        if (exception.HttpStatus is not null)
        {
            details.Add($"status={exception.HttpStatus.Value}");
        }

        if (!string.IsNullOrWhiteSpace(exception.DeviceCode))
        {
            details.Add($"deviceCode={exception.DeviceCode}");
        }

        return string.Join("; ", details);
    }

    private static IReadOnlyList<SnapshotRestoreTarget> RollbackTargets(
        IReadOnlyList<DevicePlanResource> snapshotResources,
        IReadOnlyList<DevicePlanResource> attemptedResources,
        bool restoreFullSnapshot)
    {
        var candidates = restoreFullSnapshot
            ? snapshotResources.Concat(attemptedResources)
            : attemptedResources;
        return candidates
            .GroupBy(resource => (resource.Kind, resource.Number))
            .Select(group =>
            {
                var snapshot = snapshotResources.FirstOrDefault(snapshotResource =>
                    snapshotResource.Kind == group.Key.Kind
                    && snapshotResource.Number == group.Key.Number);
                return new SnapshotRestoreTarget(
                    snapshot ?? group.First(),
                    snapshot is not null);
            })
            .ToArray();
    }

    private static string RollbackSafeError(
        string primarySafeError,
        SnapshotRestoreResult rollback)
    {
        if (rollback.GatewayFailure is null)
        {
            return RollbackFailedError;
        }

        var failure = rollback.GatewayFailure;
        var details = new List<string>
        {
            RollbackFailedError,
            $"primary={primarySafeError}",
            $"rollbackResource={failure.ResourceKind}"
        };
        if (failure.HttpStatus is not null)
        {
            details.Add($"rollbackStatus={failure.HttpStatus.Value}");
        }

        if (!string.IsNullOrWhiteSpace(failure.DeviceCode))
        {
            details.Add($"rollbackDeviceCode={failure.DeviceCode}");
        }

        return string.Join("; ", details);
    }

    private static bool IsFree(DevicePlanSlot slot, DevicePlanInventory inventory) =>
        slot.PlanNumber != inventory.AssignedPlanNumber && !slot.HasConfiguredResources
        && string.IsNullOrWhiteSpace(slot.TemplateName);

    private static (int PlanNumber, DevicePlanSlot? Existing) SelectPlan(
        DevicePlanInventory inventory,
        Guid scheduleId)
    {
        var free = inventory.Slots
            .Where(slot => slot.PlanNumber >= inventory.Limits.MinimumPlanNumber
                && slot.PlanNumber <= inventory.Limits.MaximumPlanNumber
                && IsFree(slot, inventory))
            .OrderByDescending(slot => slot.PlanNumber)
            .FirstOrDefault();
        if (free is not null)
        {
            return (free.PlanNumber, free);
        }

        var occupied = inventory.Slots
            .Select(slot => slot.PlanNumber)
            .ToHashSet();
        for (var plan = inventory.Limits.MaximumPlanNumber;
             plan >= inventory.Limits.MinimumPlanNumber;
             plan--)
        {
            if (!occupied.Contains(plan))
            {
                throw new InvalidOperationException(
                    "A complete device plan snapshot is required before using a free slot.");
            }
        }

        var existing = inventory.Slots
            .Where(slot => slot.PlanNumber >= inventory.Limits.MinimumPlanNumber
                && slot.PlanNumber <= inventory.Limits.MaximumPlanNumber)
            .OrderByDescending(slot => DevicePlanOwnership.IsOwnedBy(
                scheduleId,
                slot.TemplateName))
            .ThenByDescending(slot => DevicePlanOwnership.IsOwned(slot.TemplateName))
            .ThenByDescending(slot => slot.PlanNumber)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("No usable device plan slot was found.");
        return (existing.PlanNumber, existing);
    }

    private sealed class DevicePlanReadbackException : Exception;

    private sealed record SnapshotRestoreResult(
        bool Failed,
        DevicePlanGatewayException? GatewayFailure);

    private sealed record SnapshotRestoreTarget(
        DevicePlanResource Resource,
        bool HasSnapshot);
}
