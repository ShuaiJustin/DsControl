namespace DsControl.Infrastructure.Persistence;

public sealed class ApplicationUserEntity
{
    public Guid Id { get; set; }

    public required string Username { get; set; }

    public byte[] PasswordHash { get; set; } = [];

    public byte[] Salt { get; set; } = [];

    public int FailedAttempts { get; set; }

    public DateTimeOffset? LockoutUntil { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DeviceEntity
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public required string Scheme { get; set; }

    public required string Address { get; set; }

    public int Port { get; set; }

    public int DoorNumber { get; set; }

    public required string Username { get; set; }

    public required string CredentialTarget { get; set; }

    public int TimeoutSeconds { get; set; } = 8;

    public string? Model { get; set; }

    public string? FirmwareVersion { get; set; }

    public int? IdentityDoorCount { get; set; }

    public bool? RemoteDoorControl { get; set; }

    public bool? DeviceSchedules { get; set; }

    public string? CommandsJson { get; set; }

    public string? CertificateSha256 { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset? LastConnectedAt { get; set; }
}

public sealed class AuditLogEntity
{
    public long Id { get; set; }

    public DateTimeOffset Timestamp { get; set; }

    public Guid? UserId { get; set; }

    public Guid? DeviceId { get; set; }

    public int? DoorNumber { get; set; }

    public required string Source { get; set; }

    public required string Action { get; set; }

    public required string Outcome { get; set; }

    public string? SafeError { get; set; }

    public Guid CorrelationId { get; set; }
}
