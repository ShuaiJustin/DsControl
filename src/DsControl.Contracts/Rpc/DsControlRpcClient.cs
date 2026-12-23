using System.IO.Pipes;
using StreamJsonRpc;

namespace DsControl.Contracts.Rpc;

public sealed class DsControlRpcClient : IAsyncDisposable
{
    public const int MaximumPipeNameLength = 128;

    private readonly NamedPipeClientStream _stream;
    private readonly JsonRpc _rpc;
    private int _disposed;

    private DsControlRpcClient(
        NamedPipeClientStream stream,
        JsonRpc rpc,
        IDsControlRpc proxy)
    {
        _stream = stream;
        _rpc = rpc;
        Proxy = proxy;
    }

    public IDsControlRpc Proxy { get; }

    public Task Completion => _rpc.Completion;

    public static async Task<DsControlRpcClient> ConnectAsync(
        string pipeName,
        CancellationToken cancellationToken = default)
    {
        ValidatePipeName(pipeName);
        var stream = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        JsonRpc? rpc = null;
        try
        {
            await stream.ConnectAsync(cancellationToken);
            rpc = new JsonRpc(DsControlRpcProtocol.CreateMessageHandler(stream));
            var proxy = rpc.Attach<IDsControlRpc>();
            rpc.StartListening();
            return new DsControlRpcClient(stream, rpc, proxy);
        }
        catch
        {
            rpc?.Dispose();
            await stream.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _rpc.Dispose();
            _stream.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    public static void ValidatePipeName(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        if (pipeName.Length > MaximumPipeNameLength
            || pipeName.Any(char.IsControl)
            || pipeName.Contains('\\')
            || pipeName.Contains('/'))
        {
            throw new ArgumentException("Pipe name is invalid.", nameof(pipeName));
        }
    }
}
