using System.Security.AccessControl;
using System.Security.Principal;
using DsControl.Core.Authentication;
using DsControl.Infrastructure.Backup;
using DsControl.Infrastructure.Persistence;
using DsControl.Infrastructure.Security;

namespace DsControl.Service.Provisioning;

/// <summary>
/// First-run preparation that must complete before any RPC client is served: the data directory
/// gets a restricted access control list and the one-time bootstrap credential is created or
/// revoked depending on whether an administrator already exists.
/// </summary>
public interface IServiceProvisioner
{
    void ProtectStorage();

    Task ProvisionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// True when the bootstrap credential is currently valid and its storage was verified to be
    /// readable only by privileged identities. <see cref="IBootstrapTokenStore.Matches"/> must
    /// only be consulted when this is true; otherwise a protection failure would silently
    /// re-open the first-administrator race this class exists to close.
    /// </summary>
    bool IsBootstrapAvailable { get; }
}

public sealed class ServiceProvisioner(
    ServicePaths paths,
    IUserStore userStore,
    IBootstrapTokenStore bootstrapTokens,
    ILogger<ServiceProvisioner> logger) : IServiceProvisioner
{
    private bool _storageSecured;

    public bool IsBootstrapAvailable { get; private set; }

    public void ProtectStorage()
    {
        IsBootstrapAvailable = false;

        _storageSecured = false;
        var tokenDirectory = Path.GetDirectoryName(bootstrapTokens.TokenPath);
        var separateTokenDirectory = !string.IsNullOrEmpty(tokenDirectory) &&
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(tokenDirectory))
                .Equals(paths.DatabaseDirectory, StringComparison.OrdinalIgnoreCase);
        var tokenSecured = !separateTokenDirectory || TryProtectDirectory(tokenDirectory!);

        // Credentials may be unavailable without preventing login. An unsecured database
        // or backup directory, however, must stop startup before the first SQLite open.
        if (!TryProtectDirectory(paths.DatabaseDirectory))
            throw new InvalidOperationException("The database directory could not be secured.");
        if (!TryProtectDirectory(SqliteBackupService.GetBackupDirectory(paths)))
            throw new InvalidOperationException("The backup directory could not be secured.");
        if (File.Exists(paths.RestoreMarkerPath))
        {
            logger.LogCritical("Database replacement was interrupted. Verify the live database and recovery point before restarting.");
            throw new DsControl.Core.Backup.BackupRecoveryRequiredException();
        }
        _storageSecured = tokenSecured;
    }

    public async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await userStore.AdministratorExistsAsync(cancellationToken))
            {
                // An administrator exists ⇒ nobody needs the bootstrap credential any more, and
                // leaving it behind would keep a readable bootstrap path on disk.
                bootstrapTokens.Delete();
                return;
            }

            if (!_storageSecured)
            {
                // Fail closed: without a verified directory ACL the credential file could be
                // readable by any local user, and accepting it would hand them the system.
                logger.LogError(
                    "Bootstrap is disabled because the data directory could not be secured. " +
                    "Run the service as LocalSystem or have an administrator repair the ACL on {Directory}.",
                    paths.DatabaseDirectory);
                return;
            }

            if (!await bootstrapTokens.EnsureTrustedAsync(cancellationToken))
            {
                // A credential that existed before this process ever secured the directory cannot
                // be trusted: an attacker with prior write access could have planted a known
                // value. Regenerating it under the now-restricted ACL restores the guarantee.
                logger.LogWarning(
                    "An untrusted bootstrap credential was found and replaced. " +
                    "If an operator was in the middle of first-time setup, they must relaunch the desktop client.");
            }

            IsBootstrapAvailable = true;
            logger.LogInformation(
                "Bootstrap credential provisioned; the first administrator can only be created by a caller that can read it.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Bootstrap being unavailable must not take the service down: login for existing
            // administrators has to keep working on a machine whose storage is misbehaving.
            logger.LogError(
                "Bootstrap credential provisioning failed; creating the first administrator may be impossible.");
        }
    }

    private bool TryProtectDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            // The directory must exist and be protected before the credential is written into it,
            // otherwise the file inherits the default ProgramData list and any local user can read it.
            var target = new DirectoryInfo(directory);
            if (target.Parent is null) return false;
            for (DirectoryInfo? ancestor = target; ancestor is not null; ancestor = ancestor.Parent)
                if (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            target.Create();
            target.Refresh();
            if ((target.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            ApplyRestrictedAccess(directory);
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or PrivilegeNotHeldException
            or InvalidOperationException
            or NotSupportedException)
        {
            logger.LogError(
                "Failed to restrict the data directory access control list; audit data and the bootstrap credential may be readable by standard users.");
            return false;
        }
    }

    private static void ApplyRestrictedAccess(string directory)
    {
        var owner = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The service identity is unavailable.");

        ApplyDirectoryAccess(directory, owner);
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*",
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            }))
        {
            if (entry is DirectoryInfo childDirectory)
            {
                ApplyDirectoryAccess(childDirectory.FullName, owner);
            }
            else
            {
                ApplyFileAccess(entry.FullName, owner);
            }
        }
    }

    private static void ApplyDirectoryAccess(string directory, SecurityIdentifier owner)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddRules(
            security.AddAccessRule,
            owner,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    private static void ApplyFileAccess(string file, SecurityIdentifier owner)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddRules(security.AddAccessRule, owner, InheritanceFlags.None);
        new FileInfo(file).SetAccessControl(security);
    }

    private static void AddRules(
        Action<FileSystemAccessRule> add,
        SecurityIdentifier owner,
        InheritanceFlags inheritance)
    {
        add(new FileSystemAccessRule(
            owner, FileSystemRights.FullControl, inheritance, PropagationFlags.None,
            AccessControlType.Allow));
        add(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inheritance, PropagationFlags.None,
            AccessControlType.Allow));
        add(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inheritance, PropagationFlags.None,
            AccessControlType.Allow));
    }
}
