using DsControl.Contracts;
using DsControl.Core.Backup;
using DsControl.Infrastructure.Backup;
using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Core.Security;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Isapi;
using DsControl.Infrastructure.Isapi.Plans;
using DsControl.Infrastructure.Persistence;
using DsControl.Infrastructure.Security;
using DsControl.Service.Provisioning;
using DsControl.Service.Rpc;
using DsControl.Service.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DsControl.Service.Composition;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDsControl(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var configuredPath = configuration["Database:Path"];
        var paths = string.IsNullOrWhiteSpace(configuredPath)
            ? ServicePaths.CreateDefault()
            : ServicePaths.Create(configuredPath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();

        services.AddSingleton(paths);
        services.AddSingleton<MaintenanceGate>();
        services.AddSingleton<IBackupService, SqliteBackupService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IBootstrapTokenStore>(
            _ => new FileBootstrapTokenStore(BootstrapTokenFile.DefaultPath));
        services.AddSingleton<IServiceProvisioner, ServiceProvisioner>();
        services.AddSingleton<IStartupSequencer>(provider => new StartupSequencer(
            provider.GetRequiredService<IServiceProvisioner>(),
            provider.GetRequiredService<IDatabaseInitializer>()));
        services.AddDbContextFactory<DsControlDbContext>(options =>
            options.UseSqlite(connectionString));
        services.AddSingleton<IUserStore, EfUserStore>();
        services.AddSingleton<IDeviceStore, EfDeviceStore>();
        services.AddSingleton<IAuditLog, EfAuditLog>();
        services.AddSingleton<IDatabaseInitializer, EfDatabaseInitializer>();
        services.AddSingleton<IDeviceCredentialStore, WindowsCredentialStore>();
        services.AddSingleton<IIsapiHttpClientFactory, IsapiHttpClientFactory>();
        services.AddSingleton<HikvisionIsapiGateway>();
        services.AddSingleton<IHikvisionGateway>(provider =>
            provider.GetRequiredService<HikvisionIsapiGateway>());
        services.AddSingleton<IHikvisionPlanApiGateway>(provider =>
            provider.GetRequiredService<HikvisionIsapiGateway>());
        services.AddSingleton<HikvisionPlanMapper>();
        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<SessionStore>();
        services.AddSingleton<DeviceConfigurationService>();
        services.AddSingleton<DeviceOperationLock>();
        services.AddSingleton<DoorControlService>();
        services.AddSingleton<IScheduleExecutionStore, EfScheduleExecutionStore>();
        services.AddSingleton<IScheduleAlertStore, EfScheduleAlertStore>();
        services.AddSingleton<IScheduledDoorExecutor, ScheduledDoorExecutor>();
        services.AddSingleton<IRetryDelay, SystemRetryDelay>();
        services.AddSingleton<ScheduleEvaluator>();
        services.AddSingleton<LocalScheduleRunner>();
        services.AddSingleton<LocalScheduleWakeSignal>();
        services.AddSingleton<IDevicePlanGateway, HikvisionDevicePlanGateway>();
        services.AddSingleton<IDevicePlanSnapshotStore, EfDevicePlanSnapshotStore>();
        services.AddSingleton<DevicePlanSyncService>();
        services.AddSingleton<EfScheduleStore>();
        services.AddSingleton<ScheduleValidator>();
        services.AddSingleton<EfAuditQueryStore>();
        services.AddSingleton<AuditCsvExporter>();
        services.AddSingleton<EfAlertQueryStore>();
        services.AddSingleton<DsControlRpcService>();
        services.AddSingleton<IDsControlRpc>(provider =>
            provider.GetRequiredService<DsControlRpcService>());
        services.AddSingleton<INamedPipeServerFactory, SecureNamedPipeServerFactory>();
        services.AddOptions<NamedPipeRpcOptions>()
            .Bind(configuration.GetSection(NamedPipeRpcOptions.SectionName));
        services.AddHostedService<LocalScheduleBackgroundService>();
        services.AddHostedService<DailyBackupService>();
        services.AddHostedService<NamedPipeRpcBackgroundService>();
        return services;
    }
}
