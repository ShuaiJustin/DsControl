using System.Security.Cryptography;
using System.Text;
using DsControl.Core.Authentication;
using DsControl.TestSupport.Time;

namespace DsControl.TestSupport.Authentication;

public sealed class InMemoryUserStore : IUserStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, AuthenticationUser> _users = new(StringComparer.Ordinal);
    private TaskCompletionSource _readGate = CreateGate();
    private readonly int _synchronizedReadBatchSize;
    private int _synchronizedReadBatchesRemaining;
    private int _synchronizedReadsRemaining;
    private readonly TaskCompletionSource _bootstrapGate = CreateGate();
    private int _synchronizedBootstrapsRemaining;

    public InMemoryUserStore(
        int synchronizedReadCount = 0,
        int synchronizedReadBatchCount = 1,
        int synchronizedBootstrapCount = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(synchronizedReadCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(synchronizedReadBatchCount, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(synchronizedBootstrapCount);
        _synchronizedReadBatchSize = synchronizedReadCount;
        _synchronizedReadBatchesRemaining = synchronizedReadCount == 0
            ? 0
            : synchronizedReadBatchCount;
        _synchronizedReadsRemaining = synchronizedReadCount;
        if (synchronizedReadCount == 0)
        {
            _readGate.SetResult();
        }

        _synchronizedBootstrapsRemaining = synchronizedBootstrapCount;
        if (synchronizedBootstrapCount == 0)
        {
            _bootstrapGate.SetResult();
        }
    }

    public async Task<bool> TryCreateAdministratorAsync(
        AuthenticationUser user,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        cancellationToken.ThrowIfCancellationRequested();

        Task bootstrapGateTask;
        lock (_sync)
        {
            bootstrapGateTask = _bootstrapGate.Task;
            if (_synchronizedBootstrapsRemaining > 0 &&
                --_synchronizedBootstrapsRemaining == 0)
            {
                _bootstrapGate.SetResult();
            }
        }

        await bootstrapGateTask.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (_users.Count != 0 || _users.ContainsKey(user.NormalizedUsername))
            {
                return false;
            }

            _users.Add(user.NormalizedUsername, Clone(user));
            return true;
        }
    }

    public Task<bool> AdministratorExistsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_users.Count != 0);
        }
    }

    public async Task<AuthenticationUser?> FindByNormalizedUsernameAsync(
        string normalizedUsername,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(normalizedUsername);
        cancellationToken.ThrowIfCancellationRequested();

        AuthenticationUser? result;
        Task readGateTask;
        lock (_sync)
        {
            result = _users.TryGetValue(normalizedUsername, out var user) ? Clone(user) : null;
            readGateTask = _readGate.Task;
            if (_synchronizedReadBatchesRemaining > 0 &&
                --_synchronizedReadsRemaining == 0)
            {
                _readGate.SetResult();
                _synchronizedReadBatchesRemaining--;
                if (_synchronizedReadBatchesRemaining > 0)
                {
                    _readGate = CreateGate();
                    _synchronizedReadsRemaining = _synchronizedReadBatchSize;
                }
            }
        }

        await readGateTask.WaitAsync(cancellationToken);
        return result;
    }

    public Task<AuthenticationAttemptOutcome> ApplyAuthenticationAttemptAsync(
        Guid userId,
        bool passwordVerified,
        DateTimeOffset attemptedAt,
        int maxFailedAttempts,
        TimeSpan lockoutDuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxFailedAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFailedAttempts));
        }

        if (lockoutDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lockoutDuration));
        }

        lock (_sync)
        {
            var pair = _users.SingleOrDefault(candidate => candidate.Value.Id == userId);
            if (pair.Value is null)
            {
                return Task.FromResult(AuthenticationAttemptOutcome.Rejected);
            }

            var user = pair.Value;
            if (!user.Enabled || user.LockoutUntil > attemptedAt)
            {
                return Task.FromResult(AuthenticationAttemptOutcome.Rejected);
            }

            if (passwordVerified)
            {
                _users[pair.Key] = Clone(user with
                {
                    FailedAttempts = 0,
                    LockoutUntil = null,
                });
                return Task.FromResult(AuthenticationAttemptOutcome.Succeeded);
            }

            var currentFailures = user.LockoutUntil is not null
                ? 0
                : Math.Clamp(user.FailedAttempts, 0, maxFailedAttempts - 1);
            var failedAttempts = currentFailures + 1;
            var lockoutUntil = failedAttempts == maxFailedAttempts
                ? attemptedAt.Add(lockoutDuration)
                : (DateTimeOffset?)null;
            _users[pair.Key] = Clone(user with
            {
                FailedAttempts = failedAttempts,
                LockoutUntil = lockoutUntil,
            });
            return Task.FromResult(AuthenticationAttemptOutcome.Rejected);
        }
    }

    public AuthenticationUser GetRequiredUser(string normalizedUsername)
    {
        lock (_sync)
        {
            return _users.TryGetValue(normalizedUsername, out var user)
                ? Clone(user)
                : throw new InvalidOperationException("The user does not exist.");
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _users.Count;
            }
        }
    }

    public void SetEnabled(string normalizedUsername, bool enabled)
    {
        lock (_sync)
        {
            if (!_users.TryGetValue(normalizedUsername, out var user))
            {
                throw new InvalidOperationException("The user does not exist.");
            }

            _users[normalizedUsername] = Clone(user with { Enabled = enabled });
        }
    }

    private static AuthenticationUser Clone(AuthenticationUser user) =>
        user with
        {
            PasswordHash = new PasswordHash(user.PasswordHash.Salt, user.PasswordHash.Hash),
        };

    private static TaskCompletionSource CreateGate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class FastPasswordHasher : IPasswordHasher
{
    public PasswordHash Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(Pbkdf2PasswordHasher.SaltSize);
        return new PasswordHash(salt, Derive(password, salt));
    }

    public bool Verify(string password, PasswordHash passwordHash)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(passwordHash);
        var salt = passwordHash.Salt;
        var expected = passwordHash.Hash;
        if (salt.Length != Pbkdf2PasswordHasher.SaltSize ||
            expected.Length != Pbkdf2PasswordHasher.OutputSize)
        {
            return false;
        }

        var actual = Derive(password, salt);
        try
        {
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    private static byte[] Derive(string password, byte[] salt)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return HMACSHA256.HashData(salt, passwordBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}

public sealed class CountingPasswordHasher(IPasswordHasher inner) : IPasswordHasher
{
    private readonly object _sync = new();
    private int _hashCallCount;
    private int _verifyCallCount;
    private PasswordHash? _lastVerifiedHash;

    public int HashCallCount => Volatile.Read(ref _hashCallCount);

    public int VerifyCallCount => Volatile.Read(ref _verifyCallCount);

    public PasswordHash? LastVerifiedHash
    {
        get
        {
            lock (_sync)
            {
                return _lastVerifiedHash;
            }
        }
    }

    public PasswordHash Hash(string password)
    {
        Interlocked.Increment(ref _hashCallCount);
        return inner.Hash(password);
    }

    public bool Verify(string password, PasswordHash passwordHash)
    {
        Interlocked.Increment(ref _verifyCallCount);
        lock (_sync)
        {
            _lastVerifiedHash = new PasswordHash(passwordHash.Salt, passwordHash.Hash);
        }

        return inner.Verify(password, passwordHash);
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _hashCallCount, 0);
        Interlocked.Exchange(ref _verifyCallCount, 0);
        lock (_sync)
        {
            _lastVerifiedHash = null;
        }
    }
}

public sealed class FaultInjectingPasswordHasher(IPasswordHasher inner) : IPasswordHasher
{
    public bool ThrowOnHash { get; set; }

    public bool ThrowOnVerify { get; set; }

    public PasswordHash Hash(string password) =>
        ThrowOnHash
            ? throw new CryptographicException("Injected password hashing failure.")
            : inner.Hash(password);

    public bool Verify(string password, PasswordHash passwordHash) =>
        ThrowOnVerify
            ? throw new CryptographicException("Injected password verification failure.")
            : inner.Verify(password, passwordHash);
}

public sealed record AuthenticationTestContext(
    AuthenticationService Service,
    InMemoryUserStore Users,
    IPasswordHasher PasswordHasher,
    FakeTimeProvider TimeProvider);

public static class AuthenticationTestFactory
{
    public static readonly DateTimeOffset DefaultNow =
        new(2026, 7, 15, 4, 0, 0, TimeSpan.Zero);

    public static AuthenticationTestContext Create(
        DateTimeOffset? now = null,
        IPasswordHasher? passwordHasher = null,
        int synchronizedReadCount = 0,
        int synchronizedReadBatchCount = 1,
        int synchronizedBootstrapCount = 0)
    {
        var users = new InMemoryUserStore(
            synchronizedReadCount,
            synchronizedReadBatchCount,
            synchronizedBootstrapCount);
        passwordHasher ??= new FastPasswordHasher();
        var timeProvider = new FakeTimeProvider(now ?? DefaultNow);
        var service = new AuthenticationService(users, passwordHasher, timeProvider);
        return new AuthenticationTestContext(service, users, passwordHasher, timeProvider);
    }

    public static async Task<AuthenticationTestContext> CreateWithAdministratorAsync(
        string username = "administrator",
        string password = "correct-password",
        DateTimeOffset? now = null,
        IPasswordHasher? passwordHasher = null)
    {
        var context = Create(now, passwordHasher);
        var result = await context.Service.BootstrapAdministratorAsync(username, password);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Test administrator bootstrap failed.");
        }

        return context;
    }
}
