using DsControl.TestSupport.Scheduling;
using DsControl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class SqliteTestScope : IAsyncDisposable
{
    private SqliteTestScope(
        SqliteConnection connection,
        DsControlDbContext db)
    {
        Connection = connection;
        Db = db;
    }

    public SqliteConnection Connection { get; }

    public DsControlDbContext Db { get; }

    public IDbContextFactory<DsControlDbContext> ContextFactory =>
        new TestDbContextFactory(DbContextOptions);

    private DbContextOptions<DsControlDbContext> DbContextOptions =>
        new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(Connection)
            .Options;

    public static async Task<SqliteTestScope> CreateAsync(
        CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(cancellationToken);
        var options = new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new DsControlDbContext(options);
        await db.Database.EnsureCreatedAsync(cancellationToken);
        db.Devices.Add(new DeviceEntity
        {
            Id = ScheduleFixtures.DeviceId,
            Name = "Test controller",
            Scheme = "https",
            Address = "controller.test",
            Port = 443,
            DoorNumber = 1,
            Username = "device-user",
            CredentialTarget = "DsControl.Tests/device",
            Enabled = true
        });
        await db.SaveChangesAsync(cancellationToken);
        return new SqliteTestScope(connection, db);
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        await Connection.DisposeAsync();
    }

    private sealed class TestDbContextFactory(
        DbContextOptions<DsControlDbContext> options)
        : IDbContextFactory<DsControlDbContext>
    {
        public DsControlDbContext CreateDbContext() => new(options);

        public Task<DsControlDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }
    }
}
