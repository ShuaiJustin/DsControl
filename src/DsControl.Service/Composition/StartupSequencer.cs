using DsControl.Infrastructure.Persistence;
using DsControl.Service.Provisioning;

namespace DsControl.Service.Composition;

/// <summary>
/// Startup barrier shared by every background service. Establishing the security baseline
/// (data-directory ACL, bootstrap credential state) must complete before any component opens
/// the database or serves a client, otherwise a freshly installed service would briefly run
/// against unprotected storage. The initializer itself is idempotent; the barrier only fixes
/// the ordering between provisioning and the first database use.
/// </summary>
public interface IStartupSequencer
{
    /// <summary>
    /// Returns a task that completes once provisioning and database initialization have both
    /// finished (successfully or, for provisioning, after logging its own failure). The same
    /// task is handed to every caller so the work happens exactly once.
    /// </summary>
    Task WaitForStartupAsync(CancellationToken cancellationToken);
}

public sealed class StartupSequencer(
    IServiceProvisioner provisioner,
    IDatabaseInitializer databaseInitializer,
    CancellationToken startupToken = default) : IStartupSequencer
{
    private readonly Task _startup = RunAsync(provisioner, databaseInitializer, startupToken);

    public Task WaitForStartupAsync(CancellationToken cancellationToken) =>
        // The startup token, not the caller's token, governs the shared work; callers only
        // observe the result and may cancel their own wait.
        _startup.WaitAsync(cancellationToken);

    private static async Task RunAsync(
        IServiceProvisioner provisioner,
        IDatabaseInitializer databaseInitializer,
        CancellationToken startupToken)
    {
        provisioner.ProtectStorage();
        await databaseInitializer.InitializeAsync(startupToken);
        await provisioner.ProvisionAsync(startupToken);
    }
}
