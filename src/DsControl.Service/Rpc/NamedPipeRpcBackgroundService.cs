using System.Collections.Concurrent;
using System.IO.Pipes;
using DsControl.Contracts;
using DsControl.Contracts.Rpc;
using DsControl.Service.Composition;
using DsControl.Service.Provisioning;
using Microsoft.Extensions.Options;
using StreamJsonRpc;

namespace DsControl.Service.Rpc;

public sealed class NamedPipeRpcOptions
{
    public const string SectionName = "Rpc";
    public const string DefaultPipeName = "DsControl";

    public string PipeName { get; set; } = DefaultPipeName;
}

public sealed class NamedPipeRpcBackgroundService : BackgroundService
{
    private readonly IDsControlRpc _target;
    private readonly IStartupSequencer _startup;
    private readonly INamedPipeServerFactory _serverFactory;
    private readonly ILogger<NamedPipeRpcBackgroundService> _logger;
    private readonly string _pipeName;
    private readonly ConcurrentDictionary<int, NamedPipeServerStream> _activeStreams = new();
    private readonly ConcurrentDictionary<int, Task> _activeTasks = new();
    private readonly object _acceptSync = new();
    private NamedPipeServerStream? _acceptingStream;
    private int _connectionId;

    internal int ActiveStreamCount => _activeStreams.Count;

    internal int ActiveTaskCount => _activeTasks.Count;

    internal bool IsAccepting
    {
        get
        {
            lock (_acceptSync)
            {
                return _acceptingStream is not null;
            }
        }
    }

    public NamedPipeRpcBackgroundService(
        IDsControlRpc target,
        IStartupSequencer startup,
        INamedPipeServerFactory serverFactory,
        IOptions<NamedPipeRpcOptions> options,
        ILogger<NamedPipeRpcBackgroundService> logger)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _startup = startup ?? throw new ArgumentNullException(nameof(startup));
        _serverFactory = serverFactory ?? throw new ArgumentNullException(nameof(serverFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pipeName = options?.Value.PipeName
            ?? throw new ArgumentNullException(nameof(options));
        DsControlRpcClient.ValidatePipeName(_pipeName);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The shared startup barrier provisions security (directory ACL, bootstrap credential)
        // before the first client can connect or the database is opened.
        await _startup.WaitForStartupAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream stream = _serverFactory.Create(_pipeName);
            lock (_acceptSync)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    stream.Dispose();
                    break;
                }

                _acceptingStream = stream;
            }

            try
            {
                await stream.WaitForConnectionAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                stream.Dispose();
                break;
            }
            catch (IOException) when (stoppingToken.IsCancellationRequested)
            {
                stream.Dispose();
                break;
            }
            catch (IOException)
            {
                stream.Dispose();
                _logger.LogWarning(
                    "A named-pipe client disconnected while its connection was being accepted.");
                continue;
            }
            finally
            {
                lock (_acceptSync)
                {
                    if (ReferenceEquals(_acceptingStream, stream))
                    {
                        _acceptingStream = null;
                    }
                }
            }

            var id = Interlocked.Increment(ref _connectionId);
            _activeStreams[id] = stream;
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var task = RunConnectionAsync(id, stream, start.Task);
            _activeTasks[id] = task;
            start.SetResult();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_acceptSync)
        {
            _acceptingStream?.Dispose();
            _acceptingStream = null;
        }

        foreach (var stream in _activeStreams.Values)
        {
            stream.Dispose();
        }

        await base.StopAsync(cancellationToken);
        foreach (var stream in _activeStreams.Values)
        {
            stream.Dispose();
        }

        var tasks = _activeTasks.Values.ToArray();
        if (tasks.Length != 0)
        {
            await Task.WhenAll(tasks).WaitAsync(cancellationToken);
        }
    }

    private async Task RunConnectionAsync(
        int id,
        NamedPipeServerStream stream,
        Task start)
    {
        try
        {
            await start;
            using var rpc = new JsonRpc(DsControlRpcProtocol.CreateMessageHandler(stream));
            rpc.CancelLocallyInvokedMethodsWhenConnectionIsClosed = true;
            rpc.AddLocalRpcTarget<IDsControlRpc>(_target, options: null);
            rpc.StartListening();
            await rpc.Completion;
        }
        catch (ConnectionLostException)
        {
            // A disconnected local client is a normal connection boundary.
        }
        catch (ObjectDisposedException)
        {
            // Service shutdown disposes active streams to unblock pending reads.
        }
        catch (Exception)
        {
            _logger.LogWarning("A named-pipe RPC connection ended unexpectedly.");
        }
        finally
        {
            _activeStreams.TryRemove(id, out _);
            _activeTasks.TryRemove(id, out _);
            stream.Dispose();
        }
    }
}
