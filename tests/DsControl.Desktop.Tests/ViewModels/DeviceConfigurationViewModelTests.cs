using DsControl.Contracts;
using DsControl.Core.Devices;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class DeviceConfigurationViewModelTests
{
    [Fact]
    public async Task Save_uses_submitted_snapshot_and_leaves_later_edits_unsaved()
    {
        var pending = new TaskCompletionSource<DeviceDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new RecordingRpc { SaveDeviceHandler = (_, _) => pending.Task };
        var vm = NewConfiguration(rpc);
        vm.Name = "控制器";
        vm.Address = "first.test";
        vm.Username = "device-user";

        var save = vm.SaveAsync("device-password");
        vm.IsBusy.Should().BeTrue();
        vm.Address = "second.test";
        pending.SetResult(RecordingRpc.TrustedDevice() with { BaseUri = "https://first.test" });

        (await save).Should().BeTrue();
        rpc.SaveRequests.Single().Address.Should().Be("first.test");
        vm.HasUnsavedChanges.Should().BeTrue();
        vm.CanObserveCertificate.Should().BeFalse();
        vm.CanTestConnection.Should().BeFalse();
        vm.Address = "first.test";
        vm.HasUnsavedChanges.Should().BeFalse();
    }

    [Fact]
    public async Task Trust_is_kept_when_reading_identity_and_saving_clears_previous_status()
    {
        var rpc = new RecordingRpc();
        var device = RecordingRpc.TrustedDevice() with { CertificateSha256 = null };
        var vm = new DeviceConfigurationViewModel(rpc, AuthenticatedSession(), device, updated =>
        {
            device = updated;
            return Task.CompletedTask;
        });

        await vm.ObserveCertificateAsync();
        await vm.TrustCertificateAsync();
        device.CertificateSha256.Should().Be(rpc.ObservationResponse.ObservedCertificateSha256);
        await vm.ReadDeviceInformationCommand.ExecuteAsync(null);
        device.CertificateSha256.Should().Be(rpc.ObservationResponse.ObservedCertificateSha256);
        vm.CurrentStateText.Should().NotBeNullOrEmpty();
        vm.Address = "second.test";
        (await vm.SaveAsync(string.Empty)).Should().BeTrue();
        vm.CurrentStateText.Should().BeNull();
        vm.SupportedCommandsText.Should().BeNull();
        vm.DoorCount.Should().BeNull();
    }

    [Theory]
    [InlineData("CERTIFICATE_OBSERVATION_REQUIRED")]
    [InlineData("CERTIFICATE_OBSERVATION_MISMATCH")]
    [InlineData("CERTIFICATE_NOT_TRUSTED")]
    public async Task Lost_observation_clears_previous_success_and_requires_new_observation(string error)
    {
        var rpc = new RecordingRpc();
        var vm = new DeviceConfigurationViewModel(rpc, AuthenticatedSession(),
            RecordingRpc.TrustedDevice(), _ => Task.CompletedTask);
        vm.NextStepText.Should().Contain("重启").And.Contain("重新观察");
        await vm.TestConnectionAsync();
        vm.StatusMessage.Should().Contain("成功");

        rpc.DeviceConnectionTestResponse = new(false, "Offline", null, error);
        await vm.TestConnectionAsync();

        vm.StatusMessage.Should().BeEmpty();
        vm.CanTestConnection.Should().BeFalse();
        vm.CanObserveCertificate.Should().BeTrue();
        vm.ErrorMessage.Should().Contain("重新观察");
        vm.NextStepText.Should().Contain("观察");
        await vm.ObserveCertificateAsync();
        vm.CanTrustCertificate.Should().BeTrue();
        vm.CanTestConnection.Should().BeFalse();
        rpc.TrustRequests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MagneticState.Unknown, "门磁未知")]
    [InlineData(MagneticState.Open, "门已打开")]
    [InlineData(MagneticState.Closed, "门已关闭")]
    public async Task Information_read_preserves_unknown_magnetic_state(MagneticState magnetic, string expected)
    {
        var status = RecordingRpc.OnlineStatus() with { Magnetic = magnetic };
        var rpc = new RecordingRpc
        {
            DeviceInformationResponse = new DeviceInformationResponse(true,
                new DeviceIdentity("Test", "Test", 1),
                new DeviceCapabilities(true, false, new HashSet<string> { "open" }), status, null)
        };
        var vm = new DeviceConfigurationViewModel(rpc, AuthenticatedSession(),
            RecordingRpc.TrustedDevice(), _ => Task.CompletedTask);
        await vm.TestConnectionAsync();

        await vm.ReadDeviceInformationCommand.ExecuteAsync(null);

        vm.CurrentStateText.Should().Contain(expected);
    }

    [Fact]
    public async Task Existing_edit_sends_empty_password_to_preserve_credential()
    {
        var rpc = new RecordingRpc();
        var session = AuthenticatedSession();
        var savedCount = 0;
        var vm = new DeviceConfigurationViewModel(
            rpc,
            session,
            RecordingRpc.TrustedDevice(),
            _ =>
            {
                savedCount++;
                return Task.CompletedTask;
            });
        vm.Name = "更新后的控制器";

        await vm.SaveAsync(string.Empty);

        var request = rpc.SaveRequests.Should().ContainSingle().Which;
        request.Id.Should().Be(RecordingRpc.TrustedDevice().Id);
        request.Password.Should().BeEmpty();
        request.Name.Should().Be("更新后的控制器");
        savedCount.Should().Be(1);
        typeof(DeviceConfigurationViewModel).GetProperties()
            .Should().NotContain(property =>
                property.CanWrite
                && property.PropertyType == typeof(string)
                && property.Name.Contains("Password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task New_device_requires_password_and_valid_endpoint_before_save()
    {
        var rpc = new RecordingRpc();
        var vm = NewConfiguration(rpc);
        vm.Name = "控制器";
        vm.Address = "controller.test";
        vm.Username = "device-user";
        vm.Port = 0;

        await vm.SaveAsync(string.Empty);

        vm.ErrorMessage.Should().Contain("端口");
        rpc.SaveRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Connection_test_and_information_read_are_separate_ordered_actions()
    {
        var rpc = new RecordingRpc
        {
            SaveDeviceResponse = RecordingRpc.TrustedDevice() with
            {
                CertificateSha256 = null,
                Model = null,
                FirmwareVersion = null,
            },
            ObservationResponse = new CertificateObservationResponse(
                RecordingRpc.TrustedDevice().Id,
                new string('C', 64),
                CertificateTrustDecision.RequiresTrust),
            DeviceConnectionTestResponse = new DeviceConnectionTestResponse(
                true,
                "Online",
                23,
                null),
            DeviceInformationResponse = new DeviceInformationResponse(
                true,
                new DeviceIdentity("DS-K1T-Test", "V3.7.Test", 1),
                new DeviceCapabilities(
                    true,
                    false,
                    new HashSet<string>(StringComparer.Ordinal) { "open" }),
                RecordingRpc.OnlineStatus(),
                null),
        };
        var vm = NewConfiguration(rpc);
        vm.Name = "控制器";
        vm.Address = "controller.test";
        vm.Username = "device-user";
        vm.NextStepText.Should().Contain("保存设备");

        await vm.SaveAsync("device-password");

        vm.NextStepText.Should().Contain("观察");
        vm.CanTestConnection.Should().BeFalse();
        await vm.ObserveCertificateAsync();
        rpc.ObserveRequests.Should().ContainSingle();
        rpc.TrustRequests.Should().BeEmpty();
        rpc.DeviceConnectionTestRequests.Should().BeEmpty();
        rpc.ReadDeviceInformationRequests.Should().BeEmpty();
        vm.ObservedCertificateSha256.Should().Be(new string('C', 64));
        vm.NextStepText.Should().Contain("信任");
        vm.CanTrustCertificate.Should().BeTrue();
        vm.CanTestConnection.Should().BeFalse();

        await vm.TrustCertificateAsync();
        rpc.TrustRequests.Should().ContainSingle().Which.CertificateSha256
            .Should().Be(new string('C', 64));
        vm.CanTestConnection.Should().BeTrue();
        vm.NextStepText.Should().Contain("测试");

        await vm.TestConnectionAsync();
        rpc.DeviceConnectionTestRequests.Should().ContainSingle();
        rpc.ReadDeviceInformationRequests.Should().BeEmpty();
        vm.TestSucceeded.Should().BeTrue();
        vm.NextStepText.Should().Contain("读取设备信息");
        vm.DeviceModel.Should().BeNull();

        await vm.ReadDeviceInformationCommand.ExecuteAsync(null);

        rpc.ReadDeviceInformationRequests.Should().ContainSingle();
        vm.DeviceModel.Should().Be("DS-K1T-Test");
        vm.FirmwareVersion.Should().Be("V3.7.Test");
        vm.DoorCount.Should().Be(1);
        vm.SupportedCommandsText.Should().Contain("open");
        vm.CurrentStateText.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Editing_existing_device_blocks_certificate_and_connection_actions_until_saved()
    {
        var existing = RecordingRpc.TrustedDevice();
        var rpc = new RecordingRpc { SaveDeviceResponse = existing };
        var vm = new DeviceConfigurationViewModel(rpc, AuthenticatedSession(), existing, _ => Task.CompletedTask);

        vm.SupportedCommandsText.Should().BeNull();
        vm.CurrentStateText.Should().BeNull();
        vm.HasUnsavedChanges.Should().BeFalse();
        vm.CanTestConnection.Should().BeTrue();

        vm.Address = "10.0.0.99";

        vm.HasUnsavedChanges.Should().BeTrue();
        vm.CanObserveCertificate.Should().BeFalse();
        vm.CanTestConnection.Should().BeFalse();
        vm.NextStepText.Should().Contain("保存设备");

        await vm.SaveAsync(string.Empty);

        vm.HasUnsavedChanges.Should().BeFalse();
        vm.CanObserveCertificate.Should().BeTrue();
    }

    private static DeviceConfigurationViewModel NewConfiguration(RecordingRpc rpc) =>
        new(rpc, AuthenticatedSession(), null, _ => Task.CompletedTask);

    private static SessionContext AuthenticatedSession()
    {
        var session = new SessionContext();
        session.Set("test-session-token", DateTimeOffset.UtcNow.AddMinutes(30));
        return session;
    }
}
