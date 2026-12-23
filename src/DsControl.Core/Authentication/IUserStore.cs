namespace DsControl.Core.Authentication;

public sealed record AuthenticationUser(
    Guid Id,
    string NormalizedUsername,
    PasswordHash PasswordHash,
    int FailedAttempts,
    DateTimeOffset? LockoutUntil,
    bool Enabled,
    DateTimeOffset CreatedAt)
{
    public override string ToString() =>
        $"{nameof(AuthenticationUser)} {{ Id = {Id}, NormalizedUsername = {NormalizedUsername}, PasswordHash = [REDACTED], FailedAttempts = {FailedAttempts}, LockoutUntil = {LockoutUntil}, Enabled = {Enabled}, CreatedAt = {CreatedAt} }}";
}

public enum AuthenticationAttemptOutcome
{
    Unknown = 0,
    Succeeded = 1,
    Rejected = 2,
}

public interface IUserStore
{
    Task<bool> AdministratorExistsAsync(CancellationToken cancellationToken = default);

    Task<bool> TryCreateAdministratorAsync(
        AuthenticationUser user,
        CancellationToken cancellationToken = default);

    Task<AuthenticationUser?> FindByNormalizedUsernameAsync(
        string normalizedUsername,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rechecks the user and applies the complete authentication state transition atomically.
    /// Persistent implementations must use one transaction or a compare-and-swap retry.
    /// </summary>
    Task<AuthenticationAttemptOutcome> ApplyAuthenticationAttemptAsync(
        Guid userId,
        bool passwordVerified,
        DateTimeOffset attemptedAt,
        int maxFailedAttempts,
        TimeSpan lockoutDuration,
        CancellationToken cancellationToken = default);
}
