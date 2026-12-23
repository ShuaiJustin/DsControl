using System.Security.Cryptography;

namespace DsControl.Core.Authentication;

public enum AuthenticationError
{
    Unknown = 0,
    None = 1,
    InvalidCredentials = 2,
    InvalidInput = 3,
    AdministratorAlreadyExists = 4,
    SecurityUnavailable = 5,
}

public sealed record BootstrapAdministratorResult(
    bool Succeeded,
    Guid? UserId,
    AuthenticationError Error);

public sealed record AuthenticationResult(
    bool Succeeded,
    Guid? UserId,
    AuthenticationError Error)
{
    public static AuthenticationResult InvalidCredentials { get; } =
        new(false, null, AuthenticationError.InvalidCredentials);

    public static AuthenticationResult SecurityUnavailable { get; } =
        new(false, null, AuthenticationError.SecurityUnavailable);
}

public sealed class AuthenticationService
{
    public const int MaximumUsernameLength = 64;
    public const int MaximumPasswordLength = Pbkdf2PasswordHasher.MaximumPasswordLength;

    private const int MaximumFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(10);
    private static readonly PasswordHash DummyPasswordHash = new(
        Enumerable.Range(33, Pbkdf2PasswordHasher.SaltSize).Select(value => (byte)value).ToArray(),
        Enumerable.Range(1, Pbkdf2PasswordHasher.OutputSize).Select(value => (byte)value).ToArray());

    private readonly IUserStore _userStore;
    private readonly IPasswordHasher _passwordHasher;
    private readonly TimeProvider _timeProvider;

    public AuthenticationService(
        IUserStore userStore,
        IPasswordHasher passwordHasher,
        TimeProvider timeProvider)
    {
        _userStore = userStore ?? throw new ArgumentNullException(nameof(userStore));
        _passwordHasher = passwordHasher ?? throw new ArgumentNullException(nameof(passwordHasher));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task<BootstrapAdministratorResult> BootstrapAdministratorAsync(
        string? username,
        string? password,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedUsername = NormalizeUsername(username);
        if (!IsValidUsername(normalizedUsername) || !IsValidPassword(password))
        {
            return new BootstrapAdministratorResult(false, null, AuthenticationError.InvalidInput);
        }

        PasswordHash passwordHash;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            passwordHash = _passwordHasher.Hash(password!);
        }
        catch (ArgumentException)
        {
            return new BootstrapAdministratorResult(false, null, AuthenticationError.InvalidInput);
        }
        catch (CryptographicException)
        {
            return new BootstrapAdministratorResult(
                false,
                null,
                AuthenticationError.SecurityUnavailable);
        }

        var user = new AuthenticationUser(
            Guid.NewGuid(),
            normalizedUsername!,
            passwordHash,
            0,
            null,
            true,
            _timeProvider.GetUtcNow());
        var created = await _userStore.TryCreateAdministratorAsync(user, cancellationToken);
        return created
            ? new BootstrapAdministratorResult(true, user.Id, AuthenticationError.None)
            : new BootstrapAdministratorResult(
                false,
                null,
                AuthenticationError.AdministratorAlreadyExists);
    }

    public async Task<AuthenticationResult> LoginAsync(
        string? username,
        string? password,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedUsername = NormalizeUsername(username);
        if (!IsValidUsername(normalizedUsername) || !IsValidPassword(password))
        {
            if (IsPasswordSafeToHash(password))
            {
                var verification = VerifyPassword(
                    password!,
                    DummyPasswordHash,
                    cancellationToken);
                if (verification == PasswordVerificationOutcome.SecurityUnavailable)
                {
                    return AuthenticationResult.SecurityUnavailable;
                }
            }

            return AuthenticationResult.InvalidCredentials;
        }

        var user = await _userStore.FindByNormalizedUsernameAsync(
            normalizedUsername!,
            cancellationToken);
        if (user is null)
        {
            return FailureAfterDummyVerification(password!, cancellationToken);
        }

        var observedAt = _timeProvider.GetUtcNow();
        if (!user.Enabled || user.LockoutUntil > observedAt)
        {
            return FailureAfterDummyVerification(password!, cancellationToken);
        }

        var passwordVerification = VerifyPassword(
            password!,
            user.PasswordHash,
            cancellationToken);
        if (passwordVerification == PasswordVerificationOutcome.SecurityUnavailable)
        {
            return AuthenticationResult.SecurityUnavailable;
        }

        var attempt = await _userStore.ApplyAuthenticationAttemptAsync(
            user.Id,
            passwordVerification == PasswordVerificationOutcome.Verified,
            _timeProvider.GetUtcNow(),
            MaximumFailedAttempts,
            LockoutDuration,
            cancellationToken);
        return attempt == AuthenticationAttemptOutcome.Succeeded
            ? new AuthenticationResult(true, user.Id, AuthenticationError.None)
            : AuthenticationResult.InvalidCredentials;
    }

    private AuthenticationResult FailureAfterDummyVerification(
        string password,
        CancellationToken cancellationToken)
    {
        var verification = VerifyPassword(password, DummyPasswordHash, cancellationToken);
        return verification == PasswordVerificationOutcome.SecurityUnavailable
            ? AuthenticationResult.SecurityUnavailable
            : AuthenticationResult.InvalidCredentials;
    }

    private PasswordVerificationOutcome VerifyPassword(
        string password,
        PasswordHash passwordHash,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return _passwordHasher.Verify(password, passwordHash)
                ? PasswordVerificationOutcome.Verified
                : PasswordVerificationOutcome.Rejected;
        }
        catch (ArgumentException)
        {
            return PasswordVerificationOutcome.Rejected;
        }
        catch (CryptographicException)
        {
            return PasswordVerificationOutcome.SecurityUnavailable;
        }
    }

    public static string? NormalizeUsername(string? username) =>
        username?.Trim().ToUpperInvariant();

    private static bool IsValidUsername(string? normalizedUsername) =>
        !string.IsNullOrEmpty(normalizedUsername) && normalizedUsername.Length <= MaximumUsernameLength;

    private static bool IsValidPassword(string? password) =>
        !string.IsNullOrWhiteSpace(password) && password.Length <= MaximumPasswordLength;

    private static bool IsPasswordSafeToHash(string? password) =>
        password is not null && password.Length <= MaximumPasswordLength;

    private enum PasswordVerificationOutcome
    {
        Rejected = 0,
        Verified = 1,
        SecurityUnavailable = 2,
    }
}
