using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed record UserRecord
{
    private readonly byte[] _passwordHash;
    private readonly byte[] _salt;

    public UserRecord(
        Guid id,
        string username,
        byte[] passwordHash,
        byte[] salt,
        int failedAttempts,
        DateTimeOffset? lockoutUntil,
        bool enabled,
        DateTimeOffset createdAt)
    {
        Id = id;
        Username = username;
        _passwordHash = (byte[])passwordHash.Clone();
        _salt = (byte[])salt.Clone();
        FailedAttempts = failedAttempts;
        LockoutUntil = lockoutUntil;
        Enabled = enabled;
        CreatedAt = createdAt;
    }

    public Guid Id { get; }

    public string Username { get; }

    public byte[] PasswordHash => (byte[])_passwordHash.Clone();

    public byte[] Salt => (byte[])_salt.Clone();

    public int FailedAttempts { get; }

    public DateTimeOffset? LockoutUntil { get; }

    public bool Enabled { get; }

    public DateTimeOffset CreatedAt { get; }
}

public sealed record DeviceRecord(
    Guid Id,
    string Name,
    string Scheme,
    string Address,
    int Port,
    int DoorNumber,
    string Username,
    string CredentialTarget,
    int TimeoutSeconds,
    string? Model,
    string? FirmwareVersion,
    string? CertificateSha256,
    bool Enabled,
    DateTimeOffset? LastConnectedAt);

public sealed record DeviceWriteModel(
    Guid Id,
    string Name,
    string Scheme,
    string Address,
    int Port,
    int DoorNumber,
    string Username,
    string CredentialTarget,
    int TimeoutSeconds,
    string? Model,
    string? FirmwareVersion,
    string? CertificateSha256,
    bool Enabled,
    DateTimeOffset? LastConnectedAt);

public sealed record AuditLogWriteModel(
    DateTimeOffset Timestamp,
    Guid? UserId,
    Guid? DeviceId,
    int? DoorNumber,
    string Source,
    string Action,
    string Outcome,
    string? SafeError,
    Guid CorrelationId);

public sealed class UserRepository(DsControlDbContext dbContext)
{
    public Task<UserRecord?> FindByUsernameAsync(
        string username,
        CancellationToken cancellationToken = default) =>
        dbContext.Users
            .AsNoTracking()
            .Where(user => user.Username == username)
            .Select(user => new UserRecord(
                user.Id,
                user.Username,
                user.PasswordHash,
                user.Salt,
                user.FailedAttempts,
                user.LockoutUntil,
                user.Enabled,
                user.CreatedAt))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        dbContext.SaveChangesAsync(cancellationToken);
}

public sealed class DeviceRepository(DsControlDbContext dbContext)
{
    public Task<DeviceRecord?> FindVisibleAsync(
        CancellationToken cancellationToken = default) =>
        dbContext.Devices
            .AsNoTracking()
            .Where(device => device.Enabled)
            .Select(device => Map(device))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<DeviceRecord?> FindByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        dbContext.Devices
            .AsNoTracking()
            .Where(device => device.Id == id)
            .Select(device => Map(device))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task UpsertAsync(
        DeviceWriteModel model,
        CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.Devices
            .SingleOrDefaultAsync(device => device.Id == model.Id, cancellationToken);
        if (entity is null)
        {
            entity = new DeviceEntity
            {
                Id = model.Id,
                Name = model.Name,
                Scheme = model.Scheme,
                Address = model.Address,
                Username = model.Username,
                CredentialTarget = model.CredentialTarget,
            };
            await dbContext.Devices.AddAsync(entity, cancellationToken);
        }

        entity.Name = model.Name;
        entity.Scheme = model.Scheme;
        entity.Address = model.Address;
        entity.Port = model.Port;
        entity.DoorNumber = model.DoorNumber;
        entity.Username = model.Username;
        entity.CredentialTarget = model.CredentialTarget;
        entity.TimeoutSeconds = model.TimeoutSeconds;
        entity.Model = model.Model;
        entity.FirmwareVersion = model.FirmwareVersion;
        entity.CertificateSha256 = model.CertificateSha256;
        entity.Enabled = model.Enabled;
        entity.LastConnectedAt = model.LastConnectedAt;
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        dbContext.SaveChangesAsync(cancellationToken);

    private static DeviceRecord Map(DeviceEntity device) =>
        new(
            device.Id,
            device.Name,
            device.Scheme,
            device.Address,
            device.Port,
            device.DoorNumber,
            device.Username,
            device.CredentialTarget,
            device.TimeoutSeconds,
            device.Model,
            device.FirmwareVersion,
            device.CertificateSha256,
            device.Enabled,
            device.LastConnectedAt);
}

public sealed class AuditLogRepository(DsControlDbContext dbContext)
{
    public async Task AppendAsync(
        AuditLogWriteModel model,
        CancellationToken cancellationToken = default)
    {
        var entity = new AuditLogEntity
        {
            Timestamp = model.Timestamp,
            UserId = model.UserId,
            DeviceId = model.DeviceId,
            DoorNumber = model.DoorNumber,
            Source = model.Source,
            Action = model.Action,
            Outcome = model.Outcome,
            SafeError = model.SafeError,
            CorrelationId = model.CorrelationId,
        };
        await dbContext.AuditLogs.AddAsync(entity, cancellationToken);
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        dbContext.SaveChangesAsync(cancellationToken);
}
