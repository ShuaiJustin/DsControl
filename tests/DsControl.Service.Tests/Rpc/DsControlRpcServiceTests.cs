using DsControl.Contracts;
using DsControl.Core.Authentication;
using DsControl.Core.Devices;
using DsControl.Service.Rpc;
using DsControl.TestSupport.Authentication;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Time;
using FluentAssertions;
using StreamJsonRpc;

namespace DsControl.Service.Tests.Rpc;

public sealed class DsControlRpcServiceTests
{
    [Fact]
    public async Task Creating_the_first_administrator_requires_the_bootstrap_credential()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();

        var withoutToken = await fixture.Rpc.CreateAdministratorAsync(
            new CreateAdministratorRequest("operator", "test-password"),
            cancellationToken);
        var withWrongToken = await fixture.Rpc.CreateAdministratorAsync(
            new CreateAdministratorRequest("operator", "test-password", "guessed-token"),
            cancellationToken);

        withoutToken.Succeeded.Should().BeFalse();
        withoutToken.Error.Should().Be(RpcSafeErrors.BootstrapTokenRequired);
        withWrongToken.Error.Should().Be(RpcSafeErrors.BootstrapTokenRequired);

        // The rejected attempts must not have consumed the administrator slot.
        var withToken = await fixture.Rpc.CreateAdministratorAsync(
            new CreateAdministratorRequest("operator", "test-password", RpcFixture.BootstrapToken),
            cancellationToken);
        withToken.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task Protected_null_and_missing_session_requests_are_auth_first()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();

        await AssertDirectAuthRequiredAsync(
            () => fixture.Rpc.SaveDeviceAsync(null!, cancellationToken));
        await AssertDirectAuthRequiredAsync(
            () => fixture.Rpc.TrustCertificateAsync(null!, cancellationToken));
        await AssertDirectAuthRequiredAsync(
            () => fixture.Rpc.ExecuteDoorCommandAsync(null!, cancellationToken));
        foreach (var token in new[] { string.Empty, "forged" })
        {
            await AssertDirectAuthRequiredAsync(
                () => fixture.Rpc.SaveDeviceAsync(
                    RpcFixture.CreateSaveRequest(token, Guid.Empty),
                    cancellationToken));
            await AssertDirectAuthRequiredAsync(
                () => fixture.Rpc.TrustCertificateAsync(
                    new TrustCertificateRequest(token, Guid.Empty, "invalid"),
                    cancellationToken));
            await AssertDirectAuthRequiredAsync(
                () => fixture.Rpc.ExecuteDoorCommandAsync(
                    new DoorCommandRequest(
                        token,
                        Guid.Empty,
                        0,
                        DoorCommand.Unknown,
                        ConfirmationGranted: false),
                    cancellationToken));
        }

        fixture.Devices.FindCount.Should().Be(0);
        fixture.Devices.UpsertCount.Should().Be(0);
        fixture.Credentials.ReadCount.Should().Be(0);
        fixture.Credentials.WriteCount.Should().Be(0);
        fixture.Credentials.DeleteCount.Should().Be(0);
        fixture.Gateway.ObserveCount.Should().Be(0);
        fixture.Gateway.ProbeCount.Should().Be(0);
        fixture.Gateway.GetStatusCount.Should().Be(0);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.Audit.AppendCount.Should().Be(0);
    }

    [Fact]
    public async Task Protected_calls_reject_forged_logged_out_and_expired_tokens_stably()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var login = await fixture.Rpc.CreateAdministratorAsync(
            new("operator", "test-password", RpcFixture.BootstrapToken),
            cancellationToken);
        await fixture.Rpc.LogoutAsync(login.SessionToken!, cancellationToken);

        foreach (var token in new[] { "forged", login.SessionToken! })
        {
            var act = () => fixture.Rpc.GetOverviewAsync(token, cancellationToken);
            var error = await act.Should().ThrowAsync<LocalRpcException>();
            error.Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
            error.Which.Message.Should().Be(RpcSafeErrors.AuthenticationRequired);
            error.Which.ToString().Should().NotContain(token);
        }

        var secondLogin = await fixture.Rpc.LoginAsync(
            new("operator", "test-password"),
            cancellationToken);
        fixture.Time.Advance(SessionStore.InactivityTimeout);
        var expired = () => fixture.Rpc.GetOverviewAsync(
            secondLogin.SessionToken!,
            cancellationToken);

        (await expired.Should().ThrowAsync<LocalRpcException>()).Which.ErrorCode
            .Should().Be(RpcErrorCodes.AuthenticationRequired);
    }

    [Fact]
    public async Task Authorized_save_generates_an_id_and_never_returns_the_secret()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);

        var saved = await fixture.Rpc.SaveDeviceAsync(
            new SaveDeviceRequest(
                token,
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

        saved.Id.Should().NotBeEmpty();
        saved.BaseUri.Should().Be("https://controller.test/");
        saved.Username.Should().Be("device-user");
        saved.TimeoutSeconds.Should().Be(8);
        saved.ToString().Should().NotContain("fake-device-secret");
        fixture.Credentials.GetPassword($"DsControl/device/{saved.Id:D}")
            .Should().Be("fake-device-secret");
    }

    [Fact]
    public async Task Certificate_trust_connection_test_and_information_read_are_separate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.SaveDeviceAsync(token, cancellationToken);
        var fingerprint = new string('B', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);

        var observation = await fixture.Rpc.ObserveCertificateAsync(
            token,
            saved.Id,
            cancellationToken);
        await fixture.Rpc.TrustCertificateAsync(
            new TrustCertificateRequest(token, saved.Id, fingerprint),
            cancellationToken);
        var connection = await fixture.Rpc.TestDeviceConnectionAsync(
            token,
            saved.Id,
            cancellationToken);
        var information = await fixture.Rpc.ReadDeviceInformationAsync(
            token,
            saved.Id,
            cancellationToken);

        observation.ObservedCertificateSha256.Should().Be(fingerprint);
        observation.TrustDecision.Should().Be(CertificateTrustDecision.RequiresTrust);
        connection.Succeeded.Should().BeTrue();
        connection.NetworkState.Should().Be("Online");
        connection.LatencyMilliseconds.Should().NotBeNull();
        information.Succeeded.Should().BeTrue();
        information.Identity.Should().NotBeNull();
        information.Capabilities.Should().NotBeNull();
        information.DoorStatus.Should().NotBeNull();
        fixture.Gateway.ObserveCount.Should().Be(1);
        fixture.Gateway.ProbeCount.Should().Be(2);
        fixture.Gateway.GetStatusCount.Should().Be(1);
    }

    [Fact]
    public async Task Overview_survives_a_device_status_failure()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.SaveDeviceAsync(token, cancellationToken);
        fixture.Gateway.GetStatusHandler = (_, _, _) =>
            throw new InvalidOperationException("raw-device-failure");

        var overview = await fixture.Rpc.GetOverviewAsync(token, cancellationToken);

        overview.Device!.Id.Should().Be(saved.Id);
        overview.DoorStatus.Should().BeNull();
        overview.ServiceHealthy.Should().BeTrue();
        overview.ToString().Should().NotContain("raw-device-failure");
    }

    [Fact]
    public async Task Overview_does_not_read_untrusted_device_status()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        _ = await fixture.SaveDeviceAsync(token, cancellationToken);

        var overview = await fixture.Rpc.GetOverviewAsync(token, cancellationToken);

        overview.NetworkState.Should().Be("Untrusted");
        overview.DoorStatus.Should().BeNull();
        fixture.Gateway.GetStatusCount.Should().Be(0);
    }

    [Fact]
    public async Task Door_command_preserves_accepted_unconfirmed_when_audit_fails()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.SaveDeviceAsync(token, cancellationToken);
        fixture.Gateway.ExecuteHandler = (_, _, _, _) => Task.FromResult(
            new GatewayCommandResult(true, null, null));
        fixture.Audit.AppendException = new InvalidOperationException("raw-audit-failure");

        var result = await fixture.Rpc.ExecuteDoorCommandAsync(
            new DoorCommandRequest(
                token,
                saved.Id,
                1,
                DoorCommand.Open,
                ConfirmationGranted: true),
            cancellationToken);
        var overview = await fixture.Rpc.GetOverviewAsync(token, cancellationToken);

        result.Outcome.Should().Be(CommandOutcome.AcceptedUnconfirmed);
        result.Error.Should().Be(RpcSafeErrors.AuditUnavailable);
        result.ToString().Should().NotContain("raw-audit-failure");
        fixture.Gateway.ExecuteCount.Should().Be(1);
        fixture.Audit.AppendCount.Should().Be(1);
        overview.ServiceHealthy.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overview_corrupt_endpoint_preserves_audit_health(bool auditHealthy)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = auditHealthy
            ? await fixture.SaveDeviceAsync(token, cancellationToken)
            : await fixture.MakeAuditUnhealthyAsync(token, cancellationToken);
        var persisted = fixture.Devices.Get(saved.Id)!;
        fixture.Devices.Seed(persisted with { Scheme = "invalid scheme" });

        var overview = await fixture.Rpc.GetOverviewAsync(token, cancellationToken);

        overview.Device.Should().BeNull();
        overview.DoorStatus.Should().BeNull();
        overview.ServiceHealthy.Should().Be(auditHealthy);
        overview.ToString().Should().NotContain("invalid scheme");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overview_store_failure_preserves_audit_health(bool auditHealthy)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        if (!auditHealthy)
        {
            _ = await fixture.MakeAuditUnhealthyAsync(token, cancellationToken);
        }

        fixture.Devices.FindVisibleException =
            new InvalidOperationException("raw-store-failure");

        var overview = await fixture.Rpc.GetOverviewAsync(token, cancellationToken);

        overview.Device.Should().BeNull();
        overview.DoorStatus.Should().BeNull();
        overview.ServiceHealthy.Should().Be(auditHealthy);
        overview.ToString().Should().NotContain("raw-store-failure");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Overview_dependency_failure_preserves_audit_health(
        bool auditHealthy,
        bool credentialMissing)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = auditHealthy
            ? await fixture.SaveDeviceAsync(token, cancellationToken)
            : await fixture.MakeAuditUnhealthyAsync(token, cancellationToken);
        if (credentialMissing)
        {
            await fixture.Credentials.DeleteAsync(
                $"DsControl/device/{saved.Id:D}",
                cancellationToken);
        }
        else
        {
            fixture.Gateway.GetStatusHandler = (_, _, _) =>
                throw new InvalidOperationException("raw-gateway-failure");
        }

        var overview = await fixture.Rpc.GetOverviewAsync(token, cancellationToken);

        overview.Device!.Id.Should().Be(saved.Id);
        overview.DoorStatus.Should().BeNull();
        overview.ServiceHealthy.Should().Be(auditHealthy);
        overview.ToString().Should().NotContain("raw-gateway-failure");
    }

    [Fact]
    public async Task Credential_conflict_maps_to_manual_recovery_error()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var deviceId = Guid.NewGuid();
        fixture.Credentials.Seed($"DsControl/device/{deviceId:D}", "existing-secret");
        var act = () => fixture.Rpc.SaveDeviceAsync(
            RpcFixture.CreateSaveRequest(token, deviceId),
            cancellationToken);

        var error = await act.Should().ThrowAsync<LocalRpcException>();

        error.Which.ErrorCode.Should().Be(RpcErrorCodes.CredentialRecoveryRequired);
        error.Which.Message.Should().Be(RpcSafeErrors.CredentialRecoveryRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Null_or_empty_id_is_create_only_and_returns_stable_device_conflict(
        bool useEmptyId)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        Guid? createOnlyId = useEmptyId ? Guid.Empty : null;
        _ = await fixture.Rpc.SaveDeviceAsync(
            RpcFixture.CreateSaveRequest(token, createOnlyId),
            cancellationToken);
        var secondRequest = RpcFixture.CreateSaveRequest(token, createOnlyId) with
        {
            Name = "Rear",
            Address = "second-controller.test",
        };

        var act = () => fixture.Rpc.SaveDeviceAsync(secondRequest, cancellationToken);
        var error = await act.Should().ThrowAsync<LocalRpcException>();

        error.Which.ErrorCode.Should().Be(1008);
        error.Which.Message.Should().Be("DEVICE_CONFLICT");
        fixture.Devices.Devices.Should().ContainSingle();
        fixture.Credentials.WrittenTargets.Should().ContainSingle();
    }

    [Fact]
    public async Task Store_device_conflict_maps_stably_after_credential_compensation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var deviceId = Guid.NewGuid();
        fixture.Devices.UpsertException = new DeviceStoreConflictException();
        var act = () => fixture.Rpc.SaveDeviceAsync(
            RpcFixture.CreateSaveRequest(token, deviceId),
            cancellationToken);

        var error = await act.Should().ThrowAsync<LocalRpcException>();

        error.Which.ErrorCode.Should().Be(1008);
        error.Which.Message.Should().Be("DEVICE_CONFLICT");
        fixture.Credentials.GetPassword($"DsControl/device/{deviceId:D}").Should().BeNull();
        fixture.Credentials.DeletedTargets.Should().ContainSingle();
    }

    [Fact]
    public async Task Explicit_existing_id_remains_updateable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var deviceId = Guid.NewGuid();
        _ = await fixture.Rpc.SaveDeviceAsync(
            RpcFixture.CreateSaveRequest(token, deviceId),
            cancellationToken);
        var update = RpcFixture.CreateSaveRequest(token, deviceId) with
        {
            Name = "Updated front",
        };

        var saved = await fixture.Rpc.SaveDeviceAsync(update, cancellationToken);

        saved.Id.Should().Be(deviceId);
        saved.Name.Should().Be("Updated front");
        fixture.Devices.Devices.Should().ContainSingle();
    }

    [Fact]
    public async Task Existing_device_update_with_empty_password_preserves_stored_credential()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.SaveDeviceAsync(token, cancellationToken);
        var writesBeforeUpdate = fixture.Credentials.WriteCount;
        var deletesBeforeUpdate = fixture.Credentials.DeleteCount;
        var update = RpcFixture.CreateSaveRequest(token, saved.Id) with
        {
            Name = "Updated front",
            Password = string.Empty,
        };

        var updated = await fixture.Rpc.SaveDeviceAsync(update, cancellationToken);

        updated.Name.Should().Be("Updated front");
        fixture.Credentials.GetPassword($"DsControl/device/{saved.Id:D}")
            .Should().Be("fake-device-secret");
        fixture.Credentials.WriteCount.Should().Be(writesBeforeUpdate);
        fixture.Credentials.DeleteCount.Should().Be(deletesBeforeUpdate);
        updated.ToString().Should().NotContain("fake-device-secret");
    }

    [Fact]
    public async Task Existing_device_empty_password_maps_missing_credential_stably()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.SaveDeviceAsync(token, cancellationToken);
        await fixture.Credentials.DeleteAsync(
            $"DsControl/device/{saved.Id:D}",
            cancellationToken);
        var update = RpcFixture.CreateSaveRequest(token, saved.Id) with
        {
            Password = string.Empty,
        };

        var error = await FluentActions.Awaiting(
                () => fixture.Rpc.SaveDeviceAsync(update, cancellationToken))
            .Should().ThrowAsync<LocalRpcException>();

        error.Which.ErrorCode.Should().Be(RpcErrorCodes.CredentialUnavailable);
        error.Which.Message.Should().Be(RpcSafeErrors.CredentialUnavailable);
        error.Which.Message.Should().NotBe(RpcSafeErrors.ServiceUnhealthy);
    }

    [Fact]
    public async Task Existing_device_empty_password_maps_credential_store_failure_stably()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = RpcFixture.Create();
        var token = await fixture.CreateAdministratorAsync(cancellationToken);
        var saved = await fixture.SaveDeviceAsync(token, cancellationToken);
        fixture.Credentials.ReadException = new InvalidOperationException("raw store failure");
        var update = RpcFixture.CreateSaveRequest(token, saved.Id) with
        {
            Password = string.Empty,
        };

        var error = await FluentActions.Awaiting(
                () => fixture.Rpc.SaveDeviceAsync(update, cancellationToken))
            .Should().ThrowAsync<LocalRpcException>();

        error.Which.ErrorCode.Should().Be(RpcErrorCodes.StorageUnavailable);
        error.Which.Message.Should().Be(RpcSafeErrors.StorageUnavailable);
        error.Which.ToString().Should().NotContain("raw store failure");
        error.Which.Message.Should().NotBe(RpcSafeErrors.ServiceUnhealthy);
    }

    [Fact]
    public async Task Canceled_save_with_uncertain_cleanup_maps_to_manual_recovery_error()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var testCancellation = deadline.Token;
        var fixture = RpcFixture.Create(TimeSpan.FromMilliseconds(20));
        var token = await fixture.CreateAdministratorAsync(testCancellation);
        var upsertEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Devices.UpsertHandler = async (_, cancellationToken) =>
        {
            upsertEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        var deleteLatch = fixture.Credentials.SetDeleteLatch(
            callNumber: 1,
            honorCancellation: false);
        using var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            testCancellation);

        try
        {
            var save = fixture.Rpc.SaveDeviceAsync(
                RpcFixture.CreateSaveRequest(token, Guid.NewGuid()),
                callerCancellation.Token);
            await upsertEntered.Task.WaitAsync(testCancellation);
            callerCancellation.Cancel();

            Func<Task<DeviceDto>> act = () => save;
            var error = await act.Should().ThrowAsync<LocalRpcException>();

            error.Which.ErrorCode.Should().Be(RpcErrorCodes.CredentialRecoveryRequired);
            error.Which.Message.Should().Be(RpcSafeErrors.CredentialRecoveryRequired);
        }
        finally
        {
            deleteLatch.Release();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await deleteLatch.WaitUntilCompletedAsync(cleanup.Token);
        }
    }

    private static async Task AssertDirectAuthRequiredAsync(Func<Task> action)
    {
        var error = await action.Should().ThrowAsync<LocalRpcException>();
        error.Which.ErrorCode.Should().Be(RpcErrorCodes.AuthenticationRequired);
        error.Which.Message.Should().Be(RpcSafeErrors.AuthenticationRequired);
    }

    private sealed class RpcFixture
    {
        internal const string BootstrapToken = "test-bootstrap-token";

        private RpcFixture(
            DsControlRpcService rpc,
            FakeTimeProvider time,
            DeviceStoreDouble devices,
            DeviceCredentialStoreDouble credentials,
            HikvisionGatewayDouble gateway,
            AuditLogDouble audit)
        {
            Rpc = rpc;
            Time = time;
            Devices = devices;
            Credentials = credentials;
            Gateway = gateway;
            Audit = audit;
        }

        public DsControlRpcService Rpc { get; }

        public FakeTimeProvider Time { get; }

        public DeviceStoreDouble Devices { get; }

        public DeviceCredentialStoreDouble Credentials { get; }

        public HikvisionGatewayDouble Gateway { get; }

        public AuditLogDouble Audit { get; }

        public static RpcFixture Create(TimeSpan? credentialRecoveryTimeout = null)
        {
            var time = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
            var users = new InMemoryUserStore();
            var authentication = new AuthenticationService(
                users,
                new FastPasswordHasher(),
                time);
            var sessions = new SessionStore(time);
            var devices = new DeviceStoreDouble();
            var credentials = new DeviceCredentialStoreDouble();
            var gateway = new HikvisionGatewayDouble();
            var audit = new AuditLogDouble();
            var configuration = new DeviceConfigurationService(
                devices,
                credentials,
                gateway,
                time,
                credentialRecoveryTimeout);
            var door = new DoorControlService(
                devices,
                credentials,
                gateway,
                audit,
                time);
            var rpc = new DsControlRpcService(
                users,
                authentication,
                sessions,
                configuration,
                door,
                devices,
                credentials,
                gateway,
                bootstrapTokens: new InMemoryBootstrapTokenStore(BootstrapToken),
                provisioner: new RpcTestHost.AvailableProvisioner());
            return new RpcFixture(rpc, time, devices, credentials, gateway, audit);
        }

        public async Task<string> CreateAdministratorAsync(CancellationToken cancellationToken)
        {
            var response = await Rpc.CreateAdministratorAsync(
                new("operator", "test-password", BootstrapToken),
                cancellationToken);
            return response.SessionToken!;
        }

        public Task<DeviceDto> SaveDeviceAsync(
            string sessionToken,
            CancellationToken cancellationToken) =>
            Rpc.SaveDeviceAsync(
                new SaveDeviceRequest(
                    sessionToken,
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

        public async Task<DeviceDto> MakeAuditUnhealthyAsync(
            string sessionToken,
            CancellationToken cancellationToken)
        {
            var saved = await SaveDeviceAsync(sessionToken, cancellationToken);
            Audit.AppendException = new InvalidOperationException("raw-audit-failure");
            _ = await Rpc.ExecuteDoorCommandAsync(
                new DoorCommandRequest(
                    sessionToken,
                    saved.Id,
                    1,
                    DoorCommand.Open,
                    ConfirmationGranted: true),
                cancellationToken);
            Audit.AppendException = null;
            return saved;
        }

        public static SaveDeviceRequest CreateSaveRequest(
            string sessionToken,
            Guid? deviceId) =>
            new(
                sessionToken,
                deviceId,
                "Front",
                "https",
                "controller.test",
                443,
                "device-user",
                "fake-device-secret",
                1,
                8);
    }
}
