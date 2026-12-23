using DsControl.Contracts;
using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Core.Security;
using DsControl.Infrastructure.Persistence;
using DsControl.Infrastructure.Security;
using DsControl.Service.Composition;
using DsControl.Service.Provisioning;
using DsControl.Service.Rpc;
using DsControl.TestSupport.Authentication;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DsControl.Service.Tests.Rpc;

internal sealed class RpcTestHost : IAsyncDisposable
{
    internal const string BootstrapToken = "test-bootstrap-token";

    private readonly IHost _host;

    private RpcTestHost(IHost host, string pipeName)
    {
        _host = host;
        PipeName = pipeName;
    }

    public string PipeName { get; }

    public FakeTimeProvider Time => (FakeTimeProvider)_host.Services
        .GetRequiredService<TimeProvider>();

    public HikvisionGatewayDouble Gateway => (HikvisionGatewayDouble)_host.Services
        .GetRequiredService<IHikvisionGateway>();

    public AuditLogDouble Audit => (AuditLogDouble)_host.Services
        .GetRequiredService<IAuditLog>();

    public DeviceStoreDouble Devices => (DeviceStoreDouble)_host.Services
        .GetRequiredService<IDeviceStore>();

    public DeviceCredentialStoreDouble Credentials =>
        (DeviceCredentialStoreDouble)_host.Services
            .GetRequiredService<IDeviceCredentialStore>();

    public static async Task<RpcTestHost> StartAsync(
        CancellationToken cancellationToken,
        IDatabaseInitializer? databaseInitializer = null,
        INamedPipeServerFactory? pipeFactory = null,
        DsControl.Core.Backup.IBackupService? backups = null)
    {
        var pipeName = $"DsControl.Tests.{Guid.NewGuid():N}";
        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<NamedPipeRpcOptions>(options => options.PipeName = pipeName);
        builder.Services.AddSingleton<TimeProvider>(
            new FakeTimeProvider(AuthenticationTestFactory.DefaultNow));
        builder.Services.AddSingleton<IUserStore, InMemoryUserStore>();
        builder.Services.AddSingleton<IBootstrapTokenStore>(
            new InMemoryBootstrapTokenStore(BootstrapToken));
        builder.Services.AddSingleton<IPasswordHasher, FastPasswordHasher>();
        builder.Services.AddSingleton<AuthenticationService>();
        builder.Services.AddSingleton<SessionStore>();
        builder.Services.AddSingleton<IDeviceStore, DeviceStoreDouble>();
        builder.Services.AddSingleton<IDeviceCredentialStore, DeviceCredentialStoreDouble>();
        builder.Services.AddSingleton<IHikvisionGateway, HikvisionGatewayDouble>();
        builder.Services.AddSingleton<IAuditLog, AuditLogDouble>();
        builder.Services.AddSingleton<DeviceConfigurationService>();
        builder.Services.AddSingleton<DoorControlService>();
        builder.Services.AddSingleton<IServiceProvisioner>(new AvailableProvisioner());
        builder.Services.AddSingleton<IStartupSequencer>(provider => new StartupSequencer(
            provider.GetRequiredService<IServiceProvisioner>(),
            provider.GetRequiredService<IDatabaseInitializer>()));
        if (backups is not null) builder.Services.AddSingleton(backups);
        builder.Services.AddSingleton<DsControlRpcService>();
        builder.Services.AddSingleton<IDsControlRpc>(provider =>
            provider.GetRequiredService<DsControlRpcService>());
        builder.Services.AddSingleton(
            databaseInitializer ?? new NoopDatabaseInitializer());
        builder.Services.AddSingleton(
            pipeFactory ?? new SecureNamedPipeServerFactory());
        builder.Services.AddHostedService<NamedPipeRpcBackgroundService>();
        var host = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await host.StartAsync(timeout.Token);
            return new RpcTestHost(host, pipeName);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _host.StopAsync(timeout.Token);
        }
        finally
        {
            _host.Dispose();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await _host.StopAsync(timeout.Token);
    }

    public (int Streams, int Tasks) GetActiveConnectionCounts()
    {
        var server = _host.Services.GetServices<IHostedService>()
            .OfType<NamedPipeRpcBackgroundService>()
            .Single();
        return (server.ActiveStreamCount, server.ActiveTaskCount);
    }

    public (bool Accepting, bool Stopping) GetLifecycleState()
    {
        var server = _host.Services.GetServices<IHostedService>()
            .OfType<NamedPipeRpcBackgroundService>()
            .Single();
        var lifetime = _host.Services.GetRequiredService<IHostApplicationLifetime>();
        return (server.IsAccepting, lifetime.ApplicationStopping.IsCancellationRequested);
    }

    /// <summary>
    /// Stands in for the real provisioner: bootstrap is available immediately, matching the
    /// post-provisioning state of a healthy installation.
    /// </summary>
    internal sealed class AvailableProvisioner : IServiceProvisioner
    {
        public void ProtectStorage() { }

        public Task ProvisionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public bool IsBootstrapAvailable => true;
    }

    private sealed class NoopDatabaseInitializer : IDatabaseInitializer
    {
        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
