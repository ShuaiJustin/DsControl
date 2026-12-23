using DsControl.Core.Backup;
using DsControl.Core.Authentication;
using DsControl.Infrastructure.Backup;
using DsControl.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DsControl.Infrastructure.Tests.Backup;

public sealed class SqliteBackupServiceTests
{
    [Fact]
    public async Task Online_backup_includes_committed_WAL_rows_and_restore_retains_a_recovery_point()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        BackupInfo backup;
        await using (var writer = fixture.CreateDbContext())
        {
            await writer.Database.OpenConnectionAsync(ct);
            await writer.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL", ct);
            await writer.Database.ExecuteSqlRawAsync("PRAGMA wal_autocheckpoint=0", ct);
            await fixture.InsertAuditAsync(writer, "Open", ct);
            backup = await fixture.Service.CreateAsync(BackupReason.Manual, ct);
            backup.SizeBytes.Should().BePositive();
            (await fixture.CountAuditAsync(backup, ct)).Should().Be(1);
            await fixture.InsertAuditAsync(writer, "Close", ct);
        }

        await fixture.Service.RestoreAsync(backup.FileName, ct);
        await using var restored = fixture.CreateDbContext();
        (await restored.AuditLogs.SingleAsync(ct)).Action.Should().Be("Open");
        await restored.Database.OpenConnectionAsync(ct);
        await using var mode = restored.Database.GetDbConnection().CreateCommand();
        mode.CommandText = "PRAGMA journal_mode";
        (await mode.ExecuteScalarAsync(ct)).Should().Be("wal");
        var before = (await fixture.Service.ListAsync(ct)).Single(item => item.Reason == BackupReason.PreRestore);
        (await fixture.CountAuditAsync(before, ct)).Should().Be(2);
        var erase = () => restored.Database.ExecuteSqlRawAsync("DELETE FROM AuditLogs", ct);
        await erase.Should().ThrowAsync<SqliteException>();
        fixture.AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_post_swap_verification_rolls_back_or_leaves_a_recovery_marker(bool blockRollback)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        var backup = await fixture.Service.CreateAsync(BackupReason.Manual, ct);
        var candidate = Path.Combine(fixture.Paths.DatabaseDirectory, "candidate.tmp");
        File.Copy(Path.Combine(fixture.DirectoryPath, backup.FileName), candidate);
        await using (var live = fixture.CreateDbContext())
        {
            await fixture.InsertAuditAsync(live, "Committed", ct);
            SqliteConnection.ClearPool((SqliteConnection)live.Database.GetDbConnection());
        }

        FileStream? locked = null;
        try
        {
            var swap = () => SqliteBackupService.ReplaceVerifiedAsync(fixture.Paths, candidate, (_, _) =>
            {
                if (blockRollback) locked = File.Open(candidate + ".previous", FileMode.Open, FileAccess.Read, FileShare.None);
                throw new InvalidDataException("Injected verification failure.");
            });
            if (blockRollback)
            {
                await swap.Should().ThrowAsync<BackupRecoveryRequiredException>();
                File.Exists(candidate + ".previous").Should().BeTrue();
            }
            else
            {
                await swap.Should().ThrowAsync<InvalidDataException>();
                await using var check = fixture.CreateDbContext();
                (await check.AuditLogs.SingleAsync(ct)).Action.Should().Be("Committed");
            }
            File.Exists(fixture.Paths.RestoreMarkerPath).Should().Be(blockRollback);
        }
        finally { locked?.Dispose(); }
    }

    [Fact]
    public async Task Open_WAL_connection_blocks_restore_without_losing_writes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        var backup = await fixture.Service.CreateAsync(BackupReason.Manual, ct);
        await using (var writer = fixture.CreateDbContext())
        {
            await writer.Database.OpenConnectionAsync(ct);
            await writer.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL", ct);
            await fixture.InsertAuditAsync(writer, "Committed", ct);
            var restore = () => fixture.Service.RestoreAsync(backup.FileName, ct);
            await restore.Should().ThrowAsync<InvalidDataException>();
        }

        await using var unchanged = fixture.CreateDbContext();
        (await unchanged.AuditLogs.SingleAsync(ct)).Action.Should().Be("Committed");
        fixture.AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Daily_and_migration_rotation_keep_manual_and_unrelated_files()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        var manual = await fixture.Service.CreateAsync(BackupReason.Manual, ct);
        var unrelated = Path.Combine(fixture.DirectoryPath, "daily-other.db");
        await File.WriteAllTextAsync(unrelated, "unrelated", ct);
        for (var index = 0; index < 9; index++)
        {
            await fixture.Service.CreateAsync(BackupReason.Daily, ct);
            await fixture.Service.CreateAsync(BackupReason.PreMigration, ct);
        }

        var files = await fixture.Service.ListAsync(ct);
        files.Count(file => file.Reason == BackupReason.Daily).Should().Be(7);
        files.Count(file => file.Reason == BackupReason.PreMigration).Should().Be(5);
        files.Should().ContainSingle(file => file == manual);
        files.Should().HaveCount(13);
        File.Exists(unrelated).Should().BeTrue();
        fixture.AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Backup_failure_aborts_migration_and_can_be_retried()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct, oldSchema: true);
        await File.WriteAllTextAsync(fixture.DirectoryPath, "occupied", ct);
        var initializer = new EfDatabaseInitializer(fixture, fixture.Service);
        var migrate = () => initializer.InitializeAsync(ct);
        await migrate.Should().ThrowAsync<IOException>();
        await using (var unchanged = fixture.CreateDbContext())
            (await unchanged.Database.GetPendingMigrationsAsync(ct)).Should().ContainSingle();

        File.Delete(fixture.DirectoryPath);
        await initializer.InitializeAsync(ct);
        (await fixture.Service.ListAsync(ct)).Should().ContainSingle(item => item.Reason == BackupReason.PreMigration);
        await using var migrated = fixture.CreateDbContext();
        (await migrated.Database.GetPendingMigrationsAsync(ct)).Should().BeEmpty();
        fixture.AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Migration_protects_the_previous_schema_and_old_backup_can_be_restored()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct, oldSchema: true);
        await new EfDatabaseInitializer(fixture, fixture.Service).InitializeAsync(ct);
        var backup = (await fixture.Service.ListAsync(ct)).Single();
        backup.Reason.Should().Be(BackupReason.PreMigration);
        await using (var copy = fixture.OpenBackup(backup))
            (await copy.Database.GetPendingMigrationsAsync(ct)).Should().ContainSingle();

        await fixture.Service.RestoreAsync(backup.FileName, ct);
        await using var restored = fixture.CreateDbContext();
        (await restored.Database.GetPendingMigrationsAsync(ct)).Should().BeEmpty();
        (await restored.Users.CountAsync(ct)).Should().Be(1);
        fixture.AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData("../manual-20261219-100000.db")]
    [InlineData(@"..\manual-20261219-100000.db")]
    [InlineData(@"C:\manual-20261219-100000.db")]
    [InlineData("manual-20261219-100000.db:stream")]
    [InlineData("daily-other.db")]
    [InlineData("manual-20261219-100000.db ")]
    public async Task Only_exact_managed_backup_names_are_accepted(string fileName)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        var restore = () => fixture.Service.RestoreAsync(fileName, ct);
        await restore.Should().ThrowAsync<ArgumentException>();
        (await fixture.Service.ListAsync(ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("schema")]
    [InlineData("empty")]
    [InlineData("invalid-identity")]
    [InlineData("unreachable-user")]
    [InlineData("blank-user")]
    [InlineData("empty-id")]
    [InlineData("newer")]
    public async Task Failed_verification_leaves_active_database_intact(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        var backup = await fixture.Service.CreateAsync(BackupReason.Manual, ct);
        var path = Path.Combine(fixture.DirectoryPath, backup.FileName);
        if (reason == "corrupt")
        {
            await File.WriteAllTextAsync(path, "invalid", ct);
        }
        else
        {
            await using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false }.ToString());
            await copy.OpenAsync(ct);
            await using var command = copy.CreateCommand();
            command.CommandText = reason switch
            {
                "schema" => "DROP TABLE Alerts",
                "empty" => "DELETE FROM Users",
                "invalid-identity" => "UPDATE Users SET Salt = X'00'",
                "unreachable-user" => "UPDATE Users SET Username = ' OPERATOR '",
                "blank-user" => "UPDATE Users SET Username = char(9)",
                "empty-id" => "UPDATE Users SET Id = '00000000-0000-0000-0000-000000000000'",
                _ => "INSERT INTO __EFMigrationsHistory VALUES ('29991231235959_Future','8.0')"
            };
            await command.ExecuteNonQueryAsync(ct);
        }

        await using (var current = fixture.CreateDbContext())
            await fixture.InsertAuditAsync(current, "AfterBackup", ct);
        var restore = () => fixture.Service.RestoreAsync(backup.FileName, ct);
        await restore.Should().ThrowAsync<Exception>();
        await using var unchanged = fixture.CreateDbContext();
        (await unchanged.AuditLogs.SingleAsync(ct)).Action.Should().Be("AfterBackup");
        fixture.AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Backup_of_damaged_database_is_not_published()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new BackupFixture();
        await File.WriteAllTextAsync(fixture.Paths.DatabasePath, "invalid", ct);
        var create = () => fixture.Service.CreateAsync(BackupReason.Manual, ct);
        await create.Should().ThrowAsync<Exception>();
        (await fixture.Service.ListAsync(ct)).Should().BeEmpty();
        fixture.AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Restored_administrator_can_sign_in_using_the_normal_login_path()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await BackupFixture.CreateAsync(ct);
        var auth = new AuthenticationService(new EfUserStore(fixture), new Pbkdf2PasswordHasher(), TimeProvider.System);
        var password = Guid.NewGuid().ToString("N");
        await using (var db = fixture.CreateDbContext())
            await db.Users.ExecuteDeleteAsync(ct);
        var administrator = await auth.BootstrapAdministratorAsync(" 管理员é ", password, ct);
        administrator.Succeeded.Should().BeTrue();
        var backup = await fixture.Service.CreateAsync(BackupReason.Manual, ct);
        await using (var db = fixture.CreateDbContext())
            await db.Users.ExecuteDeleteAsync(ct);

        await fixture.Service.RestoreAsync(backup.FileName, ct);

        var login = await auth.LoginAsync("管理员é", password, ct);
        login.Succeeded.Should().BeTrue();
        login.UserId.Should().Be(administrator.UserId);
        var sessions = new SessionStore(TimeProvider.System);
        var session = sessions.Create(login.UserId!.Value);
        sessions.Validate(session.Token).UserId.Should().Be(administrator.UserId);
    }

    private sealed class BackupFixture : IDbContextFactory<DsControlDbContext>, IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("DsControl.Backup.");
        public ServicePaths Paths { get; }
        public string DirectoryPath => SqliteBackupService.GetBackupDirectory(Paths);
        public SqliteBackupService Service { get; }

        public BackupFixture()
        {
            Paths = ServicePaths.Create(Path.Combine(_root.FullName, "data", "controller.db"));
            Service = new SqliteBackupService(Paths, TimeProvider.System);
        }

        public static async Task<BackupFixture> CreateAsync(CancellationToken ct, bool oldSchema = false)
        {
            var fixture = new BackupFixture();
            await using var context = fixture.CreateDbContext();
            await context.GetService<IMigrator>().MigrateAsync(
                oldSchema ? context.Database.GetMigrations().Reverse().Skip(1).First() : null, ct);
            context.Users.Add(new ApplicationUserEntity
            {
                Id = Guid.NewGuid(), Username = "operator",
                PasswordHash = new byte[Pbkdf2PasswordHasher.OutputSize], Salt = new byte[Pbkdf2PasswordHasher.SaltSize],
                CreatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync(ct);
            return fixture;
        }

        public DsControlDbContext CreateDbContext() => new(new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
                { DataSource = Paths.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()).Options);

        public DsControlDbContext OpenBackup(BackupInfo file) => new(new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(DirectoryPath, file.FileName), Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString()).Options);

        public async Task<long> CountAuditAsync(BackupInfo file, CancellationToken ct)
        {
            await using var copy = OpenBackup(file);
            return await copy.AuditLogs.LongCountAsync(ct);
        }

        public async Task InsertAuditAsync(DsControlDbContext context, string action, CancellationToken ct)
        {
            context.AuditLogs.Add(new AuditLogEntity
            {
                Source = "Manual", Timestamp = DateTimeOffset.UtcNow, Action = action,
                Outcome = "Succeeded", CorrelationId = Guid.NewGuid()
            });
            await context.SaveChangesAsync(ct);
        }

        public void AssertNoTemporaryFiles() =>
            _root.EnumerateFiles("*.tmp*", SearchOption.AllDirectories).Should().BeEmpty();

        public ValueTask DisposeAsync()
        {
            using var db = CreateDbContext();
            SqliteConnection.ClearPool((SqliteConnection)db.Database.GetDbConnection());
            _root.Delete(recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
