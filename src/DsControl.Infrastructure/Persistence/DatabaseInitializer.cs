using DsControl.Core.Backup;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Persistence;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken);
}

public sealed class EfDatabaseInitializer(
    IDbContextFactory<DsControlDbContext> contextFactory,
    IBackupService? backups = null) : IDatabaseInitializer
{
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private int _initialized;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _initialized) == 1)
        {
            return;
        }

        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized == 1)
            {
                return;
            }

            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            if (backups is not null
                && (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).Any()
                && (await context.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
            {
                await backups.CreateAsync(BackupReason.PreMigration, cancellationToken);
            }

            await context.Database.MigrateAsync(cancellationToken);
            await AppendOnlyAuditGuard.ApplyAsync(context, cancellationToken);
            Volatile.Write(ref _initialized, 1);
        }
        finally
        {
            _initializationLock.Release();
        }
    }
}
