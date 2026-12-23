namespace DsControl.Desktop.Services;

public sealed class SingleInstanceCoordinator : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activationEvent;
    private readonly object _sync = new();
    private RegisteredWaitHandle? _registeredWait;
    private Action? _activationRequested;
    private bool _disposed;

    public SingleInstanceCoordinator(string instanceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        var prefix = $"Local\\{instanceName}";
        _mutex = new Mutex(false, $"{prefix}.Mutex");
        try
        {
            IsPrimary = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            IsPrimary = true;
        }

        _activationEvent = new EventWaitHandle(
            false,
            EventResetMode.AutoReset,
            $"{prefix}.Activate");
    }

    public bool IsPrimary { get; }

    public void StartListening(Action activationRequested)
    {
        ArgumentNullException.ThrowIfNull(activationRequested);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsPrimary)
        {
            throw new InvalidOperationException("Only the primary instance can listen.");
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_registeredWait is not null)
            {
                throw new InvalidOperationException("Activation listening has already started.");
            }

            _activationRequested = activationRequested;
            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _activationEvent,
                static (state, _) => ((SingleInstanceCoordinator)state!).OnActivationRequested(),
                this,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
    }

    public void SignalPrimary()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _activationEvent.Set();
    }

    public void Dispose()
    {
        RegisteredWaitHandle? registeredWait;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            registeredWait = _registeredWait;
            _registeredWait = null;
            _activationRequested = null;
        }

        registeredWait?.Unregister(null);
        _activationEvent.Dispose();
        if (IsPrimary)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ownership may already have been abandoned during process shutdown.
            }
        }

        _mutex.Dispose();
    }

    private void OnActivationRequested()
    {
        Action? callback;
        lock (_sync)
        {
            callback = _disposed ? null : _activationRequested;
        }

        callback?.Invoke();
    }
}
