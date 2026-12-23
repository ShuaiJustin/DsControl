using DsControl.Contracts;
using DsControl.Contracts.Rpc;

namespace DsControl.Desktop.Services;

public interface IRpcConnection : IAsyncDisposable
{
    IDsControlRpc Rpc { get; }

    Task Completion { get; }
}

public interface IRpcConnectionFactory
{
    Task<IRpcConnection> ConnectAsync(CancellationToken cancellationToken);
}

public sealed class DsControlRpcConnectionFactory : IRpcConnectionFactory
{
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly TimeSpan _timeout;

    public DsControlRpcConnectionFactory(
        string pipeName = "DsControl",
        TimeSpan? timeout = null)
    {
        DsControlRpcClient.ValidatePipeName(pipeName);
        _pipeName = pipeName;
        _timeout = timeout ?? DefaultConnectTimeout;
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
    }

    public async Task<IRpcConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        var client = await DsControlRpcClient.ConnectAsync(_pipeName, timeout.Token);
        return new DsControlRpcConnection(client);
    }

    private sealed class DsControlRpcConnection(DsControlRpcClient client) : IRpcConnection
    {
        public IDsControlRpc Rpc => client.Proxy;

        public Task Completion => client.Completion;

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
