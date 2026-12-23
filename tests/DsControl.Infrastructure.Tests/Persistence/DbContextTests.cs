using DsControl.Infrastructure.Persistence;
using DsControl.Core.Scheduling;
using DsControl.TestSupport.Scheduling;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class DbContextTests
{
    [Fact]
    public async Task Activation_migration_preserves_legacy_states_and_relational_data_across_schema_round_trip()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(ct);
        var options = new DbContextOptionsBuilder<DsControlDbContext>().UseSqlite(connection).Options;
        await using var db = new DsControlDbContext(options);
        var migrator = db.GetService<IMigrator>();
        const string previous = "20260717044145_AddHolidayExceptionName";
        await migrator.MigrateAsync(previous, ct);
        db.Devices.Add(CreateDevice(ScheduleFixtures.DeviceId, "Controller", "https", "controller.test", 443));
        await db.SaveChangesAsync(ct);
        var activeId = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        foreach (var (id, state) in new[] { (activeId, "Synced"), (draftId, "Draft") })
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Schedules (Id,DeviceId,DoorNumber,Name,Mode,TimeZoneId,Enabled,SyncState,Revision) "
                + "VALUES ($id,$device,1,$name,'Local','China Standard Time',1,$state,1)";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$device", ScheduleFixtures.DeviceId);
            insert.Parameters.AddWithValue("$name", state);
            insert.Parameters.AddWithValue("$state", state);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await migrator.MigrateAsync(null, ct);
        var records = await new ScheduleRepository(db).ListAsync(ct);
        records.Single(record => record.Definition.Id == activeId).ActiveLocalSchedule.Should().NotBeNull();
        records.Single(record => record.Definition.Id == draftId).ActiveLocalSchedule.Should().BeNull();
        (await db.Schedules.AsNoTracking().ToArrayAsync(ct)).Should().OnlyContain(entity => entity.ActiveLocalScheduleJson == null);
        var legacy = records.Single(record => record.Definition.Id == activeId);
        var repository = new ScheduleRepository(db);
        var saved = await repository.SaveAsync(legacy.Definition with { Name = "Unsynced edit", Enabled = false }, ScheduleSyncState.Draft, ct);
        saved.ActiveLocalSchedule!.Definition.Name.Should().Be("Synced");
        saved.ActiveLocalSchedule.Revision.Should().Be(1);
        db.ChangeTracker.Clear();

        // Schema downgrade preserves relational drafts, not activation snapshots; deployment recovery needs a cold backup.
        await migrator.MigrateAsync(previous, ct);
        await migrator.MigrateAsync(null, ct);
        db.ChangeTracker.Clear();
        var restored = (await repository.GetAsync(activeId, ct))!;
        restored.Definition.Name.Should().Be("Unsynced edit");
        restored.Revision.Should().Be(2);
        restored.ActiveLocalSchedule.Should().BeNull();
        (await repository.GetAsync(draftId, ct))!.SyncState.Should().Be(ScheduleSyncState.Draft);
    }

    [Fact]
    public async Task Usernames_are_unique_without_regard_to_case()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);

        dbContext.Users.Add(CreateUser("operator"));
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.Users.Add(CreateUser("OPERATOR"));

        var act = () => dbContext.SaveChangesAsync(cancellationToken);

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Initial_foundation_migration_applies_and_enforces_username_uniqueness()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var options = new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var dbContext = new DsControlDbContext(options);

        await dbContext.Database.MigrateAsync(cancellationToken);

        var appliedMigrations = await dbContext.Database.GetAppliedMigrationsAsync(cancellationToken);
        appliedMigrations.Should().ContainSingle(
            migration => migration.EndsWith("_InitialFoundation", StringComparison.Ordinal));
        dbContext.Users.Add(CreateUser("operator"));
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.Users.Add(CreateUser("OPERATOR"));

        var act = () => dbContext.SaveChangesAsync(cancellationToken);

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Latest_migration_deterministically_normalizes_legacy_enabled_devices()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var options = new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var dbContext = new DsControlDbContext(options);
        var migrator = dbContext.GetService<IMigrator>();
        await migrator.MigrateAsync(
            "20260715062318_PersistDeviceCapabilitySnapshot",
            cancellationToken);
        var olderId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var keeperId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var tiedId = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var nullTimestampId = Guid.Parse("00000000-0000-0000-0000-000000000004");
        var latestConnection = new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero);
        var devices = new[]
        {
            CreateDevice(olderId, "Older", "https", "192.0.2.10", 443),
            CreateDevice(keeperId, "Keeper", "https", "192.0.2.11", 443),
            CreateDevice(tiedId, "Tied", "https", "192.0.2.12", 443),
            CreateDevice(nullTimestampId, "Never connected", "https", "192.0.2.13", 443),
        };
        devices[0].LastConnectedAt = latestConnection.AddDays(-1);
        devices[1].LastConnectedAt = latestConnection;
        devices[2].LastConnectedAt = latestConnection;
        dbContext.Devices.AddRange(devices);
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();

        await migrator.MigrateAsync(targetMigration: null, cancellationToken);

        var upgraded = await dbContext.Devices
            .AsNoTracking()
            .OrderBy(device => device.Id)
            .ToArrayAsync(cancellationToken);
        upgraded.Should().HaveCount(4);
        upgraded.Select(device => device.Id)
            .Should().BeEquivalentTo(devices.Select(device => device.Id));
        upgraded.Should().ContainSingle(device => device.Enabled)
            .Which.Id.Should().Be(keeperId);
        upgraded.Where(device => device.Id != keeperId)
            .Should().OnlyContain(device => !device.Enabled);
        upgraded.Select(device => device.CredentialTarget)
            .Should().BeEquivalentTo(devices.Select(device => device.CredentialTarget));
        var applied = await dbContext.Database.GetAppliedMigrationsAsync(cancellationToken);
        applied.Should().Contain(
            migration => migration.EndsWith(
                "_EnforceSingleEnabledDevice",
                StringComparison.Ordinal));

        dbContext.Devices.Add(
            CreateDevice(Guid.NewGuid(), "Blocked", "https", "192.0.2.14", 443));
        var addSecondEnabled = () => dbContext.SaveChangesAsync(cancellationToken);
        await addSecondEnabled.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Device_endpoint_is_unique_by_scheme_address_and_port()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);

        dbContext.Devices.Add(CreateDevice(Guid.NewGuid(), "Front", "https", "192.0.2.10", 443));
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.Devices.Add(CreateDevice(Guid.NewGuid(), "Rear", "https", "192.0.2.10", 443));

        var act = () => dbContext.SaveChangesAsync(cancellationToken);

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Repository_reads_return_immutable_models_instead_of_entities()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        var userId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var passwordHash = new byte[] { 1, 2, 3 };
        dbContext.Users.Add(CreateUser("operator", userId, passwordHash));
        dbContext.Devices.Add(CreateDevice(deviceId, "Front", "https", "192.0.2.10", 443));
        await dbContext.SaveChangesAsync(cancellationToken);

        var users = new UserRepository(dbContext);
        var devices = new DeviceRepository(dbContext);

        var user = await users.FindByUsernameAsync("OPERATOR", cancellationToken);
        var device = await devices.FindByIdAsync(deviceId, cancellationToken);

        user.Should().NotBeNull();
        user!.GetType().Should().NotBe(typeof(ApplicationUserEntity));
        user.PasswordHash.Should().Equal(passwordHash);
        var returnedPasswordHash = user.PasswordHash;
        returnedPasswordHash[0] = 99;
        user.PasswordHash.Should().Equal(passwordHash);
        var returnedSalt = user.Salt;
        returnedSalt[0] = 99;
        user.Salt.Should().Equal(2);
        device.Should().NotBeNull();
        device!.GetType().Should().NotBe(typeof(DeviceEntity));
    }

    [Fact]
    public void User_record_clones_constructor_byte_arrays()
    {
        var passwordHash = new byte[] { 1, 2, 3 };
        var salt = new byte[] { 4, 5, 6 };
        var user = new UserRecord(
            Guid.NewGuid(),
            "operator",
            passwordHash,
            salt,
            0,
            null,
            true,
            DateTimeOffset.UtcNow);

        passwordHash[0] = 99;
        salt[0] = 99;

        user.PasswordHash.Should().Equal(1, 2, 3);
        user.Salt.Should().Equal(4, 5, 6);
    }

    [Fact]
    public async Task Find_visible_returns_the_enabled_device()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        var deviceId = Guid.NewGuid();
        dbContext.Devices.Add(CreateDevice(deviceId, "Front", "https", "192.0.2.10", 443));
        await dbContext.SaveChangesAsync(cancellationToken);
        var repository = new DeviceRepository(dbContext);

        DeviceRecord? visibleDevice = await repository.FindVisibleAsync(cancellationToken);

        visibleDevice.Should().NotBeNull();
        visibleDevice!.Id.Should().Be(deviceId);
        visibleDevice.Enabled.Should().BeTrue();
        visibleDevice.GetType().Should().NotBe(typeof(DeviceEntity));
    }

    [Fact]
    public async Task Find_visible_returns_null_when_the_only_device_is_disabled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        var disabledDevice = CreateDevice(Guid.NewGuid(), "Front", "https", "192.0.2.10", 443);
        disabledDevice.Enabled = false;
        dbContext.Devices.Add(disabledDevice);
        await dbContext.SaveChangesAsync(cancellationToken);
        var repository = new DeviceRepository(dbContext);

        DeviceRecord? visibleDevice = await repository.FindVisibleAsync(cancellationToken);

        visibleDevice.Should().BeNull();
    }

    [Fact]
    public async Task Database_rejects_a_second_enabled_device()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        dbContext.Devices.Add(CreateDevice(Guid.NewGuid(), "Front", "https", "192.0.2.10", 443));
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.Devices.Add(CreateDevice(Guid.NewGuid(), "Rear", "https", "192.0.2.11", 443));

        var act = () => dbContext.SaveChangesAsync(cancellationToken);

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Database_allows_multiple_disabled_devices()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        var first = CreateDevice(Guid.NewGuid(), "Front", "https", "192.0.2.10", 443);
        var second = CreateDevice(Guid.NewGuid(), "Rear", "https", "192.0.2.11", 443);
        first.Enabled = false;
        second.Enabled = false;
        dbContext.Devices.AddRange(first, second);

        await dbContext.SaveChangesAsync(cancellationToken);

        (await dbContext.Devices.CountAsync(cancellationToken)).Should().Be(2);
    }

    [Fact]
    public async Task Device_repository_upsert_inserts_and_updates_a_device()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        var repository = new DeviceRepository(dbContext);
        var deviceId = Guid.NewGuid();
        var initial = CreateDeviceWriteModel(deviceId, "Front", true);

        await repository.UpsertAsync(initial, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        await repository.UpsertAsync(
            initial with { Name = "Main Entrance", Enabled = false },
            cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);

        var persisted = await dbContext.Devices.AsNoTracking().SingleAsync(cancellationToken);
        persisted.Id.Should().Be(deviceId);
        persisted.Name.Should().Be("Main Entrance");
        persisted.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Audit_repository_append_persists_an_audit_entry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var dbContext = await CreateDbContextAsync(connection, cancellationToken);
        var repository = new AuditLogRepository(dbContext);
        var correlationId = Guid.NewGuid();
        var entry = new AuditLogWriteModel(
            DateTimeOffset.UtcNow,
            null,
            null,
            1,
            "Service",
            "Door.Open",
            "Succeeded",
            null,
            correlationId);

        await repository.AppendAsync(entry, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);

        var persisted = await dbContext.AuditLogs.AsNoTracking().SingleAsync(cancellationToken);
        persisted.Source.Should().Be("Service");
        persisted.Action.Should().Be("Door.Open");
        persisted.Outcome.Should().Be("Succeeded");
        persisted.CorrelationId.Should().Be(correlationId);
    }

    [Fact]
    public void Default_service_path_uses_common_application_data()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DsControl",
            "data",
            "dscontrol.db");

        var databasePath = ServicePaths.DefaultDatabasePath;

        databasePath.Should().Be(expected);
        databasePath.Should().EndWith(Path.Combine("DsControl", "data", "dscontrol.db"));
    }

    [Fact]
    public void Service_paths_create_normalizes_path_and_creates_its_parent_directory()
    {
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var testRoot = Path.GetFullPath(
            Path.Combine(tempRoot, $"DsControl.Tests-{Guid.NewGuid():N}"));
        var databasePath = Path.Combine(testRoot, "nested", "..", "data", "dscontrol.db");

        try
        {
            var paths = ServicePaths.Create(databasePath);

            paths.DatabasePath.Should().Be(Path.GetFullPath(databasePath));
            Directory.Exists(Path.GetDirectoryName(paths.DatabasePath)).Should().BeTrue();
        }
        finally
        {
            DeleteDirectoryUnderRoot(testRoot, tempRoot);
        }

        Directory.Exists(testRoot).Should().BeFalse();
    }

    [Fact]
    public void Service_paths_create_rejects_a_blank_database_path()
    {
        var act = () => ServicePaths.Create(" ");

        act.Should().Throw<ArgumentException>();
    }

    private static ApplicationUserEntity CreateUser(
        string username,
        Guid? id = null,
        byte[]? passwordHash = null) =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
            Username = username,
            PasswordHash = passwordHash ?? new byte[] { 1 },
            Salt = new byte[] { 2 },
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static DeviceEntity CreateDevice(
        Guid id,
        string name,
        string scheme,
        string address,
        int port) =>
        new()
        {
            Id = id,
            Name = name,
            Scheme = scheme,
            Address = address,
            Port = port,
            DoorNumber = 1,
            Username = "device-user",
            CredentialTarget = $"DsControl/{id}",
        };

    private static DeviceWriteModel CreateDeviceWriteModel(Guid id, string name, bool enabled) =>
        new(
            id,
            name,
            "https",
            "192.0.2.10",
            443,
            1,
            "device-user",
            $"DsControl/{id}",
            8,
            null,
            null,
            null,
            enabled,
            null);

    private static async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task<DsControlDbContext> CreateDbContextAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var options = new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite(connection)
            .Options;
        var dbContext = new DsControlDbContext(options);
        await dbContext.Database.EnsureCreatedAsync(cancellationToken);
        return dbContext;
    }

    private static void DeleteDirectoryUnderRoot(string targetDirectory, string rootDirectory)
    {
        var resolvedRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var resolvedTarget = Path.GetFullPath(targetDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var requiredPrefix = resolvedRoot + Path.DirectorySeparatorChar;
        if (!resolvedTarget.StartsWith(requiredPrefix, comparison))
        {
            throw new InvalidOperationException("Cleanup target must be strictly under the temporary root.");
        }

        if (Directory.Exists(resolvedTarget))
        {
            Directory.Delete(resolvedTarget, recursive: true);
        }
    }
}
