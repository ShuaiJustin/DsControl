using DsControl.Core.Devices;
using System.Text.Json.Serialization;

namespace DsControl.Contracts;

public sealed record BootstrapStatus(bool AdministratorExists, int ApiVersion);

public sealed record LoginResponse(
    bool Succeeded,
    string? SessionToken,
    DateTimeOffset? ExpiresAt,
    string? Error)
{
    public override string ToString() =>
        $"{nameof(LoginResponse)} {{ Succeeded = {Succeeded}, SessionToken = [REDACTED], ExpiresAt = {ExpiresAt}, Error = {Error} }}";
}

public sealed record DeviceDto(
    Guid Id,
    string Name,
    string BaseUri,
    int DoorNumber,
    string? Model,
    string? FirmwareVersion,
    string? CertificateSha256,
    bool Enabled,
    string? Username = null,
    int TimeoutSeconds = 8);

[JsonConverter(typeof(JsonStringEnumConverter<CertificateTrustDecision>))]
public enum CertificateTrustDecision
{
    Unknown = 0,
    Trusted = 1,
    RequiresTrust = 2,
    Changed = 3
}

public sealed record CertificateObservationResponse(
    Guid DeviceId,
    string ObservedCertificateSha256,
    CertificateTrustDecision TrustDecision);

public sealed record ProbeResponse(
    bool Succeeded,
    DeviceIdentity? Identity,
    DeviceCapabilities? Capabilities,
    string? ObservedCertificateSha256,
    bool CertificateTrusted,
    string? Error);

public sealed record DeviceConnectionTestResponse(
    bool Succeeded,
    string NetworkState,
    long? LatencyMilliseconds,
    string? Error);

public sealed record DeviceInformationResponse(
    bool Succeeded,
    DeviceIdentity? Identity,
    DeviceCapabilities? Capabilities,
    DoorStatus? DoorStatus,
    string? Error);

public sealed record DoorCommandResponse(
    CommandOutcome Outcome,
    DoorStatus? Status,
    Guid CorrelationId,
    string? Error);

public sealed record TodayPlanItemDto(
    Guid ScheduleId,
    string Name,
    string ExecutionMode,
    string SyncState,
    string CurrentState,
    string? NextActionAt,
    string? NextState);

public sealed record RecentEventDto(
    DateTimeOffset Timestamp,
    string Operator,
    string Device,
    string Source,
    string Action,
    string Outcome,
    string? SafeError,
    Guid CorrelationId);

[method: JsonConstructor]
public sealed record OverviewResponse(
    DeviceDto? Device,
    DoorStatus? DoorStatus,
    bool ServiceHealthy,
    string NetworkState,
    DateTimeOffset RefreshedAt,
    IReadOnlyList<TodayPlanItemDto> TodayPlan,
    IReadOnlyList<RecentEventDto> RecentEvents,
    int ActiveAlertCount,
    string? HighestAlertSeverity)
{
    public OverviewResponse(DeviceDto? device, DoorStatus? doorStatus, bool serviceHealthy)
        : this(
            device,
            doorStatus,
            serviceHealthy,
            device is null ? "Unconfigured" : doorStatus is null ? "Offline" : "Online",
            DateTimeOffset.UtcNow,
            [],
            [],
            0,
            null)
    {
    }
}

public sealed record AuditItemDto(
    long Id,
    DateTimeOffset Timestamp,
    string Operator,
    string Device,
    int? DoorNumber,
    string Source,
    string Action,
    string Outcome,
    string? SafeError,
    Guid CorrelationId);

public sealed record AuditPageDto(
    IReadOnlyList<AuditItemDto> Items,
    int PageNumber,
    int PageSize,
    int TotalCount);

public sealed record AlertDto(
    Guid Id,
    string Code,
    string Severity,
    string Message,
    Guid? DeviceId,
    Guid? ScheduleId,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? AcknowledgedAt);
