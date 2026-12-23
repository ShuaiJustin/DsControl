using DsControl.Contracts;
using DsControl.Desktop.Services;

namespace DsControl.Desktop.Tests.Support;

internal sealed class RecordingRpcConnection(IDsControlRpc rpc) : IRpcConnection
{
    private readonly TaskCompletionSource _completion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    public IDsControlRpc Rpc { get; } = rpc;

    public Task Completion => _completion.Task;

    public bool IsDisposed { get; private set; }

    public void Disconnect() => _completion.TrySetResult();

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        _completion.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

internal sealed class RecordingRpcConnectionFactory : IRpcConnectionFactory
{
    private readonly Queue<Func<CancellationToken, Task<IRpcConnection>>> _attempts = new();

    public int ConnectCount { get; private set; }

    public void EnqueueConnection(IRpcConnection connection) =>
        _attempts.Enqueue(_ => Task.FromResult(connection));

    public void EnqueueFailure(Exception exception) =>
        _attempts.Enqueue(_ => Task.FromException<IRpcConnection>(exception));

    public void EnqueueAttempt(Func<CancellationToken, Task<IRpcConnection>> attempt) =>
        _attempts.Enqueue(attempt);

    public Task<IRpcConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        ConnectCount++;
        return _attempts.Dequeue()(cancellationToken);
    }
}
