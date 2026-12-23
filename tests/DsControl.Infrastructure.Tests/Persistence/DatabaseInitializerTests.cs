using DsControl.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task Concurrent_initialization_runs_migrations_once()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"DsControl.Initializer-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<DsControlDbContext>()
                .UseSqlite($"Data Source={databasePath}")
                .Options;
            var factory = new CountingContextFactory(options);
            var initializer = new EfDatabaseInitializer(factory);

            await Task.WhenAll(
                initializer.InitializeAsync(cancellationToken),
                initializer.InitializeAsync(cancellationToken),
                initializer.InitializeAsync(cancellationToken));

            factory.CreateCount.Should().Be(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    [Fact]
    public async Task Audit_log_rejects_updates_and_deletes_after_initialization()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"DsControl.AuditGuard-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<DsControlDbContext>()
                .UseSqlite($"Data Source={databasePath}")
                .Options;
            var factory = new CountingContextFactory(options);
            await new EfDatabaseInitializer(factory).InitializeAsync(cancellationToken);

            await using var context = await factory.CreateDbContextAsync(cancellationToken);
            context.AuditLogs.Add(new AuditLogEntity
            {
                Timestamp = DateTimeOffset.UtcNow,
                Source = "Tests",
                Action = "Seed",
                Outcome = "Succeeded",
                CorrelationId = Guid.NewGuid()
            });
            await context.SaveChangesAsync(cancellationToken);

            var update = () => context.Database.ExecuteSqlRawAsync(
                "UPDATE AuditLogs SET Outcome = 'Tampered'", cancellationToken);
            var delete = () => context.Database.ExecuteSqlRawAsync(
                "DELETE FROM AuditLogs", cancellationToken);

            await update.Should().ThrowAsync<SqliteException>();
            await delete.Should().ThrowAsync<SqliteException>();
            (await context.AuditLogs.CountAsync(cancellationToken)).Should().Be(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    private sealed class CountingContextFactory(
        DbContextOptions<DsControlDbContext> options)
        : IDbContextFactory<DsControlDbContext>
    {
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public DsControlDbContext CreateDbContext()
        {
            Interlocked.Increment(ref _createCount);
            return new DsControlDbContext(options);
        }

        public Task<DsControlDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }
    }
}
