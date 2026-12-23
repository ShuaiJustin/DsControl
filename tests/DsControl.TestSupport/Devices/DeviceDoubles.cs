using System.Collections.Concurrent;
using DsControl.Core.Auditing;
using DsControl.Core.Devices;
using DsControl.Core.Security;

namespace DsControl.TestSupport.Devices;

public sealed class DeviceStoreDouble : IDeviceStore
{
    private readonly ConcurrentDictionary<Guid, DeviceConfiguration> _devices = new();
    private int _findCount;
    private int _upsertCount;

    public int FindCount => Volatile.Read(ref _findCount);

    public int UpsertCount => Volatile.Read(ref _upsertCount);

    public IReadOnlyCollection<DeviceConfiguration> Devices => _devices.Values.ToArray();

    public Exception? FindException { get; set; }

    public Exception? FindVisibleException { get; set; }

    public Func<Guid, CancellationToken, Task<DeviceConfiguration?>>? FindHandler { get; set; }

    public Exception? UpsertException { get; set; }

    public Func<DeviceConfiguration, CancellationToken, Task>? UpsertHandler { get; set; }

    public void Seed(DeviceConfiguration device) => _devices[device.Id] = device;

    public DeviceConfiguration? Get(Guid id) => _devices.GetValueOrDefault(id);

    public Task<DeviceConfiguration?> FindVisibleAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FindVisibleException is not null)
        {
            throw FindVisibleException;
        }

        return Task.FromResult(_devices.Values.Where(device => device.Enabled).SingleOrDefault());
    }

    public Task<DeviceConfiguration?> FindByIdAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _findCount);
        cancellationToken.ThrowIfCancellationRequested();
        if (FindException is not null)
        {
            throw FindException;
        }

        if (FindHandler is not null)
        {
            return FindHandler(id, cancellationToken);
        }

        return Task.FromResult(_devices.GetValueOrDefault(id));
    }

    public Task UpsertAsync(
        DeviceConfiguration device,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _upsertCount);
        cancellationToken.ThrowIfCancellationRequested();
        if (UpsertException is not null)
        {
            throw UpsertException;
        }

        if (UpsertHandler is not null)
        {
            return UpsertHandler(device, cancellationToken);
        }

        _devices[device.Id] = device;
        return Task.CompletedTask;
    }
}

public sealed class DeviceCredentialStoreDouble : IDeviceCredentialStore
{
    private readonly ConcurrentDictionary<string, string> _passwords =
        new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _deletedTargets = new();
    private readonly ConcurrentQueue<bool> _writeCancellationStates = new();
    private readonly ConcurrentQueue<bool> _writeCanBeCanceledStates = new();
    private readonly ConcurrentQueue<bool> _deleteCancellationStates = new();
    private readonly ConcurrentQueue<bool> _deleteCanBeCanceledStates = new();
    private readonly ConcurrentDictionary<int, CredentialOperationLatch> _writeLatches = new();
    private readonly ConcurrentDictionary<int, CredentialOperationLatch> _deleteLatches = new();
    private int _deleteCount;
    private int _readCount;
    private int _writeCount;

    public int DeleteCount => Volatile.Read(ref _deleteCount);

    public int ReadCount => Volatile.Read(ref _readCount);

    public int WriteCount => Volatile.Read(ref _writeCount);

    public Exception? ReadException { get; set; }

    public Action? ReadObserver { get; set; }

    public Exception? WriteException { get; set; }

    public int? WriteExceptionOnCall { get; set; }

    public Exception? DeleteException { get; set; }

    public IReadOnlyCollection<string> WrittenTargets => _passwords.Keys.ToArray();

    public IReadOnlyCollection<string> DeletedTargets => _deletedTargets.ToArray();

    public IReadOnlyCollection<bool> WriteCancellationStates =>
        _writeCancellationStates.ToArray();

    public IReadOnlyCollection<bool> WriteCanBeCanceledStates =>
        _writeCanBeCanceledStates.ToArray();

    public IReadOnlyCollection<bool> DeleteCancellationStates =>
        _deleteCancellationStates.ToArray();

    public IReadOnlyCollection<bool> DeleteCanBeCanceledStates =>
        _deleteCanBeCanceledStates.ToArray();

    public void Seed(string target, string password) => _passwords[target] = password;

    public string? GetPassword(string target) => _passwords.GetValueOrDefault(target);

    public CredentialOperationLatch SetWriteLatch(
        int callNumber,
        bool honorCancellation = true) =>
        SetLatch(_writeLatches, callNumber, honorCancellation);

    public CredentialOperationLatch SetDeleteLatch(
        int callNumber,
        bool honorCancellation = true) =>
        SetLatch(_deleteLatches, callNumber, honorCancellation);

    public Task WriteAsync(
        string target,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        var callNumber = Interlocked.Increment(ref _writeCount);
        _writeLatches.TryGetValue(callNumber, out var latch);
        _writeCancellationStates.Enqueue(cancellationToken.IsCancellationRequested);
        _writeCanBeCanceledStates.Enqueue(cancellationToken.CanBeCanceled);
        var operation = WriteCoreAsync(
            target,
            password,
            callNumber,
            latch,
            cancellationToken);
        latch?.TrackCompletion(operation);
        return operation;
    }

    private async Task WriteCoreAsync(
        string target,
        string password,
        int callNumber,
        CredentialOperationLatch? latch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (latch is not null)
        {
            await latch.WaitAsync(cancellationToken);
        }

        if (WriteException is not null
            && (WriteExceptionOnCall is null || WriteExceptionOnCall == callNumber))
        {
            throw WriteException;
        }

        _passwords[target] = password;
    }

    public Task<string?> ReadPasswordAsync(
        string target,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _readCount);
        cancellationToken.ThrowIfCancellationRequested();
        ReadObserver?.Invoke();
        if (ReadException is not null)
        {
            throw ReadException;
        }

        return Task.FromResult(_passwords.GetValueOrDefault(target));
    }

    public Task DeleteAsync(string target, CancellationToken cancellationToken)
    {
        var callNumber = Interlocked.Increment(ref _deleteCount);
        _deleteLatches.TryGetValue(callNumber, out var latch);
        _deletedTargets.Enqueue(target);
        _deleteCancellationStates.Enqueue(cancellationToken.IsCancellationRequested);
        _deleteCanBeCanceledStates.Enqueue(cancellationToken.CanBeCanceled);
        var operation = DeleteCoreAsync(target, latch, cancellationToken);
        latch?.TrackCompletion(operation);
        return operation;
    }

    private async Task DeleteCoreAsync(
        string target,
        CredentialOperationLatch? latch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (latch is not null)
        {
            await latch.WaitAsync(cancellationToken);
        }

        if (DeleteException is not null)
        {
            throw DeleteException;
        }

        _passwords.TryRemove(target, out _);
    }

    private static CredentialOperationLatch SetLatch(
        ConcurrentDictionary<int, CredentialOperationLatch> latches,
        int callNumber,
        bool honorCancellation)
    {
        if (callNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(callNumber));
        }

        var latch = new CredentialOperationLatch(honorCancellation);
        if (!latches.TryAdd(callNumber, latch))
        {
            throw new InvalidOperationException("A latch is already configured for this call.");
        }

        return latch;
    }
}

public sealed class CredentialOperationLatch
{
    private readonly bool _honorCancellation;
    private readonly TaskCompletionSource _entered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CredentialOperationLatch(bool honorCancellation)
    {
        _honorCancellation = honorCancellation;
    }

    public Task WaitUntilEnteredAsync(CancellationToken cancellationToken) =>
        _entered.Task.WaitAsync(cancellationToken);

    public Task WaitUntilCompletedAsync(CancellationToken cancellationToken) =>
        _completed.Task.WaitAsync(cancellationToken);

    public void Release() => _released.TrySetResult();

    internal void TrackCompletion(Task operation) =>
        _ = operation.ContinueWith(
            _ => _completed.TrySetResult(),
            TaskContinuationOptions.ExecuteSynchronously);

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _entered.TrySetResult();
        if (_honorCancellation)
        {
            await _released.Task.WaitAsync(cancellationToken);
            return;
        }

        await _released.Task;
    }
}

public sealed class AuditLogDouble : IAuditLog
{
    private readonly ConcurrentQueue<AuditLogEntry> _entries = new();
    private readonly ConcurrentQueue<bool> _cancellationStates = new();
    private readonly ConcurrentQueue<bool> _canBeCanceledStates = new();
    private readonly ConcurrentQueue<AuditAppendLatch> _appendLatches = new();
    private int _appendCount;

    public int AppendCount => Volatile.Read(ref _appendCount);

    public IReadOnlyCollection<AuditLogEntry> Entries => _entries.ToArray();

    public IReadOnlyCollection<bool> AppendCancellationStates =>
        _cancellationStates.ToArray();

    public IReadOnlyCollection<bool> AppendCanBeCanceledStates =>
        _canBeCanceledStates.ToArray();

    public Exception? AppendException { get; set; }

    public AuditAppendLatch EnqueueAppendLatch(bool honorCancellation = true)
    {
        var latch = new AuditAppendLatch(honorCancellation);
        _appendLatches.Enqueue(latch);
        return latch;
    }

    public async Task AppendAsync(AuditLogEntry entry, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _appendCount);
        _entries.Enqueue(entry);
        _cancellationStates.Enqueue(cancellationToken.IsCancellationRequested);
        _canBeCanceledStates.Enqueue(cancellationToken.CanBeCanceled);
        _appendLatches.TryDequeue(out var latch);
        try
        {
            if (latch is not null)
            {
                await latch.WaitAsync(cancellationToken);
            }

            if (AppendException is not null)
            {
                throw AppendException;
            }
        }
        finally
        {
            latch?.SignalCompleted();
        }
    }
}

public sealed class AuditAppendLatch
{
    private readonly bool _honorCancellation;
    private readonly TaskCompletionSource _entered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal AuditAppendLatch(bool honorCancellation)
    {
        _honorCancellation = honorCancellation;
    }

    public Task WaitUntilEnteredAsync(CancellationToken cancellationToken) =>
        _entered.Task.WaitAsync(cancellationToken);

    public Task WaitUntilCompletedAsync(CancellationToken cancellationToken) =>
        _completed.Task.WaitAsync(cancellationToken);

    public void Release() => _released.TrySetResult();

    internal void SignalCompleted() => _completed.TrySetResult();

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _entered.TrySetResult();
        if (_honorCancellation)
        {
            await _released.Task.WaitAsync(cancellationToken);
            return;
        }

        await _released.Task;
    }
}

public sealed class GatewayExecutionLatch
{
    private readonly TaskCompletionSource _entered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitUntilEnteredAsync() => _entered.Task;

    public void Release() => _released.TrySetResult();

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _entered.TrySetResult();
        await _released.Task.WaitAsync(cancellationToken);
    }
}

public sealed class HikvisionGatewayDouble : IHikvisionGateway
{
    private readonly ConcurrentQueue<GatewayExecutionLatch> _executeLatches = new();
    private readonly ConcurrentQueue<(Guid DeviceId, int DoorNumber, DoorCommand Command)>
        _executeCalls = new();
    private int _executeCount;
    private int _getStatusCount;
    private int _observeCount;
    private int _probeCount;

    public int ExecuteCount => Volatile.Read(ref _executeCount);

    public int GetStatusCount => Volatile.Read(ref _getStatusCount);

    public int ObserveCount => Volatile.Read(ref _observeCount);

    public int ProbeCount => Volatile.Read(ref _probeCount);

    public IReadOnlyCollection<(Guid DeviceId, int DoorNumber, DoorCommand Command)> ExecuteCalls =>
        _executeCalls.ToArray();

    public Func<DeviceEndpoint, CancellationToken, Task<string>> ObserveHandler { get; set; } =
        static (_, _) => Task.FromResult(new string('A', 64));

    public Func<DeviceEndpoint, string, CancellationToken,
        Task<(DeviceIdentity Identity, DeviceCapabilities Capabilities)>> ProbeHandler { get; set; } =
        static (_, _, _) => Task.FromResult((
            new DeviceIdentity("model", "firmware", 1),
            new DeviceCapabilities(true, false, new HashSet<string>(StringComparer.Ordinal))));

    public Func<DeviceEndpoint, string, DoorCommand, CancellationToken,
        Task<GatewayCommandResult>> ExecuteHandler { get; set; } =
        static (_, _, _, _) => Task.FromResult(new GatewayCommandResult(
            true,
            new DoorStatus(
                DoorMode.Normal,
                LockState.Locked,
                MagneticState.Closed,
                DateTimeOffset.UnixEpoch,
                true,
                null),
            null));

    public Func<DeviceEndpoint, string, CancellationToken, Task<DoorStatus>>
        GetStatusHandler { get; set; } =
        static (_, _, _) => Task.FromResult(new DoorStatus(
            DoorMode.Normal,
            LockState.Locked,
            MagneticState.Closed,
            DateTimeOffset.UnixEpoch,
            true,
            null));

    public GatewayExecutionLatch EnqueueExecuteLatch()
    {
        var latch = new GatewayExecutionLatch();
        _executeLatches.Enqueue(latch);
        return latch;
    }

    public Task<string> ObserveCertificateSha256Async(
        DeviceEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _observeCount);
        return ObserveHandler(endpoint, cancellationToken);
    }

    public Task<(DeviceIdentity Identity, DeviceCapabilities Capabilities)> ProbeAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _probeCount);
        return ProbeHandler(endpoint, password, cancellationToken);
    }

    public Task<DoorStatus> GetDoorStatusAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _getStatusCount);
        return GetStatusHandler(endpoint, password, cancellationToken);
    }

    public async Task<GatewayCommandResult> ExecuteAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset? validUntilUtc = null)
    {
        Interlocked.Increment(ref _executeCount);
        _executeCalls.Enqueue((endpoint.Id, endpoint.DoorNumber, command));
        if (_executeLatches.TryDequeue(out var latch))
        {
            await latch.WaitAsync(cancellationToken);
        }

        return await ExecuteHandler(endpoint, password, command, cancellationToken);
    }
}
