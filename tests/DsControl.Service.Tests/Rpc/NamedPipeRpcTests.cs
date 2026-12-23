using DsControl.Contracts.Rpc;
using DsControl.Contracts;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Service.Rpc;
using FluentAssertions;
using StreamJsonRpc;

namespace DsControl.Service.Tests.Rpc;

public sealed class NamedPipeRpcTests
{
    [Fact]
    public async Task Bootstrap_and_login_cross_the_named_pipe()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);

        var before = await client.Proxy.GetBootstrapStatusAsync(cancellationToken);
        var created = await client.Proxy.CreateAdministratorAsync(
            new("operator", "test-password", RpcTestHost.BootstrapToken),
            cancellationToken);
        var after = await client.Proxy.GetBootstrapStatusAsync(cancellationToken);
        var login = await client.Proxy.LoginAsync(
            new("operator", "test-password"),
            cancellationToken);

        before.AdministratorExists.Should().BeFalse();
        created.Succeeded.Should().BeTrue();
        created.SessionToken.Should().NotBeNullOrWhiteSpace();
        after.AdministratorExists.Should().BeTrue();
        login.Succeeded.Should().BeTrue();
        login.SessionToken.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Created_administrator_can_load_unconfigured_overview_across_the_pipe()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);
        var created = await client.Proxy.CreateAdministratorAsync(
            new("operator", "test-password", RpcTestHost.BootstrapToken),
            cancellationToken);

        var overview = await client.Proxy.GetOverviewAsync(
            created.SessionToken!,
            cancellationToken);

        overview.Device.Should().BeNull();
        overview.NetworkState.Should().Be("Unconfigured");
        overview.TodayPlan.Should().BeEmpty();
        overview.RecentEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task Forged_logged_out_and_expired_sessions_share_one_safe_pipe_error()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);
        var created = await client.Proxy.CreateAdministratorAsync(
            new("operator", "test-password", RpcTestHost.BootstrapToken),
            cancellationToken);
        await client.Proxy.LogoutAsync(created.SessionToken!, cancellationToken);

        await AssertAuthRequiredAsync(client, "forged", cancellationToken);
        await AssertAuthRequiredAsync(client, created.SessionToken!, cancellationToken);

        var login = await client.Proxy.LoginAsync(
            new("operator", "test-password"),
            cancellationToken);
        host.Time.Advance(SessionStore.InactivityTimeout);
        await AssertAuthRequiredAsync(client, login.SessionToken!, cancellationToken);
    }

    [Fact]
    public async Task Device_and_door_workflow_crosses_the_pipe_without_network_access()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);
        var login = await client.Proxy.CreateAdministratorAsync(
            new("operator", "test-password", RpcTestHost.BootstrapToken),
            cancellationToken);
        var token = login.SessionToken!;
        var unauthorized = () => client.Proxy.SaveDeviceAsync(
            CreateSaveRequest("forged"),
            cancellationToken);

        var authError = await unauthorized.Should().ThrowAsync<RemoteInvocationException>();
        authError.Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
        authError.Which.ToString().Should().NotContain("fake-device-secret");
        var saved = await client.Proxy.SaveDeviceAsync(
            CreateSaveRequest(token),
            cancellationToken);
        var observed = await client.Proxy.ObserveCertificateAsync(
            token,
            saved.Id,
            cancellationToken);
        await client.Proxy.TrustCertificateAsync(
            new TrustCertificateRequest(
                token,
                saved.Id,
                observed.ObservedCertificateSha256),
            cancellationToken);
        var probe = await client.Proxy.TestConnectionAsync(
            token,
            saved.Id,
            cancellationToken);
        var confirmation = await client.Proxy.ExecuteDoorCommandAsync(
            new DoorCommandRequest(
                token,
                saved.Id,
                1,
                DoorCommand.AlwaysOpen,
                ConfirmationGranted: false),
            cancellationToken);
        host.Gateway.ExecuteHandler = (_, _, _, _) => Task.FromResult(
            new GatewayCommandResult(true, null, null));
        host.Audit.AppendException = new InvalidOperationException("raw-audit-failure");
        var command = await client.Proxy.ExecuteDoorCommandAsync(
            new DoorCommandRequest(
                token,
                saved.Id,
                1,
                DoorCommand.Open,
                ConfirmationGranted: true),
            cancellationToken);

        observed.TrustDecision.Should().Be(CertificateTrustDecision.RequiresTrust);
        probe.Succeeded.Should().BeTrue();
        confirmation.Outcome.Should().Be(CommandOutcome.Failed);
        confirmation.Error.Should().Be(RpcSafeErrors.ConfirmationRequired);
        command.Outcome.Should().Be(CommandOutcome.AcceptedUnconfirmed);
        command.Error.Should().Be(RpcSafeErrors.AuditUnavailable);
        command.ToString().Should().NotContain("raw-audit-failure");
        host.Gateway.ObserveCount.Should().Be(1);
        host.Gateway.ProbeCount.Should().Be(1);
        host.Gateway.ExecuteCount.Should().Be(1);
        host.Gateway.ExecuteCalls.Should().ContainSingle()
            .Which.Should().Be((saved.Id, 1, DoorCommand.Open));
    }

    [Fact]
    public async Task Protected_null_and_missing_session_requests_are_auth_first_over_pipe()
    {
        using var timeout = CreateDeadline();
        var cancellationToken = timeout.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var client = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);

        await AssertProtectedCallAuthRequiredAsync(
            () => client.Proxy.SaveDeviceAsync(null!, cancellationToken));
        await AssertProtectedCallAuthRequiredAsync(
            () => client.Proxy.TrustCertificateAsync(null!, cancellationToken));
        await AssertProtectedCallAuthRequiredAsync(
            () => client.Proxy.ExecuteDoorCommandAsync(null!, cancellationToken));
        foreach (var token in new[] { string.Empty, "forged" })
        {
            await AssertProtectedCallAuthRequiredAsync(
                () => client.Proxy.SaveDeviceAsync(
                    CreateSaveRequest(token),
                    cancellationToken));
            await AssertProtectedCallAuthRequiredAsync(
                () => client.Proxy.TrustCertificateAsync(
                    new TrustCertificateRequest(token, Guid.Empty, "invalid"),
                    cancellationToken));
            await AssertProtectedCallAuthRequiredAsync(
                () => client.Proxy.ExecuteDoorCommandAsync(
                    new DoorCommandRequest(
                        token,
                        Guid.Empty,
                        0,
                        DoorCommand.Unknown,
                        ConfirmationGranted: false),
                    cancellationToken));
        }

        host.Devices.FindCount.Should().Be(0);
        host.Devices.UpsertCount.Should().Be(0);
        host.Credentials.ReadCount.Should().Be(0);
        host.Credentials.WriteCount.Should().Be(0);
        host.Credentials.DeleteCount.Should().Be(0);
        host.Gateway.ObserveCount.Should().Be(0);
        host.Gateway.ProbeCount.Should().Be(0);
        host.Gateway.GetStatusCount.Should().Be(0);
        host.Gateway.ExecuteCount.Should().Be(0);
        host.Audit.AppendCount.Should().Be(0);
    }

    private static SaveDeviceRequest CreateSaveRequest(string sessionToken) =>
        new(
            sessionToken,
            null,
            "Front",
            "https",
            "controller.test",
            443,
            "device-user",
            "fake-device-secret",
            1,
            8);

    private static async Task AssertAuthRequiredAsync(
        DsControlRpcClient client,
        string token,
        CancellationToken cancellationToken)
    {
        var act = () => client.Proxy.GetOverviewAsync(token, cancellationToken);
        var error = await act.Should().ThrowAsync<RemoteInvocationException>();
        error.Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
        error.Which.Message.Should().Be(RpcSafeErrors.AuthenticationRequired);
        error.Which.ToString().Should().NotContain(token);
        error.Which.ToString().Should().NotContain("test-password");
    }

    private static async Task AssertProtectedCallAuthRequiredAsync(Func<Task> action)
    {
        var error = await action.Should().ThrowAsync<RemoteInvocationException>();
        error.Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
        error.Which.Message.Should().Be(RpcSafeErrors.AuthenticationRequired);
    }

    private static CancellationTokenSource CreateDeadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }
}
