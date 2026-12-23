using System.Security.AccessControl;
using System.Security.Principal;
using DsControl.Core.Authentication;
using DsControl.Infrastructure.Backup;
using DsControl.Infrastructure.Persistence;
using DsControl.Infrastructure.Security;
using DsControl.Service.Composition;
using DsControl.Service.Provisioning;
using DsControl.TestSupport.Authentication;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DsControl.Service.Tests.Provisioning;

public sealed class ServiceProvisionerTests
{
    [Fact]
    public async Task Provisioning_protects_the_data_directory_and_publishes_the_bootstrap_credential()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var cancellationToken = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"DsControl.Provisioning-{Guid.NewGuid():N}");
        try
        {
            var paths = ServicePaths.Create(Path.Combine(root, "data", "dscontrol.db"));
            var outside = Directory.CreateDirectory(Path.Combine(root, "backups"));
            var originalAcl = outside.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var unrelated = Path.Combine(outside.FullName, "daily-20261215-000000.db");
            await File.WriteAllTextAsync(unrelated, "unrelated", cancellationToken);
            var tokens = new FileBootstrapTokenStore(
                Path.Combine(paths.DatabaseDirectory, "bootstrap.token"));
            var registrations = new ServiceCollection();
            registrations.AddDbContextFactory<DsControlDbContext>(options =>
                options.UseSqlite($"Data Source={paths.DatabasePath};Pooling=False"));
            await using var services = registrations.BuildServiceProvider();
            var factory = services.GetRequiredService<IDbContextFactory<DsControlDbContext>>();
            var provisioner = new ServiceProvisioner(
                paths, new EfUserStore(factory), tokens, NullLogger<ServiceProvisioner>.Instance);
            var startup = new StartupSequencer(provisioner, new EfDatabaseInitializer(factory), cancellationToken);

            await startup.WaitForStartupAsync(cancellationToken);

            var backupDirectory = SqliteBackupService.GetBackupDirectory(paths);
            Path.GetDirectoryName(backupDirectory).Should().Be(paths.DatabaseDirectory);
            new DirectoryInfo(backupDirectory).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
            outside.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access).Should().Be(originalAcl);
            (await File.ReadAllTextAsync(unrelated, cancellationToken)).Should().Be("unrelated");
            provisioner.IsBootstrapAvailable.Should().BeTrue();
            File.Exists(tokens.TokenPath).Should().BeTrue();
            var security = new DirectoryInfo(paths.DatabaseDirectory).GetAccessControl();
            security.AreAccessRulesProtected.Should().BeTrue();
            var rules = security.GetAccessRules(
                    includeExplicit: true,
                    includeInherited: true,
                    typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                .Select(rule => rule.IdentityReference.Value)
                .ToArray();
            rules.Should().NotContain(new SecurityIdentifier(
                WellKnownSidType.BuiltinUsersSid, null).Value);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Provisioning_removes_the_bootstrap_credential_once_an_administrator_exists()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"DsControl.Provisioning-{Guid.NewGuid():N}");
        try
        {
            var paths = ServicePaths.Create(Path.Combine(root, "data", "dscontrol.db"));
            var users = new InMemoryUserStore();
            var tokens = new FileBootstrapTokenStore(
                Path.Combine(paths.DatabaseDirectory, "bootstrap.token"));
            await tokens.EnsureTrustedAsync(cancellationToken);
            var provisioner = new ServiceProvisioner(
                paths,
                users,
                tokens,
                NullLogger<ServiceProvisioner>.Instance);
            await users.TryCreateAdministratorAsync(
                new AuthenticationUser(
                    Guid.NewGuid(),
                    "operator",
                    new FastPasswordHasher().Hash("test-password"),
                    0,
                    null,
                    true,
                    DateTimeOffset.UtcNow),
                cancellationToken);

            provisioner.ProtectStorage();
            await provisioner.ProvisionAsync(cancellationToken);

            File.Exists(tokens.TokenPath).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Bootstrap_stays_unavailable_when_the_directory_cannot_be_secured()
    {
        // On a machine where the ACL cannot be applied (a restricted service identity, an
        // owner-mismatched directory) the first-administrator gate must fail closed: no
        // credential is published and IsBootstrapAvailable stays false. A file occupying the
        // token directory path simulates an unprotectable directory.
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"DsControl.Provisioning-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            var blockingFile = Path.Combine(root, "tokens");
            await File.WriteAllTextAsync(blockingFile, "not a directory", cancellationToken);
            var tokens = new FileBootstrapTokenStore(Path.Combine(blockingFile, "bootstrap.token"));
            var paths = ServicePaths.Create(Path.Combine(root, "data", "dscontrol.db"));
            var provisioner = new ServiceProvisioner(
                paths,
                new InMemoryUserStore(),
                tokens,
                NullLogger<ServiceProvisioner>.Instance);

            provisioner.ProtectStorage();
            await provisioner.ProvisionAsync(cancellationToken);

            provisioner.IsBootstrapAvailable.Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
    [Fact]
    public void Unsecurable_database_directory_stops_startup_before_migration()
    {
        var root = Directory.CreateTempSubdirectory("DsControl.Protection-");
        try
        {
            var paths = ServicePaths.Create(Path.Combine(root.FullName, "data", "site.db"));
            Directory.Delete(paths.DatabaseDirectory);
            File.WriteAllText(paths.DatabaseDirectory, "blocked");
            var tokens = new FileBootstrapTokenStore(Path.Combine(root.FullName, "token", "bootstrap.token"));
            var service = new ServiceProvisioner(paths, new InMemoryUserStore(), tokens, NullLogger<ServiceProvisioner>.Instance);
            FluentActions.Invoking(service.ProtectStorage).Should().Throw<InvalidOperationException>();
            service.IsBootstrapAvailable.Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }
    [Fact]
    public void Interrupted_database_replacement_must_not_resume_after_restart()
    {
        var root = Directory.CreateTempSubdirectory("DsControl.Interrupted-");
        try
        {
            var paths = ServicePaths.Create(Path.Combine(root.FullName, "data", "site.db"));
            File.WriteAllText(paths.RestoreMarkerPath, "pending");
            var tokens = new FileBootstrapTokenStore(Path.Combine(paths.DatabaseDirectory, "bootstrap.token"));
            var service = new ServiceProvisioner(paths, new InMemoryUserStore(), tokens, NullLogger<ServiceProvisioner>.Instance);
            FluentActions.Invoking(service.ProtectStorage).Should().Throw<DsControl.Core.Backup.BackupRecoveryRequiredException>();
            File.Exists(paths.RestoreMarkerPath).Should().BeTrue();
            File.Exists(paths.DatabasePath).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }
}
