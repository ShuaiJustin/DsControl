using System.Data;
using System.Text.Json;
using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed class EfUserStore(IDbContextFactory<DsControlDbContext> contextFactory)
    : IUserStore
{
    public async Task<bool> AdministratorExistsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Users.AsNoTracking().AnyAsync(cancellationToken);
    }

    public async Task<bool> TryCreateAdministratorAsync(
        AuthenticationUser user,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await BeginImmediateTransactionAsync(context, cancellationToken);
        if (await context.Users.AnyAsync(cancellationToken))
        {
            return false;
        }

        context.Users.Add(new ApplicationUserEntity
        {
            Id = user.Id,
            Username = user.NormalizedUsername,
            PasswordHash = user.PasswordHash.Hash,
            Salt = user.PasswordHash.Salt,
            FailedAttempts = user.FailedAttempts,
            LockoutUntil = user.LockoutUntil,
            Enabled = user.Enabled,
            CreatedAt = user.CreatedAt,
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<AuthenticationUser?> FindByNormalizedUsernameAsync(
        string normalizedUsername,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedUsername);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Users
            .AsNoTracking()
            .Where(user => user.Username == normalizedUsername)
            .Select(user => MapUser(user))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<AuthenticationAttemptOutcome> ApplyAuthenticationAttemptAsync(
        Guid userId,
        bool passwordVerified,
        DateTimeOffset attemptedAt,
        int maxFailedAttempts,
        TimeSpan lockoutDuration,
        CancellationToken cancellationToken = default)
    {
        if (maxFailedAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFailedAttempts));
        }

        if (lockoutDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lockoutDuration));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await BeginImmediateTransactionAsync(context, cancellationToken);
        var user = await context.Users.SingleOrDefaultAsync(
            candidate => candidate.Id == userId,
            cancellationToken);
        if (user is null || !user.Enabled || user.LockoutUntil > attemptedAt)
        {
            return AuthenticationAttemptOutcome.Rejected;
        }

        AuthenticationAttemptOutcome outcome;
        if (passwordVerified)
        {
            user.FailedAttempts = 0;
            user.LockoutUntil = null;
            outcome = AuthenticationAttemptOutcome.Succeeded;
        }
        else
        {
            var currentFailures = user.LockoutUntil is null
                ? Math.Clamp(user.FailedAttempts, 0, maxFailedAttempts - 1)
                : 0;
            user.FailedAttempts = currentFailures + 1;
            user.LockoutUntil = user.FailedAttempts == maxFailedAttempts
                ? attemptedAt.Add(lockoutDuration)
                : null;
            outcome = AuthenticationAttemptOutcome.Rejected;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    private static AuthenticationUser MapUser(ApplicationUserEntity user) =>
        new(
            user.Id,
            user.Username,
            new PasswordHash(user.Salt, user.PasswordHash),
            user.FailedAttempts,
            user.LockoutUntil,
            user.Enabled,
            user.CreatedAt);

    private static async Task<SqliteTransaction> BeginImmediateTransactionAsync(
        DsControlDbContext context,
        CancellationToken cancellationToken)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        var transaction = connection.BeginTransaction(
            IsolationLevel.Serializable,
            deferred: false);
        await context.Database.UseTransactionAsync(transaction, cancellationToken);
        return transaction;
    }
}

public sealed class EfDeviceStore(IDbContextFactory<DsControlDbContext> contextFactory)
    : IDeviceStore
{
    private const int MaximumCommandsJsonLength = 4096;
    private const int MaximumCommandCount = 64;
    private const int MaximumCommandLength = 128;

    public async Task<DeviceConfiguration?> FindVisibleAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Devices
            .AsNoTracking()
            .Where(device => device.Enabled)
            .SingleOrDefaultAsync(cancellationToken);
        return entity is null ? null : MapDevice(entity);
    }

    public async Task<DeviceConfiguration?> FindByIdAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Devices
            .AsNoTracking()
            .SingleOrDefaultAsync(device => device.Id == id, cancellationToken);
        return entity is null ? null : MapDevice(entity);
    }

    public async Task UpsertAsync(
        DeviceConfiguration device,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Devices.SingleOrDefaultAsync(
            candidate => candidate.Id == device.Id,
            cancellationToken);
        if (entity is null)
        {
            entity = new DeviceEntity
            {
                Id = device.Id,
                Name = device.Name,
                Scheme = device.Scheme,
                Address = device.Address,
                Username = device.Username,
                CredentialTarget = device.CredentialTarget,
            };
            context.Devices.Add(entity);
        }

        entity.Name = device.Name;
        entity.Scheme = device.Scheme;
        entity.Address = device.Address;
        entity.Port = device.Port;
        entity.Username = device.Username;
        entity.CredentialTarget = device.CredentialTarget;
        entity.DoorNumber = device.DoorNumber;
        entity.TimeoutSeconds = checked((int)device.Timeout.TotalSeconds);
        entity.CertificateSha256 = device.TrustedCertificateSha256;
        entity.Model = device.Identity?.Model;
        entity.FirmwareVersion = device.Identity?.FirmwareVersion;
        entity.IdentityDoorCount = device.Identity?.DoorCount;
        entity.RemoteDoorControl = device.Capabilities?.RemoteDoorControl;
        entity.DeviceSchedules = device.Capabilities?.DeviceSchedules;
        entity.CommandsJson = SerializeCommands(device.Capabilities?.Commands);
        entity.Enabled = device.Enabled;
        entity.LastConnectedAt = device.LastConnectedAt;
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsEnabledDeviceConflict(exception))
        {
            throw new DeviceStoreConflictException(exception);
        }
    }

    private static DeviceConfiguration MapDevice(DeviceEntity entity) =>
        new(
            entity.Id,
            entity.Name,
            entity.Scheme,
            entity.Address,
            entity.Port,
            entity.Username,
            entity.CredentialTarget,
            entity.DoorNumber,
            TimeSpan.FromSeconds(entity.TimeoutSeconds),
            entity.CertificateSha256,
            MapIdentity(entity),
            MapCapabilities(entity),
            entity.Enabled,
            entity.LastConnectedAt);

    private static DeviceIdentity? MapIdentity(DeviceEntity entity) =>
        entity.Model is not null
        && entity.FirmwareVersion is not null
        && entity.IdentityDoorCount is >= 1
            ? new DeviceIdentity(
                entity.Model,
                entity.FirmwareVersion,
                entity.IdentityDoorCount.Value)
            : null;

    private static DeviceCapabilities? MapCapabilities(DeviceEntity entity)
    {
        if (entity.RemoteDoorControl is null || entity.DeviceSchedules is null)
        {
            return null;
        }

        var commands = DeserializeCommands(entity.CommandsJson);
        return commands is null
            ? null
            : new DeviceCapabilities(
                entity.RemoteDoorControl.Value,
                entity.DeviceSchedules.Value,
                commands);
    }

    private static string? SerializeCommands(IReadOnlySet<string>? commands)
    {
        if (commands is null)
        {
            return null;
        }

        if (commands.Count > MaximumCommandCount
            || commands.Any(command => !IsSafeCommand(command)))
        {
            throw new InvalidDataException("Device command snapshot is invalid.");
        }

        var normalized = commands
            .Order(StringComparer.Ordinal)
            .ToArray();
        var json = JsonSerializer.Serialize(normalized);
        if (json.Length > MaximumCommandsJsonLength)
        {
            throw new InvalidDataException("Device command snapshot exceeds the allowed size.");
        }

        return json;
    }

    private static IReadOnlySet<string>? DeserializeCommands(string? json)
    {
        if (json is null || json.Length > MaximumCommandsJsonLength)
        {
            return null;
        }

        try
        {
            var values = JsonSerializer.Deserialize<string[]>(json);
            if (values is null
                || values.Length > MaximumCommandCount
                || values.Any(value => !IsSafeCommand(value)))
            {
                return null;
            }

            return values.ToHashSet(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSafeCommand(string? command) =>
        !string.IsNullOrWhiteSpace(command)
        && command.Length <= MaximumCommandLength
        && !command.Any(char.IsControl);

    private static bool IsEnabledDeviceConflict(DbUpdateException exception) =>
        exception.InnerException is SqliteException
        {
            SqliteErrorCode: 19,
            SqliteExtendedErrorCode: 2067,
        } sqliteException
        && sqliteException.Message.Contains(
            "UNIQUE constraint failed: Devices.Enabled",
            StringComparison.Ordinal);
}

public sealed class EfAuditLog(IDbContextFactory<DsControlDbContext> contextFactory) : IAuditLog
{
    public async Task AppendAsync(
        AuditLogEntry entry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.AuditLogs.Add(new AuditLogEntity
        {
            Timestamp = entry.Timestamp,
            UserId = entry.UserId,
            DeviceId = entry.DeviceId,
            DoorNumber = entry.DoorNumber,
            Source = entry.Source,
            Action = entry.Action,
            Outcome = entry.Outcome,
            SafeError = entry.SafeError,
            CorrelationId = entry.CorrelationId,
        });
        await context.SaveChangesAsync(cancellationToken);
    }
}
