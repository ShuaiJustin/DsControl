using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using DsControl.Contracts.Rpc;
using DsControl.Contracts;
using DsControl.Core.Devices;
using DsControl.Infrastructure.Persistence;
using DsControl.Service.Rpc;
using FluentAssertions;

namespace DsControl.Service.Tests.Rpc;

public sealed class NamedPipeLifecycleTests
{
    [Fact]
    public async Task Multiple_clients_connect_concurrently_and_sequentially()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        var firstTask = DsControlRpcClient.ConnectAsync(host.PipeName, cancellationToken);
        var secondTask = DsControlRpcClient.ConnectAsync(host.PipeName, cancellationToken);
        var clients = await Task.WhenAll(firstTask, secondTask).WaitAsync(cancellationToken);
        await using var first = clients[0];
        await using var second = clients[1];

        (await first.Proxy.GetBootstrapStatusAsync(cancellationToken)).ApiVersion.Should().Be(ApiVersion.Current);
        (await second.Proxy.GetBootstrapStatusAsync(cancellationToken)).ApiVersion.Should().Be(ApiVersion.Current);
        await first.DisposeAsync().AsTask().WaitAsync(cancellationToken);
        await using var third = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);

        (await third.Proxy.GetBootstrapStatusAsync(cancellationToken)).ApiVersion.Should().Be(ApiVersion.Current);
    }

    [Fact]
    public async Task Database_initialization_finishes_before_the_pipe_is_created()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        var events = new ConcurrentQueue<string>();
        var initializer = new RecordingInitializer(events);
        var factory = new RecordingPipeFactory(events);

        await using var host = await RpcTestHost.StartAsync(
            cancellationToken,
            initializer,
            factory);
        await factory.Created.WaitAsync(cancellationToken);

        events.Should().Equal("database", "pipe");
    }

    [Fact]
    public async Task Server_stop_completes_while_a_client_is_connected()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);

        await host.StopAsync(cancellationToken).WaitAsync(cancellationToken);
    }

    [Fact]
    public async Task Rapid_disconnects_leave_no_active_connection_state()
    {
        var testCancellation = TestContext.Current.CancellationToken;
        await using var host = await RpcTestHost.StartAsync(testCancellation);

        for (var index = 0; index < 100; index++)
        {
            using var connectDeadline = CreateDeadline();
            try
            {
                await ConnectAndDisconnectAsync(host.PipeName, connectDeadline.Token);
            }
            catch (OperationCanceledException exception)
                when (connectDeadline.IsCancellationRequested)
            {
                var counts = host.GetActiveConnectionCounts();
                var lifecycle = host.GetLifecycleState();
                throw new TimeoutException(
                    $"Connection {index} did not complete before its deadline; "
                    + $"active streams={counts.Streams}, tasks={counts.Tasks}, "
                    + $"accepting={lifecycle.Accepting}, stopping={lifecycle.Stopping}.",
                    exception);
            }
        }

        using var stopDeadline = CreateDeadline();
        await host.StopAsync(stopDeadline.Token).WaitAsync(stopDeadline.Token);

        host.GetActiveConnectionCounts().Should().Be((0, 0));
    }

    private static async Task ConnectAndDisconnectAsync(
        string pipeName,
        CancellationToken cancellationToken)
    {
        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        await client.ConnectAsync(cancellationToken);
    }

    [Fact]
    public async Task Client_disconnect_cancels_its_in_flight_server_method()
    {
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);
        var login = await client.Proxy.CreateAdministratorAsync(
            new("operator", "test-password", RpcTestHost.BootstrapToken),
            cancellationToken);
        var saved = await client.Proxy.SaveDeviceAsync(
            new SaveDeviceRequest(
                login.SessionToken!,
                null,
                "Front",
                "https",
                "controller.test",
                443,
                "device-user",
                "fake-device-secret",
                1,
                8),
            cancellationToken);
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        host.Gateway.ExecuteHandler = async (_, _, _, serverCancellation) =>
        {
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(serverCancellation);
            }
            catch (OperationCanceledException) when (serverCancellation.IsCancellationRequested)
            {
                canceled.TrySetResult();
                throw;
            }

            return new GatewayCommandResult(true, null, null);
        };
        var command = client.Proxy.ExecuteDoorCommandAsync(
            new DoorCommandRequest(
                login.SessionToken!,
                saved.Id,
                1,
                DoorCommand.Open,
                ConfirmationGranted: true),
            cancellationToken);

        try
        {
            await entered.Task.WaitAsync(cancellationToken);
            await client.DisposeAsync().AsTask().WaitAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));

            await canceled.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            release.TrySetResult();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await command.WaitAsync(cleanup.Token);
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The client connection was deliberately closed during the invocation.
            }
        }
    }

    [Fact]
    public void Secure_pipe_acl_has_minimal_local_authenticated_access()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var stream = new SecureNamedPipeServerFactory().Create(
            $"DsControl.Tests.{Guid.NewGuid():N}");
        var security = stream.GetAccessControl();
        var rules = security.GetAccessRules(
                includeExplicit: true,
                includeInherited: false,
                typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToArray();
        var authenticatedUsers = new SecurityIdentifier(
            WellKnownSidType.AuthenticatedUserSid,
            null);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var anonymous = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var owner = WindowsIdentity.GetCurrent().User!;
        const PipeAccessRights clientRights = PipeAccessRights.ReadWrite;
        const PipeAccessRights normalizedClientAllowRights =
            clientRights | PipeAccessRights.Synchronize;

        stream.TransmissionMode.Should().Be(PipeTransmissionMode.Byte);
        stream.IsAsync.Should().BeTrue();
        security.AreAccessRulesProtected.Should().BeTrue();
        security.GetOwner(typeof(SecurityIdentifier)).Should().Be(owner);
        rules.Should().HaveCount(3);
        var authenticatedRule = rules.Should().ContainSingle(rule =>
            rule.IdentityReference.Equals(authenticatedUsers)
            && rule.AccessControlType == AccessControlType.Allow).Which;
        authenticatedRule.PipeAccessRights.Should().Be(normalizedClientAllowRights);
        authenticatedRule.PipeAccessRights.Should().NotHaveFlag(PipeAccessRights.CreateNewInstance);
        var ownerRule = rules.Should().ContainSingle(rule =>
            rule.IdentityReference.Equals(owner)
            && rule.AccessControlType == AccessControlType.Allow).Which;
        ownerRule.PipeAccessRights.Should().Be(PipeAccessRights.FullControl);
        rules.Should().NotContain(rule =>
            rule.AccessControlType == AccessControlType.Allow
            && (rule.IdentityReference.Equals(everyone)
                || rule.IdentityReference.Equals(anonymous)));
        var networkRule = rules.Should().ContainSingle(rule =>
            rule.IdentityReference.Equals(network)
            && rule.AccessControlType == AccessControlType.Deny).Which;
        networkRule.PipeAccessRights.Should().Be(clientRights);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad/name")]
    [InlineData("bad\\name")]
    [InlineData("bad\nname")]
    public void Client_rejects_unsafe_pipe_names(string pipeName)
    {
        var act = () => DsControlRpcClient.ValidatePipeName(pipeName);

        act.Should().Throw<ArgumentException>();
    }

    private static CancellationTokenSource CreateDeadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private sealed class RecordingInitializer(ConcurrentQueue<string> events)
        : IDatabaseInitializer
    {
        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            events.Enqueue("database");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingPipeFactory(ConcurrentQueue<string> events)
        : INamedPipeServerFactory
    {
        private readonly TaskCompletionSource _created =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Created => _created.Task;

        public NamedPipeServerStream Create(string pipeName)
        {
            events.Enqueue("pipe");
            _created.TrySetResult();
            return new SecureNamedPipeServerFactory().Create(pipeName);
        }
    }
}
