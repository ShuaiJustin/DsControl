using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

/// <summary>
/// Enforces the append-only guarantee of the audit trail inside SQLite itself. Application code
/// only ever inserts, but nothing stopped a process with write access to the database file (or a
/// future careless query) from updating or deleting history. Triggers keep the promise even when
/// the writer is not this application.
/// </summary>
/// <remarks>
/// Applied at startup rather than in a migration so that databases created before the guard
/// existed are covered without requiring a schema version bump.
/// </remarks>
internal static class AppendOnlyAuditGuard
{
    private const string BlockUpdate = """
        CREATE TRIGGER IF NOT EXISTS TR_AuditLogs_NoUpdate
        BEFORE UPDATE ON AuditLogs
        BEGIN
            SELECT RAISE(ABORT, 'AuditLogs are append-only');
        END;
        """;

    private const string BlockDelete = """
        CREATE TRIGGER IF NOT EXISTS TR_AuditLogs_NoDelete
        BEFORE DELETE ON AuditLogs
        BEGIN
            SELECT RAISE(ABORT, 'AuditLogs are append-only');
        END;
        """;

    public static async Task ApplyAsync(
        DsControlDbContext context,
        CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlRawAsync(BlockUpdate, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(BlockDelete, cancellationToken);
    }
}
