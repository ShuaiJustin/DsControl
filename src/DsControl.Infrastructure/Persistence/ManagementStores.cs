using System.Text;
using DsControl.Core.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public sealed class EfScheduleStore(
    IDbContextFactory<DsControlDbContext> contextFactory)
{
    public async Task<IReadOnlyList<ScheduleRecord>> ListAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await new ScheduleRepository(context).ListAsync(cancellationToken);
    }

    public async Task<ScheduleRecord?> GetAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await new ScheduleRepository(context).GetAsync(id, cancellationToken);
    }

    public async Task<ScheduleRecord> SaveAsync(
        ScheduleDefinition definition,
        ScheduleSyncState syncState,
        CancellationToken cancellationToken,
        string? lastError = null)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await new ScheduleRepository(context).SaveAsync(
            definition,
            syncState,
            cancellationToken,
            lastError);
    }

    public async Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await new ScheduleRepository(context).DeleteAsync(id, cancellationToken);
    }

    public async Task<bool> UpdateStateAsync(
        Guid id,
        ScheduleSyncState syncState,
        string? lastError,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await new ScheduleRepository(context).UpdateStateAsync(
            id,
            syncState,
            lastError,
            cancellationToken);
    }
}

public sealed record AuditQueryOptions(
    DateTimeOffset? From,
    DateTimeOffset? To,
    Guid? UserId,
    Guid? DeviceId,
    string? Source,
    string? Action,
    string? Outcome,
    int PageNumber,
    int PageSize);

public sealed record AuditQueryItem(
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

public sealed record AuditQueryPage(
    IReadOnlyList<AuditQueryItem> Items,
    int PageNumber,
    int PageSize,
    int TotalCount);

public sealed class EfAuditQueryStore(
    IDbContextFactory<DsControlDbContext> contextFactory)
{
    public async Task<AuditQueryPage> QueryAsync(
        AuditQueryOptions options,
        CancellationToken cancellationToken)
    {
        Validate(options);
        var all = await ListFilteredAsync(options, cancellationToken);
        return new AuditQueryPage(
            all.Skip((options.PageNumber - 1) * options.PageSize)
                .Take(options.PageSize)
                .ToArray(),
            options.PageNumber,
            options.PageSize,
            all.Count);
    }

    public async Task<IReadOnlyList<AuditQueryItem>> ListFilteredAsync(
        AuditQueryOptions options,
        CancellationToken cancellationToken)
    {
        Validate(options);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        IQueryable<AuditLogEntity> query = context.AuditLogs.AsNoTracking();
        if (options.UserId is { } filterUserId)
        {
            query = query.Where(audit => audit.UserId == filterUserId);
        }

        if (options.DeviceId is { } filterDeviceId)
        {
            query = query.Where(audit => audit.DeviceId == filterDeviceId);
        }

        if (options.Source is not null)
        {
            query = query.Where(audit => audit.Source == options.Source);
        }

        if (options.Action is not null)
        {
            query = query.Where(audit => audit.Action == options.Action);
        }

        if (options.Outcome is not null)
        {
            query = query.Where(audit => audit.Outcome == options.Outcome);
        }

        var audits = await query.ToArrayAsync(cancellationToken);
        var users = await context.Users.AsNoTracking()
            .ToDictionaryAsync(user => user.Id, user => user.Username, cancellationToken);
        var devices = await context.Devices.AsNoTracking()
            .ToDictionaryAsync(device => device.Id, device => device.Name, cancellationToken);
        return audits
            .Where(audit => options.From is null || audit.Timestamp >= options.From)
            .Where(audit => options.To is null || audit.Timestamp <= options.To)
            .OrderByDescending(audit => audit.Timestamp)
            .ThenByDescending(audit => audit.Id)
            .Select(audit => new AuditQueryItem(
                audit.Id,
                audit.Timestamp,
                audit.UserId is { } userId && users.TryGetValue(userId, out var username)
                    ? username
                    : "系统",
                audit.DeviceId is { } deviceId && devices.TryGetValue(deviceId, out var deviceName)
                    ? deviceName
                    : "-",
                audit.DoorNumber,
                audit.Source,
                audit.Action,
                audit.Outcome,
                audit.SafeError,
                audit.CorrelationId))
            .ToArray();
    }

    private static void Validate(AuditQueryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PageNumber < 1 || options.PageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        if (options.From > options.To)
        {
            throw new ArgumentException("Audit date range is invalid.", nameof(options));
        }
    }
}

public sealed class AuditCsvExporter(EfAuditQueryStore store)
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    public async Task<byte[]> ExportAsync(
        AuditQueryOptions options,
        CancellationToken cancellationToken)
    {
        var items = await store.ListFilteredAsync(options, cancellationToken);
        var builder = new StringBuilder(
            "时间,操作者,设备,门,来源,动作,结果,失败原因,关联标识\r\n");
        foreach (var item in items)
        {
            AppendRow(
                builder,
                item.Timestamp.ToString("O"),
                item.Operator,
                item.Device,
                item.DoorNumber?.ToString() ?? string.Empty,
                item.Source,
                item.Action,
                item.Outcome,
                item.SafeError ?? string.Empty,
                item.CorrelationId.ToString("D"));
        }

        var body = Encoding.UTF8.GetBytes(builder.ToString());
        var result = new byte[Bom.Length + body.Length];
        Bom.CopyTo(result, 0);
        body.CopyTo(result, Bom.Length);
        return result;
    }

    private static void AppendRow(StringBuilder builder, params string[] values)
    {
        for (var index = 0; index < values.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            AppendField(builder, values[index]);
        }

        builder.Append("\r\n");
    }

    private static void AppendField(StringBuilder builder, string value)
    {
        // ponytail: neutralize spreadsheet formulas. Audit fields can carry
        // device-supplied text (deviceCode, status); exported CSV opened in Excel
        // would otherwise evaluate "=...", "+...", "-..." or "@..." as a formula.
        var field = value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;
        if (field.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            builder.Append(field);
            return;
        }

        builder.Append('"').Append(field.Replace("\"", "\"\"")).Append('"');
    }
}

public sealed record AlertQueryItem(
    Guid Id,
    string Code,
    string Severity,
    string Message,
    Guid? DeviceId,
    Guid? ScheduleId,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? AcknowledgedAt);

public sealed class EfAlertQueryStore(
    IDbContextFactory<DsControlDbContext> contextFactory)
{
    public async Task<IReadOnlyList<AlertQueryItem>> ListActiveAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var alerts = await context.Alerts.AsNoTracking()
            .Where(alert => alert.Active)
            .ToArrayAsync(cancellationToken);
        return alerts
            .OrderByDescending(alert => SeverityRank(alert.Severity))
            .ThenByDescending(alert => alert.LastSeenAt)
            .Select(alert => new AlertQueryItem(
                alert.Id,
                alert.Code,
                alert.Severity,
                alert.Message,
                alert.DeviceId,
                alert.ScheduleId,
                alert.FirstSeenAt,
                alert.LastSeenAt,
                alert.AcknowledgedAt))
            .ToArray();
    }

    public async Task<bool> AcknowledgeAsync(
        Guid id,
        DateTimeOffset acknowledgedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var alert = await context.Alerts.SingleOrDefaultAsync(
            item => item.Id == id && item.Active,
            cancellationToken);
        if (alert is null)
        {
            return false;
        }

        alert.AcknowledgedAt = acknowledgedAt;
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "Critical" => 3,
        "Warning" => 2,
        _ => 1
    };
}
