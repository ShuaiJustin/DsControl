using CommunityToolkit.Mvvm.ComponentModel;
using DsControl.Core.Authentication;

namespace DsControl.Desktop.ViewModels;

public sealed class SessionContext : ObservableObject
{
    private string? _token;
    private DateTimeOffset? _expiresAt;
    private CancellationTokenSource? _expiry;
    private int _pendingOperations;

    internal bool HasPendingOperations => Volatile.Read(ref _pendingOperations) != 0;

    public event EventHandler? Expired;

    public bool IsAuthenticated => !string.IsNullOrEmpty(_token)
        && (_expiresAt is null || DateTimeOffset.UtcNow < _expiresAt);

    public DateTimeOffset? ExpiresAt => _expiresAt;

    internal string? Token => IsAuthenticated ? _token : null;

    public void Set(string token, DateTimeOffset? expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _token = token;
        _expiresAt = expiresAt;
        ScheduleExpiry();
        OnPropertyChanged(nameof(IsAuthenticated));
        OnPropertyChanged(nameof(ExpiresAt));
    }

    public void Touch(TimeSpan inactivityTimeout)
    {
        if (!IsAuthenticated || inactivityTimeout <= TimeSpan.Zero)
        {
            return;
        }

        _expiresAt = DateTimeOffset.UtcNow.Add(inactivityTimeout);
        ScheduleExpiry();
        OnPropertyChanged(nameof(ExpiresAt));
    }

    internal async Task<T> InvokeAsync<T>(string token, Func<Task<T>> operation, bool renew = true)
    {
        EnsureCurrent(token);
        Interlocked.Increment(ref _pendingOperations);
        try
        {
            var result = await operation();
            EnsureCurrent(token);
            if (renew)
            {
                Touch(SessionStore.InactivityTimeout);
            }

            return result;
        }
        catch (StreamJsonRpc.RemoteInvocationException ex) when (ex.ErrorCode == 1001)
        {
            if (_token == token)
            {
                NotifyExpired();
            }

            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingOperations);
        }
    }

    internal Task InvokeAsync(string token, Func<Task> operation) =>
        InvokeAsync(token, async () =>
        {
            await operation();
            return true;
        });

    private void EnsureCurrent(string token)
    {
        if (token != Token)
        {
            if (token == _token)
            {
                NotifyExpired();
            }

            throw new OperationCanceledException("登录会话已失效。");
        }
    }

    private void ScheduleExpiry()
    {
        _expiry?.Cancel();
        _expiry?.Dispose();
        _expiry = null;
        if (_expiresAt is { } expiresAt)
        {
            _expiry = new CancellationTokenSource();
            _ = ExpireAsync(expiresAt, _expiry.Token);
        }
    }

    private async Task ExpireAsync(DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var remaining = expiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    NotifyExpired();
                    return;
                }

                await Task.Delay(remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public void NotifyExpired()
    {
        if (string.IsNullOrEmpty(_token))
        {
            return;
        }

        Clear();
        Expired?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        _token = null;
        _expiresAt = null;
        ScheduleExpiry();
        OnPropertyChanged(nameof(IsAuthenticated));
        OnPropertyChanged(nameof(ExpiresAt));
    }

    public override string ToString() =>
        $"{nameof(SessionContext)} {{ IsAuthenticated = {IsAuthenticated}, Token = [REDACTED], ExpiresAt = {ExpiresAt} }}";
}
