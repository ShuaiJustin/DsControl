namespace DsControl.Core.Auditing;

public sealed record AuditLogEntry(
    DateTimeOffset Timestamp,
    Guid? UserId,
    Guid? DeviceId,
    int? DoorNumber,
    string Source,
    string Action,
    string Outcome,
    string? SafeError,
    Guid CorrelationId);

public interface IAuditLog
{
    Task AppendAsync(AuditLogEntry entry, CancellationToken cancellationToken);
}
