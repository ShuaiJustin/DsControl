namespace DsControl.Core.Scheduling;

public enum DevicePlanResourceKind
{
    WeekPlan = 1,
    HolidayPlan = 2,
    HolidayGroup = 3,
    Template = 4,
    DoorAssignment = 5
}

public sealed record DevicePlanResource(
    DevicePlanResourceKind Kind,
    int Number,
    string CanonicalPayload);

public sealed record DevicePlanSlot(
    int PlanNumber,
    string TemplateName,
    IReadOnlyList<DevicePlanResource> SnapshotResources,
    bool HasConfiguredResources = false,
    int WeekPlanNo = 0);

public sealed record DevicePlanInventory(
    DeviceScheduleLimits Limits,
    IReadOnlyList<DevicePlanSlot> Slots,
    int? AssignedPlanNumber = null);

public enum DevicePlanGatewayFailureReason
{
    PermissionDenied,
    Rejected,
    Unavailable
}

public sealed class DevicePlanGatewayException : Exception
{
    public DevicePlanGatewayException(
        DevicePlanGatewayFailureReason reason,
        DevicePlanResourceKind resourceKind,
        int resourceNumber,
        int? httpStatus,
        string? deviceCode,
        Exception? innerException = null)
        : base("Device plan gateway operation failed.", innerException)
    {
        Reason = reason;
        ResourceKind = resourceKind;
        ResourceNumber = resourceNumber;
        HttpStatus = httpStatus;
        DeviceCode = deviceCode;
    }

    public DevicePlanGatewayFailureReason Reason { get; }

    public DevicePlanResourceKind ResourceKind { get; }

    public int ResourceNumber { get; }

    public int? HttpStatus { get; }

    public string? DeviceCode { get; }
}

public interface IDevicePlanGateway
{
    Task<DevicePlanInventory> InspectAsync(
        Guid deviceId,
        int doorNumber,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DevicePlanResource>> CreateDesiredResourcesAsync(
        ScheduleDefinition schedule,
        int planNumber,
        CancellationToken cancellationToken);

    // A null snapshot means confirmed absent. Unknown occupancy must fail before the first write.
    Task<(DevicePlanResource? Snapshot, bool RequiresAdoption)> InspectUnreferencedAsync(
        Guid deviceId,
        DevicePlanResource target,
        CancellationToken cancellationToken);

    Task WriteAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken);

    Task<DevicePlanResource> ReadAsync(
        Guid deviceId,
        DevicePlanResource expected,
        CancellationToken cancellationToken);

    Task RestoreAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken);

    Task ClearAsync(
        Guid deviceId,
        DevicePlanResource resource,
        CancellationToken cancellationToken);

    Task<bool> UnassignOwnedAsync(
        ScheduleDefinition schedule,
        CancellationToken cancellationToken);
}

public static class DevicePlanOwnership
{
    private const string LegacyPrefix = "DsControl:";
    private const string CompactPrefix = "DsC:";

    public static string CreateName(Guid scheduleId, string scheduleName, int maximumLength)
    {
        if (scheduleId == Guid.Empty)
        {
            throw new ArgumentException("Schedule id is required.", nameof(scheduleId));
        }

        ArgumentNullException.ThrowIfNull(scheduleName);
        var legacyOwnerPrefix = LegacyOwnerPrefix(scheduleId);
        var usesCompactName = legacyOwnerPrefix.Length > maximumLength;
        var ownerPrefix = usesCompactName
            ? CompactOwnerPrefix(scheduleId)
            : legacyOwnerPrefix;
        if (maximumLength < ownerPrefix.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumLength));
        }

        if (usesCompactName)
        {
            return ownerPrefix;
        }

        var available = maximumLength - ownerPrefix.Length;
        return ownerPrefix + (scheduleName.Length <= available
            ? scheduleName
            : scheduleName[..available]);
    }

    public static bool IsOwned(string? templateName) =>
        templateName?.StartsWith(LegacyPrefix, StringComparison.Ordinal) == true
        || templateName?.StartsWith(CompactPrefix, StringComparison.Ordinal) == true;

    public static bool IsOwnedBy(Guid scheduleId, string? templateName) =>
        templateName?.StartsWith(LegacyOwnerPrefix(scheduleId), StringComparison.Ordinal) == true
        || templateName?.StartsWith(CompactOwnerPrefix(scheduleId), StringComparison.Ordinal) == true;

    private static string LegacyOwnerPrefix(Guid scheduleId) =>
        $"{LegacyPrefix}{scheduleId:N}:";

    private static string CompactOwnerPrefix(Guid scheduleId)
    {
        var token = Convert.ToBase64String(scheduleId.ToByteArray())
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"{CompactPrefix}{token}:";
    }
}
