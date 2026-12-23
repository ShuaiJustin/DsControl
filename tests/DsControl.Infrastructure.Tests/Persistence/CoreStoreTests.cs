using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DsControl.Infrastructure.Tests.Persistence;

public sealed class CoreStoreTests
{
    [Fact]
    public async Task Administrator_bootstrap_is_atomic_and_survives_restart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var store = new EfUserStore(database.Factory);
        var attempts = new[]
        {
            store.TryCreateAdministratorAsync(CreateUser("OPERATOR-A"), cancellationToken),
            store.TryCreateAdministratorAsync(CreateUser("OPERATOR-B"), cancellationToken),
        };

        var results = await Task.WhenAll(attempts);
        var restarted = new EfUserStore(database.Factory);

        results.Should().ContainSingle(result => result);
        (await restarted.AdministratorExistsAsync(cancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task Authentication_failures_are_rechecked_and_locked_atomically()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var store = new EfUserStore(database.Factory);
        var user = CreateUser("OPERATOR");
        (await store.TryCreateAdministratorAsync(user, cancellationToken)).Should().BeTrue();
        var attemptedAt = new DateTimeOffset(2026, 7, 15, 4, 0, 0, TimeSpan.Zero);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            store.ApplyAuthenticationAttemptAsync(
                user.Id,
                passwordVerified: false,
                attemptedAt,
                maxFailedAttempts: 5,
                TimeSpan.FromMinutes(10),
                cancellationToken)));

        var persisted = await store.FindByNormalizedUsernameAsync(
            user.NormalizedUsername,
            cancellationToken);
        persisted.Should().NotBeNull();
        persisted!.FailedAttempts.Should().Be(5);
        persisted.LockoutUntil.Should().Be(attemptedAt.AddMinutes(10));
    }

    [Fact]
    public async Task Device_snapshot_round_trips_after_restart_with_deterministic_commands_json()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var store = new EfDeviceStore(database.Factory);
        var device = CreateDevice();

        await store.UpsertAsync(device, cancellationToken);

        var restarted = new EfDeviceStore(database.Factory);
        var restored = await restarted.FindByIdAsync(device.Id, cancellationToken);
        var visible = await restarted.FindVisibleAsync(cancellationToken);
        await using var context = await database.Factory.CreateDbContextAsync(cancellationToken);
        var commandsJson = await context.Devices
            .Where(candidate => candidate.Id == device.Id)
            .Select(candidate => candidate.CommandsJson)
            .SingleAsync(cancellationToken);

        restored.Should().BeEquivalentTo(device);
        visible.Should().BeEquivalentTo(device);
        commandsJson.Should().Be("[\"close\",\"open\"]");
        File.ReadAllText(database.Path).Should().NotContain("fake-device-secret");
    }

    [Fact]
    public async Task Explicit_id_new_enabled_device_maps_to_typed_conflict_across_stores()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var firstStore = new EfDeviceStore(database.Factory);
        var secondStore = new EfDeviceStore(database.Factory);
        await firstStore.UpsertAsync(CreateDevice(), cancellationToken);
        var second = CreateDevice() with
        {
            Address = "second-controller.test",
        };

        var act = () => secondStore.UpsertAsync(second, cancellationToken);

        await act.Should().ThrowAsync<DeviceStoreConflictException>();
    }

    [Fact]
    public async Task Endpoint_unique_conflict_is_not_mapped_as_device_visibility_conflict()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var store = new EfDeviceStore(database.Factory);
        var first = CreateDevice() with { Enabled = false };
        var second = CreateDevice() with
        {
            Enabled = false,
            Address = first.Address,
            Port = first.Port,
            Scheme = first.Scheme,
        };
        await store.UpsertAsync(first, cancellationToken);

        var act = () => store.UpsertAsync(second, cancellationToken);

        var error = await act.Should().ThrowAsync<DbUpdateException>();
        error.Which.Should().BeOfType<DbUpdateException>();
    }

    [Fact]
    public async Task Audit_append_persists_without_an_external_save_call()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var audit = new EfAuditLog(database.Factory);
        var correlationId = Guid.NewGuid();

        await audit.AppendAsync(
            new AuditLogEntry(
                DateTimeOffset.UnixEpoch,
                null,
                null,
                1,
                "manual",
                "Open",
                "Succeeded",
                null,
                correlationId),
            cancellationToken);

        await using var context = await database.Factory.CreateDbContextAsync(cancellationToken);
        (await context.AuditLogs.CountAsync(cancellationToken)).Should().Be(1);
        (await context.AuditLogs.SingleAsync(cancellationToken)).CorrelationId
            .Should().Be(correlationId);
    }

    [Fact]
    public async Task Device_store_rejects_an_excessive_capability_command_snapshot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var store = new EfDeviceStore(database.Factory);
        var commands = Enumerable.Range(0, 65)
            .Select(index => $"command-{index:D2}")
            .ToHashSet(StringComparer.Ordinal);
        var device = CreateDevice() with
        {
            Capabilities = new DeviceCapabilities(true, false, commands),
        };

        var act = () => store.UpsertAsync(device, cancellationToken);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Device_store_safely_ignores_a_malformed_commands_snapshot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(cancellationToken);
        var store = new EfDeviceStore(database.Factory);
        var device = CreateDevice();
        await store.UpsertAsync(device, cancellationToken);
        await using (var context = await database.Factory.CreateDbContextAsync(cancellationToken))
        {
            var entity = await context.Devices.SingleAsync(cancellationToken);
            entity.CommandsJson = "{invalid";
            await context.SaveChangesAsync(cancellationToken);
        }

        var restored = await store.FindByIdAsync(device.Id, cancellationToken);

        restored.Should().NotBeNull();
        restored!.Capabilities.Should().BeNull();
    }

    private static AuthenticationUser CreateUser(string username) =>
        new(
            Guid.NewGuid(),
            username,
            new PasswordHash([1, 2, 3], [4, 5, 6]),
            0,
            null,
            true,
            DateTimeOffset.UnixEpoch);

    private static DeviceConfiguration CreateDevice() =>
        new(
            Guid.NewGuid(),
            "Front",
            "https",
            "controller.test",
            443,
            "device-user",
            $"DsControl/device/{Guid.NewGuid():D}",
            2,
            TimeSpan.FromSeconds(8),
            new string('A', 64),
            new DeviceIdentity("model", "firmware", 4),
            new DeviceCapabilities(
                true,
                true,
                new HashSet<string>(["open", "close"], StringComparer.Ordinal)),
            true,
            DateTimeOffset.UnixEpoch);

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(string path, IDbContextFactory<DsControlDbContext> factory)
        {
            Path = path;
            Factory = factory;
        }

        public string Path { get; }

        public IDbContextFactory<DsControlDbContext> Factory { get; }

        public static async Task<TestDatabase> CreateAsync(CancellationToken cancellationToken)
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"DsControl.CoreStores-{Guid.NewGuid():N}.db");
            var options = new DbContextOptionsBuilder<DsControlDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False")
                .Options;
            var database = new TestDatabase(path, new TestDbContextFactory(options));
            await using var context = await database.Factory.CreateDbContextAsync(cancellationToken);
            await context.Database.MigrateAsync(cancellationToken);
            return database;
        }

        public ValueTask DisposeAsync()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<DsControlDbContext> options)
        : IDbContextFactory<DsControlDbContext>
    {
        public DsControlDbContext CreateDbContext() => new(options);
    }
}
