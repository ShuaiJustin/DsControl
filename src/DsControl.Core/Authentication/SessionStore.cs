using System.Security.Cryptography;

namespace DsControl.Core.Authentication;

public sealed record SessionCreationResult(string Token, DateTimeOffset ExpiresAt)
{
    public override string ToString() =>
        $"{nameof(SessionCreationResult)} {{ Token = [REDACTED], ExpiresAt = {ExpiresAt} }}";
}

public sealed record SessionValidationResult(
    bool Succeeded,
    Guid? UserId,
    DateTimeOffset? ExpiresAt)
{
    public static SessionValidationResult Invalid { get; } = new(false, null, null);
}

public sealed class SessionStore
{
    public static readonly TimeSpan InactivityTimeout = TimeSpan.FromMinutes(30);
    public const int MaximumSessionsPerUser = 8;
    public const int MaximumTotalSessions = 256;

    private const int TokenSize = 32;
    private readonly object _sync = new();
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public SessionStore(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public SessionCreationResult Create(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("User ID cannot be empty.", nameof(userId));
        }

        while (true)
        {
            var tokenBytes = RandomNumberGenerator.GetBytes(TokenSize);
            byte[]? digest = null;
            try
            {
                var token = Convert.ToBase64String(tokenBytes);
                digest = SHA256.HashData(tokenBytes);
                var digestKey = Convert.ToHexString(digest);
                lock (_sync)
                {
                    if (_sessions.ContainsKey(digestKey))
                    {
                        continue;
                    }

                    var now = _timeProvider.GetUtcNow();
                    RemoveExpiredSessions(now);
                    EvictForUserCapacity(userId);
                    EvictForGlobalCapacity();
                    var expiresAt = now.Add(InactivityTimeout);
                    _sessions.Add(digestKey, new SessionEntry(userId, expiresAt));
                    return new SessionCreationResult(token, expiresAt);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(tokenBytes);
                if (digest is not null)
                {
                    CryptographicOperations.ZeroMemory(digest);
                }
            }
        }
    }

    public SessionValidationResult Validate(string? token) => Validate(token, renew: true);

    public SessionValidationResult Validate(string? token, bool renew)
    {
        if (!TryGetDigestKey(token, out var digestKey))
        {
            RemoveExpiredSessions();
            return SessionValidationResult.Invalid;
        }

        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            RemoveExpiredSessions(now);
            if (!_sessions.TryGetValue(digestKey, out var session))
            {
                return SessionValidationResult.Invalid;
            }

            if (!renew) return new SessionValidationResult(true, session.UserId, session.ExpiresAt);
            var renewedExpiry = now.Add(InactivityTimeout);
            _sessions[digestKey] = session with { ExpiresAt = renewedExpiry };
            return new SessionValidationResult(true, session.UserId, renewedExpiry);
        }
    }

    public void RevokeAll()
    {
        lock (_sync) _sessions.Clear();
    }

    public bool Revoke(string? token)
    {
        if (!TryGetDigestKey(token, out var digestKey))
        {
            RemoveExpiredSessions();
            return false;
        }

        lock (_sync)
        {
            RemoveExpiredSessions(_timeProvider.GetUtcNow());
            return _sessions.Remove(digestKey);
        }
    }

    private void RemoveExpiredSessions()
    {
        lock (_sync)
        {
            RemoveExpiredSessions(_timeProvider.GetUtcNow());
        }
    }

    private void RemoveExpiredSessions(DateTimeOffset now)
    {
        var expiredDigests = _sessions
            .Where(session => session.Value.ExpiresAt <= now)
            .Select(session => session.Key)
            .ToArray();
        foreach (var digestKey in expiredDigests)
        {
            _sessions.Remove(digestKey);
        }
    }

    private void EvictForUserCapacity(Guid userId)
    {
        while (_sessions.Count(session => session.Value.UserId == userId) >= MaximumSessionsPerUser)
        {
            RemoveOldestSession(session => session.Value.UserId == userId);
        }
    }

    private void EvictForGlobalCapacity()
    {
        while (_sessions.Count >= MaximumTotalSessions)
        {
            RemoveOldestSession(static _ => true);
        }
    }

    private void RemoveOldestSession(
        Func<KeyValuePair<string, SessionEntry>, bool> predicate)
    {
        var digestKey = _sessions
            .Where(predicate)
            .OrderBy(session => session.Value.ExpiresAt)
            .ThenBy(session => session.Key, StringComparer.Ordinal)
            .First()
            .Key;
        _sessions.Remove(digestKey);
    }

    private static bool TryGetDigestKey(string? token, out string digestKey)
    {
        digestKey = string.Empty;
        if (token is null || token.Length != 44)
        {
            return false;
        }

        byte[] tokenBytes;
        try
        {
            tokenBytes = Convert.FromBase64String(token);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[]? digest = null;
        try
        {
            if (tokenBytes.Length != TokenSize)
            {
                return false;
            }

            digest = SHA256.HashData(tokenBytes);
            digestKey = Convert.ToHexString(digest);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
            if (digest is not null)
            {
                CryptographicOperations.ZeroMemory(digest);
            }
        }
    }

    private sealed record SessionEntry(Guid UserId, DateTimeOffset ExpiresAt);
}
