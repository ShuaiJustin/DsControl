using DsControl.Contracts;
using DsControl.Contracts.Rpc;
using DsControl.Core.Authentication;
using DsControl.Service.Scheduling;
using DsControl.TestSupport.Authentication;
using DsControl.TestSupport.Scheduling;
using DsControl.TestSupport.Time;
using Microsoft.Extensions.Logging.Abstractions;
using DsControl.Core.Backup;
using DsControl.Service.Composition;
using DsControl.Service.Rpc;
using FluentAssertions;
using StreamJsonRpc;

namespace DsControl.Service.Tests.Rpc;

public sealed partial class ScheduleRpcTests
{
    [Fact]
    public async Task Backup_restore_requires_an_active_session_confirmation_and_fresh_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new TestBackups();
        await using var f = await ScheduleRpcFixture.CreateAsync(ct, backups: store);
        var token = await f.CreateAdministratorAsync(ct);
        var copy = await f.Rpc.CreateBackupAsync(token, ct);
        (await f.Rpc.ListBackupsAsync(token, ct)).Should().ContainSingle().Which.Should().Be(copy);
        copy.Reason.Should().Be(BackupReason.Manual);
        var request = new RestoreBackupRequest(token, copy.FileName, "operator", "test-password", "恢复");
        request.ToString().Should().NotContain(token).And.NotContain(request.Password);
        foreach (var (invalid, code) in new[]
        {
            (request with { SessionToken = "invalid" }, RpcErrorCodes.AuthenticationRequired),
            (request with { Confirmation = "" }, RpcErrorCodes.InvalidRequest),
            (request with { Password = "wrong" }, RpcErrorCodes.ReauthenticationFailed)
        })
        {
            var restore = () => f.Rpc.RestoreBackupAsync(invalid, ct);
            (await restore.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(code);
        }
        store.RestoreCalls.Should().Be(0);
    }

    [Fact]
    public async Task Backup_restore_drains_work_refuses_new_calls_and_revokes_all_sessions()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new MaintenanceGate();
        var store = new TestBackups();
        await using var f = await ScheduleRpcFixture.CreateAsync(ct, backups: store, maintenance: gate);
        var token = await f.CreateAdministratorAsync(ct);
        var other = await f.Rpc.LoginAsync(new LoginRequest("operator", "test-password"), ct);
        var copy = await f.Rpc.CreateBackupAsync(token, ct);
        var request = new RestoreBackupRequest(token, copy.FileName, "operator", "test-password", "恢复");
        using var active = gate.Enter();
        var restore = f.Rpc.RestoreBackupAsync(request, ct);
        restore.IsCompleted.Should().BeFalse();
        store.RestoreCalls.Should().Be(0);
        var mutation = () => f.Rpc.SaveScheduleAsync(f.ValidDeviceSchedule(token), ct);
        (await mutation.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.MaintenanceMode);
        gate.TryEnter().Should().BeNull();
        active.Dispose();
        await restore.WaitAsync(ct);
        store.RestoreCalls.Should().Be(1);
        foreach (var revoked in new[] { token, other.SessionToken! })
        {
            var read = () => f.Rpc.ListBackupsAsync(revoked, ct);
            (await read.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
        }
        (await f.Rpc.LoginAsync(new LoginRequest("operator", "test-password"), ct)).SessionToken.Should().NotBeNull();
    }

    [Fact]
    public async Task Backup_canceled_maintenance_reopens_admission_and_restore_failure_is_sanitized()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new MaintenanceGate();
        var store = new TestBackups { FailRestore = true };
        await using var f = await ScheduleRpcFixture.CreateAsync(ct, backups: store, maintenance: gate);
        var token = await f.CreateAdministratorAsync(ct);
        var request = new RestoreBackupRequest(token, "manual.db", "operator", "test-password", "恢复");
        using (gate.Enter())
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = f.Rpc.RestoreBackupAsync(request, stop.Token);
            await stop.CancelAsync();
            await FluentActions.Awaiting(() => pending).Should().ThrowAsync<OperationCanceledException>();
        }
        store.RestoreCalls.Should().Be(0);
        var restore = () => f.Rpc.RestoreBackupAsync(request, ct);
        (await restore.Should().ThrowAsync<LocalRpcException>()).Which.Message.Should().Be(RpcSafeErrors.StorageUnavailable);
        store.RestoreCalls.Should().Be(1);
        await f.Rpc.GetBootstrapStatusAsync(ct);
    }

    [Fact]
    public async Task Polling_does_not_extend_an_idle_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ScheduleRpcFixture.CreateAsync(ct);
        var token = await f.CreateAdministratorAsync(ct);
        f.Time.Advance(TimeSpan.FromMinutes(20));
        await f.Rpc.PollOverviewAsync(token, ct);
        f.Time.Advance(TimeSpan.FromMinutes(10));
        var read = () => f.Rpc.GetOverviewAsync(token, ct);
        (await read.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
    }

    [Fact]
    public async Task Backup_and_restore_roundtrip_through_the_named_pipe()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = stop.Token;
        var store = new TestBackups();
        await using var host = await RpcTestHost.StartAsync(ct, backups: store);
        await using var client = await DsControlRpcClient.ConnectAsync(host.PipeName, ct);
        var rpc = client.Proxy;
        var user = await rpc.CreateAdministratorAsync(new("operator", "test-password", RpcTestHost.BootstrapToken), ct);
        var token = user.SessionToken!;
        var copy = await rpc.CreateBackupAsync(token, ct);
        (await rpc.ListBackupsAsync(token, ct)).Should().ContainSingle().Which.Should().Be(copy);
        await rpc.PollOverviewAsync(token, ct);
        await rpc.RestoreBackupAsync(new(token, copy.FileName, "operator", "test-password", "恢复"), ct);
        store.RestoreCalls.Should().Be(1);
        var read = () => rpc.ListBackupsAsync(token, ct);
        (await read.Should().ThrowAsync<RemoteInvocationException>()).Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
    }

    [Fact]
    public async Task Daily_backup_skips_unconfigured_and_maintenance_then_runs_once_per_local_day()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var users = new InMemoryUserStore();
        var gate = new MaintenanceGate();
        var store = new TestBackups { Clock = time };
        var alerts = new InMemoryScheduleAlertStore();
        using var service = new DailyBackupService(new ReadyStartup(), gate, users, store, alerts,
            time, NullLogger<DailyBackupService>.Instance);
        await service.CheckAsync(ct);
        store.Copies.Should().BeEmpty();
        var authentication = new AuthenticationService(users, new FastPasswordHasher(), time);
        (await authentication.BootstrapAdministratorAsync("operator", "test-password", ct)).Succeeded.Should().BeTrue();
        using (await gate.EnterMaintenanceAsync(ct)) await service.CheckAsync(ct);
        store.Copies.Should().BeEmpty();
        store.FailCreate = true;
        await service.CheckAsync(ct);
        alerts.Active.Should().ContainSingle().Which.Code.Should().Be("DAILY_BACKUP_FAILED");
        store.FailCreate = false;
        await service.CheckAsync(ct);
        await service.CheckAsync(ct);
        alerts.Active.Should().BeEmpty();
        store.Copies.Should().ContainSingle().Which.Reason.Should().Be(BackupReason.Daily);
        time.Advance(TimeSpan.FromDays(1));
        await service.CheckAsync(ct);
        store.Copies.Should().HaveCount(2);
    }

    [Fact]
    public async Task Backup_uncertain_commit_blocks_all_admission_including_background_tasks()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new MaintenanceGate();
        var store = new TestBackups { UncertainCommit = true };
        await using var f = await ScheduleRpcFixture.CreateAsync(ct, backups: store, maintenance: gate);
        var token = await f.CreateAdministratorAsync(ct);
        var restore = () => f.Rpc.RestoreBackupAsync(
            new RestoreBackupRequest(token, "manual.db", "operator", "test-password", "恢复"), ct);
        (await restore.Should().ThrowAsync<LocalRpcException>()).Which.Message.Should().Be("DATABASE_RECOVERY_REQUIRED");
        gate.TryEnter().Should().BeNull();
        var read = () => f.Rpc.GetOverviewAsync(token, ct);
        (await read.Should().ThrowAsync<LocalRpcException>()).Which.Message.Should().Be("DATABASE_RECOVERY_REQUIRED");
        var login = () => f.Rpc.LoginAsync(new LoginRequest("operator", "test-password"), ct);
        (await login.Should().ThrowAsync<LocalRpcException>()).Which.Message.Should().Be("DATABASE_RECOVERY_REQUIRED");
        store.RestoreCalls.Should().Be(1);
    }

    private sealed class ReadyStartup : IStartupSequencer
    {
        public Task WaitForStartupAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestBackups : IBackupService
    {
        public List<BackupInfo> Copies { get; } = [];
        public int RestoreCalls { get; private set; }
        public bool FailRestore { get; init; }
        public bool UncertainCommit { get; init; }
        public bool FailCreate { get; set; }
        public TimeProvider Clock { get; init; } = TimeProvider.System;
        public Task<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BackupInfo>>(Copies);

        public Task<BackupInfo> CreateAsync(BackupReason reason, CancellationToken ct)
        {
            if (FailCreate) throw new IOException("disk unavailable");
            var copy = new BackupInfo("manual.db", reason, Clock.GetUtcNow(), 4096);
            Copies.Add(copy);
            return Task.FromResult(copy);
        }

        public Task RestoreAsync(string fileName, CancellationToken ct)
        {
            RestoreCalls++;
            if (UncertainCommit) throw new BackupRecoveryRequiredException();
            if (FailRestore) throw new IOException("private path");
            return Task.CompletedTask;
        }
    }
}
