using DsControl.Service.Rpc;
using StreamJsonRpc;

namespace DsControl.Service.Composition;

// An exclusive restore closes admission first, then waits for all outstanding readers and writers.
// Admission and release are O(1), with a single waiter and no queue of deferred commands.
public sealed class MaintenanceGate
{
    private readonly object _sync = new();
    private TaskCompletionSource? _drained;
    private int _active;
    private volatile bool _recoveryRequired;

    internal void BlockForRecovery() => _recoveryRequired = true;

    public IDisposable Enter() => TryEnter() ?? throw Busy();

    public IDisposable? TryEnter()
    {
        lock (_sync)
        {
            if (_recoveryRequired || _drained is not null) return null;
            _active++;
            return new Lease(Leave);
        }
    }

    public async Task<IDisposable> EnterMaintenanceAsync(CancellationToken cancellationToken)
    {
        Task drained;
        lock (_sync)
        {
            if (_recoveryRequired || _drained is not null) throw Busy();
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active == 0) _drained.TrySetResult();
            drained = _drained.Task;
        }

        try
        {
            await drained.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new Lease(Resume);
        }
        catch
        {
            Resume();
            throw;
        }
    }

    private void Leave()
    {
        lock (_sync)
        {
            if (--_active == 0) _drained?.TrySetResult();
        }
    }

    private void Resume()
    {
        lock (_sync) _drained = null;
    }

    private LocalRpcException Busy() => _recoveryRequired
        ? new(RpcSafeErrors.DatabaseRecoveryRequired) { ErrorCode = RpcErrorCodes.DatabaseRecoveryRequired }
        : new(RpcSafeErrors.MaintenanceMode) { ErrorCode = RpcErrorCodes.MaintenanceMode };

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
