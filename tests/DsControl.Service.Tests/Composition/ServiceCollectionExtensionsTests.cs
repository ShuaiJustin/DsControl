using DsControl.Core.Auditing;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Core.Scheduling;
using DsControl.Infrastructure.Persistence;
using DsControl.Infrastructure.Isapi;
using DsControl.Infrastructure.Isapi.Plans;
using DsControl.Service.Composition;
using DsControl.Service.Rpc;
using DsControl.Service.Scheduling;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DsControl.Service.Tests.Composition;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public async Task Stateful_services_are_singletons_without_captive_db_contexts()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"DsControl.Composition-{Guid.NewGuid():N}.db");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Path"] = databasePath,
                    ["Rpc:PipeName"] = $"DsControl.Tests.{Guid.NewGuid():N}",
                })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();

            services.AddDsControl(configuration);

            AssertSingleton<DeviceConfigurationService>(services);
            AssertSingleton<DoorControlService>(services);
            AssertSingleton<DeviceOperationLock>(services);
            AssertSingleton<SessionStore>(services);
            AssertSingleton<DsControlRpcService>(services);
            AssertSingleton<IUserStore>(services);
            AssertSingleton<IDeviceStore>(services);
            AssertSingleton<IAuditLog>(services);
            AssertSingleton<IScheduleExecutionStore>(services);
            AssertSingleton<IScheduleAlertStore>(services);
            AssertSingleton<IScheduledDoorExecutor>(services);
            AssertSingleton<IRetryDelay>(services);
            AssertSingleton<LocalScheduleRunner>(services);
            AssertSingleton<LocalScheduleWakeSignal>(services);
            AssertSingleton<IIsapiHttpClientFactory>(services);
            AssertSingleton<IHikvisionPlanApiGateway>(services);
            AssertSingleton<IDevicePlanGateway>(services);
            AssertSingleton<IDevicePlanSnapshotStore>(services);
            AssertSingleton<DevicePlanSyncService>(services);
            AssertSingleton<EfScheduleStore>(services);
            AssertSingleton<ScheduleValidator>(services);
            AssertSingleton<EfAuditQueryStore>(services);
            AssertSingleton<AuditCsvExporter>(services);
            AssertSingleton<EfAlertQueryStore>(services);
            AssertSingleton<IDbContextFactory<DsControlDbContext>>(services);
            services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType == typeof(LocalScheduleBackgroundService))
                .Should().ContainSingle();
            await using var provider = services.BuildServiceProvider(
                new ServiceProviderOptions
                {
                    ValidateOnBuild = true,
                    ValidateScopes = true,
                });
            provider.GetRequiredService<DeviceConfigurationService>().Should().BeSameAs(
                provider.GetRequiredService<DeviceConfigurationService>());
            provider.GetRequiredService<IDeviceStore>().Should().BeOfType<EfDeviceStore>();
            provider.GetRequiredService<IScheduleExecutionStore>()
                .Should().BeOfType<EfScheduleExecutionStore>();
            provider.GetRequiredService<IScheduleAlertStore>()
                .Should().BeOfType<EfScheduleAlertStore>();
            provider.GetRequiredService<IDevicePlanGateway>()
                .Should().BeOfType<HikvisionDevicePlanGateway>();
            provider.GetRequiredService<IDevicePlanSnapshotStore>()
                .Should().BeOfType<EfDevicePlanSnapshotStore>();
            provider.GetRequiredService<IHikvisionGateway>().Should().BeSameAs(
                provider.GetRequiredService<IHikvisionPlanApiGateway>());
            var factory = provider.GetRequiredService<IDbContextFactory<DsControlDbContext>>();
            await using var first = await factory.CreateDbContextAsync(cancellationToken);
            await using var second = await factory.CreateDbContextAsync(cancellationToken);
            first.Should().NotBeSameAs(second);
        }
        finally
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    private static void AssertSingleton<T>(IServiceCollection services)
    {
        services.Where(descriptor => descriptor.ServiceType == typeof(T))
            .Should().ContainSingle()
            .Which.Lifetime.Should().Be(ServiceLifetime.Singleton);
    }
}
