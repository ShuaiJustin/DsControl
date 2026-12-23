using DsControl.Core.Devices;

namespace DsControl.Contracts;

public sealed record CreateAdministratorRequest(string Username, string Password, string? BootstrapToken = null)
{
    public override string ToString() =>
        $"{nameof(CreateAdministratorRequest)} {{ Username = {Username}, Password = [REDACTED], BootstrapToken = [REDACTED] }}";
}

public sealed record LoginRequest(string Username, string Password)
{
    public override string ToString() =>
        $"{nameof(LoginRequest)} {{ Username = {Username}, Password = [REDACTED] }}";
}

public sealed record SaveDeviceRequest(
    string SessionToken,
    Guid? Id,
    string Name,
    string Scheme,
    string Address,
    int Port,
    string Username,
    string Password,
    int DoorNumber,
    int TimeoutSeconds)
{
    public override string ToString() =>
        $"{nameof(SaveDeviceRequest)} {{ SessionToken = [REDACTED], Id = {Id}, Name = {Name}, Scheme = {Scheme}, Address = {Address}, Port = {Port}, Username = {Username}, Password = [REDACTED], DoorNumber = {DoorNumber}, TimeoutSeconds = {TimeoutSeconds} }}";
}

public sealed record TrustCertificateRequest(
    string SessionToken,
    Guid DeviceId,
    string CertificateSha256)
{
    public override string ToString() =>
        $"{nameof(TrustCertificateRequest)} {{ SessionToken = [REDACTED], DeviceId = {DeviceId}, CertificateSha256 = {CertificateSha256} }}";
}

public sealed record DoorCommandRequest(
    string SessionToken,
    Guid DeviceId,
    int DoorNumber,
    DoorCommand Command,
    bool ConfirmationGranted)
{
    public override string ToString() =>
        $"{nameof(DoorCommandRequest)} {{ SessionToken = [REDACTED], DeviceId = {DeviceId}, DoorNumber = {DoorNumber}, Command = {Command}, ConfirmationGranted = {ConfirmationGranted} }}";
}

public sealed record ScheduleSegmentDto(string BeginTime, string EndTime, string State);

public sealed record WeeklyRuleDto(
    string Day,
    IReadOnlyList<ScheduleSegmentDto> Segments);

public sealed record HolidayExceptionDto(
    string BeginDate,
    string EndDate,
    IReadOnlyList<ScheduleSegmentDto> Segments,
    string Name = "");

public sealed record ScheduleDto(
    Guid Id,
    Guid DeviceId,
    int DoorNumber,
    string Name,
    string ExecutionMode,
    string TimeZoneId,
    bool Enabled,
    IReadOnlyList<WeeklyRuleDto> WeeklyRules,
    IReadOnlyList<HolidayExceptionDto> Holidays,
    string SyncState,
    string? LastError,
    long Revision);

public sealed record SaveScheduleRequest(string SessionToken, ScheduleDto Schedule)
{
    public override string ToString() =>
        $"{nameof(SaveScheduleRequest)} {{ SessionToken = [REDACTED], Schedule = {Schedule} }}";
}

public sealed record SyncScheduleRequest(
    string SessionToken,
    Guid ScheduleId,
    bool AdoptionConfirmed,
    long? ExpectedRevision = null)
{
    public override string ToString() =>
        $"{nameof(SyncScheduleRequest)} {{ SessionToken = [REDACTED], ScheduleId = {ScheduleId}, AdoptionConfirmed = {AdoptionConfirmed} }}";
}

public sealed record RetryOccurrenceRequest(string SessionToken, string OccurrenceKey)
{
    public override string ToString() =>
        $"{nameof(RetryOccurrenceRequest)} {{ SessionToken = [REDACTED], OccurrenceKey = {OccurrenceKey} }}";
}

public sealed record AuditQueryRequest(
    string SessionToken,
    DateTimeOffset? From,
    DateTimeOffset? To,
    Guid? UserId,
    Guid? DeviceId,
    string? Source,
    string? Action,
    string? Outcome,
    int PageNumber = 1,
    int PageSize = 100)
{
    public override string ToString() =>
        $"{nameof(AuditQueryRequest)} {{ SessionToken = [REDACTED], From = {From}, To = {To}, UserId = {UserId}, DeviceId = {DeviceId}, Source = {Source}, Action = {Action}, Outcome = {Outcome}, PageNumber = {PageNumber}, PageSize = {PageSize} }}";
}

public sealed record AcknowledgeAlertRequest(string SessionToken, Guid AlertId)
{
    public override string ToString() =>
        $"{nameof(AcknowledgeAlertRequest)} {{ SessionToken = [REDACTED], AlertId = {AlertId} }}";
}
