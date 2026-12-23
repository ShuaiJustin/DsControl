using DsControl.Core.Devices;
using DsControl.TestSupport.Devices;
using DsControl.TestSupport.Time;
using FluentAssertions;

namespace DsControl.Core.Tests.Devices;

public sealed class DeviceConfigurationServiceTests
{
    private const string TestPassword = "test-password-not-a-real-secret";
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 1, 0, 0, TimeSpan.Zero);

    public static TheoryData<DeviceConfigurationInput> InvalidConfigurations => new()
    {
        ValidInput() with { Id = Guid.Empty },
        ValidInput() with { Scheme = "http" },
        ValidInput() with { Scheme = "ftp" },
        ValidInput() with { Host = "user@controller.test" },
        ValidInput() with { Host = "controller.test/path" },
        ValidInput() with { Host = "controller.test?query=value" },
        ValidInput() with { Host = "controller.test#fragment" },
        ValidInput() with { Host = "controller.test.." },
        ValidInput() with { Host = "controller.test..." },
        ValidInput() with { Host = "." },
        ValidInput() with { Host = "invalid_host.test" },
        ValidInput() with { Port = 0 },
        ValidInput() with { Port = 65_536 },
        ValidInput() with { DoorNumber = 0 },
        ValidInput() with { Timeout = TimeSpan.FromSeconds(1) },
        ValidInput() with { Timeout = TimeSpan.FromSeconds(31) },
        ValidInput() with { Name = "" },
        ValidInput() with { Name = new string('n', 129) },
        ValidInput() with { Name = "controller\tname" },
        ValidInput() with { Name = $" {new string('n', 128)} " },
        ValidInput() with { Username = "" },
        ValidInput() with { Username = new string('u', 129) },
        ValidInput() with { Username = "operator\r\nadmin" },
        ValidInput() with { Username = "operator\0admin" },
        ValidInput() with { Username = $" {new string('u', 128)} " },
    };

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public async Task Save_rejects_invalid_configuration_without_side_effects(
        DeviceConfigurationInput input)
    {
        var fixture = new ConfigurationFixture();

        var result = await fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.InvalidInput);
        result.CredentialState.Should().Be(CredentialState.Unchanged);
        fixture.Store.FindCount.Should().Be(0);
        fixture.Store.UpsertCount.Should().Be(0);
        fixture.Credentials.WriteCount.Should().Be(0);
        AssertNoGatewayCalls(fixture.Gateway);
    }

    [Fact]
    public async Task Save_rejects_null_configuration_without_side_effects()
    {
        var fixture = new ConfigurationFixture();

        var result = await fixture.Service.SaveAsync(
            null!,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.InvalidInput);
        fixture.Store.FindCount.Should().Be(0);
        fixture.Store.UpsertCount.Should().Be(0);
        fixture.Credentials.WriteCount.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Save_rejects_empty_password_without_exposing_it(string password)
    {
        var fixture = new ConfigurationFixture();

        var result = await fixture.Service.SaveAsync(
            ValidInput(),
            password,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.InvalidInput);
        result.ToString().Should().NotContain("Password");
        fixture.Store.UpsertCount.Should().Be(0);
        fixture.Credentials.WriteCount.Should().Be(0);
    }

    [Fact]
    public async Task Existing_device_update_with_empty_password_preserves_credential()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var writesBeforeUpdate = fixture.Credentials.WriteCount;
        var deletesBeforeUpdate = fixture.Credentials.DeleteCount;
        var readsBeforeUpdate = fixture.Credentials.ReadCount;
        var target = $"DsControl/device/{fixture.DeviceId:D}";

        var result = await fixture.Service.SaveAsync(
            ValidInput() with
            {
                Id = fixture.DeviceId,
                Name = "Updated front controller",
                Host = "updated-controller.test",
            },
            string.Empty,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.CredentialState.Should().Be(CredentialState.Unchanged);
        result.Device!.Name.Should().Be("Updated front controller");
        result.Device.Address.Should().Be("updated-controller.test");
        fixture.Credentials.GetPassword(target).Should().Be(TestPassword);
        fixture.Credentials.WriteCount.Should().Be(writesBeforeUpdate);
        fixture.Credentials.DeleteCount.Should().Be(deletesBeforeUpdate);
        fixture.Credentials.ReadCount.Should().Be(readsBeforeUpdate + 1);
    }

    [Fact]
    public async Task Existing_device_update_with_empty_password_rejects_missing_credential()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var target = $"DsControl/device/{fixture.DeviceId:D}";
        await fixture.Credentials.DeleteAsync(target, TestContext.Current.CancellationToken);
        var readsBeforeUpdate = fixture.Credentials.ReadCount;
        var writesBeforeUpdate = fixture.Credentials.WriteCount;
        var deletesBeforeUpdate = fixture.Credentials.DeleteCount;
        var upsertsBeforeUpdate = fixture.Store.UpsertCount;

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId, Name = "Must not persist" },
            string.Empty,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.CredentialUnavailable);
        result.CredentialState.Should().Be(CredentialState.Unchanged);
        fixture.Store.UpsertCount.Should().Be(upsertsBeforeUpdate);
        fixture.Credentials.ReadCount.Should().Be(readsBeforeUpdate + 1);
        fixture.Credentials.WriteCount.Should().Be(writesBeforeUpdate);
        fixture.Credentials.DeleteCount.Should().Be(deletesBeforeUpdate);
    }

    [Fact]
    public async Task Existing_device_update_with_empty_password_maps_credential_read_failure()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        fixture.Credentials.ReadException = new InvalidOperationException("raw credential failure");
        var writesBeforeUpdate = fixture.Credentials.WriteCount;
        var deletesBeforeUpdate = fixture.Credentials.DeleteCount;
        var upsertsBeforeUpdate = fixture.Store.UpsertCount;

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId, Name = "Must not persist" },
            string.Empty,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        result.CredentialState.Should().Be(CredentialState.Unchanged);
        result.ToString().Should().NotContain("raw credential failure");
        fixture.Store.UpsertCount.Should().Be(upsertsBeforeUpdate);
        fixture.Credentials.WriteCount.Should().Be(writesBeforeUpdate);
        fixture.Credentials.DeleteCount.Should().Be(deletesBeforeUpdate);
    }

    [Fact]
    public async Task Missing_device_update_with_empty_password_is_rejected_without_side_effects()
    {
        var fixture = new ConfigurationFixture();

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = Guid.NewGuid() },
            string.Empty,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.InvalidInput);
        fixture.Store.UpsertCount.Should().Be(0);
        fixture.Credentials.ReadCount.Should().Be(0);
        fixture.Credentials.WriteCount.Should().Be(0);
        fixture.Credentials.DeleteCount.Should().Be(0);
    }

    [Fact]
    public async Task Save_rejects_overlong_password_without_side_effects()
    {
        var fixture = new ConfigurationFixture();

        var result = await fixture.Service.SaveAsync(
            ValidInput(),
            new string('p', 256),
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.InvalidInput);
        fixture.Store.UpsertCount.Should().Be(0);
        fixture.Credentials.WriteCount.Should().Be(0);
    }

    [Fact]
    public async Task Save_writes_password_only_to_credential_store_and_never_calls_gateway()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();

        var result = await fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.CredentialState.Should().Be(CredentialState.Committed);
        var maybeStored = fixture.Store.Get(input.Id);
        maybeStored.Should().NotBeNull();
        var stored = maybeStored!;
        stored.CredentialTarget.Should().Be($"DsControl/device/{input.Id:D}");
        stored.ToEndpoint().BaseUri.Should().Be(new Uri("https://controller.test/"));
        stored.ToString().Should().NotContain(TestPassword);
        result.ToString().Should().NotContain(TestPassword);
        fixture.Credentials.WrittenTargets.Should().ContainSingle()
            .Which.Should().Be(stored.CredentialTarget);
        AssertNoGatewayCalls(fixture.Gateway);
    }

    [Fact]
    public async Task Concurrent_create_only_saves_have_one_success_and_one_conflict()
    {
        var fixture = new ConfigurationFixture();
        var firstInput = ValidInput() with
        {
            Id = Guid.NewGuid(),
            Host = "first-controller.test",
            CreateOnly = true,
        };
        var secondInput = ValidInput() with
        {
            Id = Guid.NewGuid(),
            Host = "second-controller.test",
            CreateOnly = true,
        };

        var results = await Task.WhenAll(
            fixture.Service.SaveAsync(
                firstInput,
                "first-test-password",
                TestContext.Current.CancellationToken),
            fixture.Service.SaveAsync(
                secondInput,
                "second-test-password",
                TestContext.Current.CancellationToken));

        results.Should().ContainSingle(result => result.Succeeded);
        results.Should().ContainSingle(result =>
            result.Error == DeviceConfigurationError.DeviceConflict);
        fixture.Store.Devices.Should().ContainSingle();
        fixture.Credentials.WrittenTargets.Should().ContainSingle();
    }

    [Fact]
    public async Task Create_only_rejects_an_existing_visible_device_before_credential_write()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var input = ValidInput() with
        {
            Id = Guid.NewGuid(),
            Host = "second-controller.test",
            CreateOnly = true,
        };
        var writesBeforeConflict = fixture.Credentials.WriteCount;

        var result = await fixture.Service.SaveAsync(
            input,
            "second-test-password",
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.DeviceConflict);
        result.CredentialState.Should().Be(CredentialState.Unchanged);
        fixture.Credentials.WriteCount.Should().Be(writesBeforeConflict);
        fixture.Store.Get(input.Id).Should().BeNull();
    }

    [Fact]
    public async Task Device_store_conflict_removes_the_new_credential()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();
        fixture.Store.UpsertException = new DeviceStoreConflictException();

        var result = await fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.DeviceConflict);
        result.CredentialState.Should().Be(CredentialState.Restored);
        fixture.Credentials.GetPassword($"DsControl/device/{input.Id:D}").Should().BeNull();
        fixture.Credentials.DeletedTargets.Should().ContainSingle();
    }

    [Fact]
    public async Task Save_accepts_one_trailing_dns_root_dot_and_normalizes_it()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput() with { Host = "controller.test." };

        var result = await fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        fixture.Store.Get(input.Id)!.Address.Should().Be("controller.test");
    }

    [Fact]
    public async Task Save_removes_new_credential_when_configuration_persistence_fails()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");

        var result = await fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        result.CredentialState.Should().Be(CredentialState.Restored);
        fixture.Credentials.GetPassword($"DsControl/device/{input.Id:D}").Should().BeNull();
    }

    [Fact]
    public async Task Save_restores_existing_credential_when_configuration_persistence_fails()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var target = $"DsControl/device/{fixture.DeviceId:D}";
        const string replacementPassword = "replacement-test-secret";
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            replacementPassword,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        result.CredentialState.Should().Be(CredentialState.Restored);
        fixture.Credentials.GetPassword(target).Should().Be(TestPassword);
    }

    [Fact]
    public async Task Save_removes_new_credential_when_configuration_persistence_is_canceled()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();
        var upsertEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.UpsertHandler = async (_, cancellationToken) =>
        {
            upsertEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        using var cancellation = new CancellationTokenSource();
        var save = fixture.Service.SaveAsync(input, TestPassword, cancellation.Token);
        await upsertEntered.Task;

        cancellation.Cancel();

        await FluentActions.Awaiting(() => save).Should().ThrowAsync<OperationCanceledException>();
        fixture.Credentials.GetPassword($"DsControl/device/{input.Id:D}").Should().BeNull();
    }

    [Fact]
    public async Task Save_reports_unknown_when_restore_write_fails()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");
        fixture.Credentials.WriteExceptionOnCall = 3;
        fixture.Credentials.WriteException = new InvalidOperationException("restore failed");

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "replacement-test-secret",
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        result.CredentialState.Should().Be(CredentialState.Unknown);
        fixture.Credentials.WriteCanBeCanceledStates.Last().Should().BeTrue();
        fixture.Credentials.WriteCancellationStates.Last().Should().BeFalse();
        result.ToString().Should().NotContain("restore failed");
    }

    [Fact]
    public async Task Restore_timeout_quarantines_save_and_probe_until_late_success()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(30));
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");
        const string firstReplacement = "first-replacement-secret";
        const string finalReplacement = "final-replacement-secret";
        var canonicalTarget = $"DsControl/device/{fixture.DeviceId:D}";
        var restoreLatch = fixture.Credentials.SetWriteLatch(
            callNumber: 3,
            honorCancellation: false);
        DeviceConfigurationOperationResult firstResult;
        try
        {
            firstResult = await fixture.Service.SaveAsync(
                    ValidInput() with { Id = fixture.DeviceId },
                    firstReplacement,
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);
            fixture.Store.UpsertException = null;
            var readsBefore = fixture.Credentials.ReadCount;
            var writesBefore = fixture.Credentials.WriteCount;
            var deletesBefore = fixture.Credentials.DeleteCount;
            var upsertsBefore = fixture.Store.UpsertCount;
            var probeCallsBefore = fixture.Gateway.ProbeCount;

            var blockedSave = await fixture.Service.SaveAsync(
                    ValidInput() with { Id = fixture.DeviceId },
                    "blocked-replacement-secret",
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);
            var blockedProbe = await fixture.Service.ProbeAsync(
                    fixture.DeviceId,
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);

            firstResult.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            firstResult.CredentialState.Should().Be(CredentialState.Unknown);
            blockedSave.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            blockedSave.CredentialState.Should().Be(CredentialState.Unknown);
            blockedProbe.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            blockedProbe.CredentialState.Should().Be(CredentialState.Unknown);
            fixture.Credentials.ReadCount.Should().Be(readsBefore);
            fixture.Credentials.WriteCount.Should().Be(writesBefore);
            fixture.Credentials.DeleteCount.Should().Be(deletesBefore);
            fixture.Store.UpsertCount.Should().Be(upsertsBefore);
            fixture.Gateway.ProbeCount.Should().Be(probeCallsBefore);
        }
        finally
        {
            restoreLatch.Release();
        }

        await restoreLatch.WaitUntilCompletedAsync(TestContext.Current.CancellationToken);
        var committed = await fixture.Service.SaveAsync(
                ValidInput() with { Id = fixture.DeviceId },
                finalReplacement,
                TestContext.Current.CancellationToken)
            .WaitAsync(
                TimeSpan.FromMilliseconds(250),
                TestContext.Current.CancellationToken);

        firstResult!.CredentialState.Should().Be(CredentialState.Unknown);
        committed.Succeeded.Should().BeTrue();
        committed.CredentialState.Should().Be(CredentialState.Committed);
        fixture.Credentials.GetPassword(canonicalTarget).Should().Be(finalReplacement);
    }

    [Fact]
    public async Task Restore_timeout_late_fault_keeps_unknown_quarantine()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(30));
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");
        fixture.Credentials.WriteExceptionOnCall = 3;
        fixture.Credentials.WriteException = new InvalidOperationException(
            "late restore failure containing secret material");
        var restoreLatch = fixture.Credentials.SetWriteLatch(
            callNumber: 3,
            honorCancellation: false);
        try
        {
            var firstResult = await fixture.Service.SaveAsync(
                    ValidInput() with { Id = fixture.DeviceId },
                    "first-replacement-secret",
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);
            fixture.Store.UpsertException = null;

            firstResult.CredentialState.Should().Be(CredentialState.Unknown);
        }
        finally
        {
            restoreLatch.Release();
        }

        await restoreLatch.WaitUntilCompletedAsync(TestContext.Current.CancellationToken);
        var readsBefore = fixture.Credentials.ReadCount;
        var writesBefore = fixture.Credentials.WriteCount;
        var upsertsBefore = fixture.Store.UpsertCount;
        var probeCallsBefore = fixture.Gateway.ProbeCount;
        var blockedSave = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "blocked-replacement-secret",
            TestContext.Current.CancellationToken);
        var blockedProbe = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        blockedSave.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        blockedSave.CredentialState.Should().Be(CredentialState.Unknown);
        blockedProbe.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        blockedProbe.CredentialState.Should().Be(CredentialState.Unknown);
        blockedSave.ToString().Should().NotContain("late restore failure");
        fixture.Credentials.ReadCount.Should().Be(readsBefore);
        fixture.Credentials.WriteCount.Should().Be(writesBefore);
        fixture.Store.UpsertCount.Should().Be(upsertsBefore);
        fixture.Gateway.ProbeCount.Should().Be(probeCallsBefore);
    }

    [Fact]
    public async Task Save_reports_cleanup_required_when_new_credential_delete_fails()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");
        fixture.Credentials.DeleteException = new InvalidOperationException("delete failed");

        var result = await fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        result.CredentialState.Should().Be(CredentialState.CleanupRequired);
        fixture.Credentials.DeleteCanBeCanceledStates.Should().ContainSingle().Which.Should().BeTrue();
        fixture.Credentials.DeleteCancellationStates.Should().ContainSingle().Which.Should().BeFalse();
        result.ToString().Should().NotContain("delete failed");
    }

    [Fact]
    public async Task Rollback_delete_timeout_quarantines_until_late_success()
    {
        var fixture = new ConfigurationFixture();
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(30));
        var input = ValidInput();
        fixture.Store.UpsertException = new InvalidOperationException("storage failed");
        var deleteLatch = fixture.Credentials.SetDeleteLatch(
            callNumber: 1,
            honorCancellation: false);
        DeviceConfigurationOperationResult firstResult;
        try
        {
            firstResult = await fixture.Service.SaveAsync(
                    input,
                    TestPassword,
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);

            fixture.Store.UpsertException = null;
            var readsBefore = fixture.Credentials.ReadCount;
            var writesBefore = fixture.Credentials.WriteCount;
            var deletesBefore = fixture.Credentials.DeleteCount;
            var upsertsBefore = fixture.Store.UpsertCount;
            var probeCallsBefore = fixture.Gateway.ProbeCount;
            var blockedSave = await fixture.Service.SaveAsync(
                input,
                "blocked-replacement-secret",
                TestContext.Current.CancellationToken);
            var blockedProbe = await fixture.Service.ProbeAsync(
                input.Id,
                TestContext.Current.CancellationToken);

            firstResult.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            firstResult.CredentialState.Should().Be(CredentialState.CleanupRequired);
            blockedSave.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            blockedSave.CredentialState.Should().Be(CredentialState.CleanupRequired);
            blockedProbe.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            blockedProbe.CredentialState.Should().Be(CredentialState.CleanupRequired);
            fixture.Credentials.ReadCount.Should().Be(readsBefore);
            fixture.Credentials.WriteCount.Should().Be(writesBefore);
            fixture.Credentials.DeleteCount.Should().Be(deletesBefore);
            fixture.Store.UpsertCount.Should().Be(upsertsBefore);
            fixture.Gateway.ProbeCount.Should().Be(probeCallsBefore);
        }
        finally
        {
            deleteLatch.Release();
        }

        await deleteLatch.WaitUntilCompletedAsync(TestContext.Current.CancellationToken);
        var committed = await fixture.Service.SaveAsync(
            input,
            "final-replacement-secret",
            TestContext.Current.CancellationToken);

        firstResult!.CredentialState.Should().Be(CredentialState.CleanupRequired);
        committed.Succeeded.Should().BeTrue();
        committed.CredentialState.Should().Be(CredentialState.Committed);
    }

    [Fact]
    public async Task Cancellation_preserves_operation_canceled_semantics_when_cleanup_fails()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();
        var upsertEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.UpsertHandler = async (_, cancellationToken) =>
        {
            upsertEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        fixture.Credentials.DeleteException = new InvalidOperationException("delete failed");
        using var cancellation = new CancellationTokenSource();
        var save = fixture.Service.SaveAsync(input, TestPassword, cancellation.Token);
        await upsertEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        cancellation.Cancel();
        var thrown = await FluentActions.Awaiting(() => save)
            .Should().ThrowAsync<DeviceCredentialRecoveryCanceledException>();

        thrown.Which.CredentialState.Should().Be(CredentialState.CleanupRequired);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
        thrown.Which.Message.Should().NotContain("delete failed");
        fixture.Credentials.DeleteCancellationStates.Should().ContainSingle().Which.Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_hard_times_out_noncooperative_recovery()
    {
        var fixture = new ConfigurationFixture();
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(30));
        var input = ValidInput();
        var upsertEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.UpsertHandler = async (_, cancellationToken) =>
        {
            upsertEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        var deleteLatch = fixture.Credentials.SetDeleteLatch(
            callNumber: 1,
            honorCancellation: false);
        using var cancellation = new CancellationTokenSource();
        var save = fixture.Service.SaveAsync(input, TestPassword, cancellation.Token);
        await upsertEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        cancellation.Cancel();
        DeviceCredentialRecoveryCanceledException exception;
        try
        {
            exception = (await FluentActions.Awaiting(() => save)
                    .Should().ThrowAsync<DeviceCredentialRecoveryCanceledException>()
                    .WaitAsync(
                        TimeSpan.FromMilliseconds(250),
                        TestContext.Current.CancellationToken))
                .Which;

            exception.CredentialState.Should().Be(CredentialState.CleanupRequired);
            exception.CancellationToken.Should().Be(cancellation.Token);
            exception.InnerException.Should().BeNull();
            exception.ToString().Should().NotContain(TestPassword);
            fixture.Store.UpsertHandler = null;
            var readsBefore = fixture.Credentials.ReadCount;
            var writesBefore = fixture.Credentials.WriteCount;
            var deletesBefore = fixture.Credentials.DeleteCount;
            var upsertsBefore = fixture.Store.UpsertCount;
            var probeCallsBefore = fixture.Gateway.ProbeCount;
            var blockedSave = await fixture.Service.SaveAsync(
                input,
                "blocked-replacement-secret",
                TestContext.Current.CancellationToken);
            var blockedProbe = await fixture.Service.ProbeAsync(
                input.Id,
                TestContext.Current.CancellationToken);

            blockedSave.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            blockedSave.CredentialState.Should().Be(CredentialState.CleanupRequired);
            blockedProbe.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
            blockedProbe.CredentialState.Should().Be(CredentialState.CleanupRequired);
            fixture.Credentials.ReadCount.Should().Be(readsBefore);
            fixture.Credentials.WriteCount.Should().Be(writesBefore);
            fixture.Credentials.DeleteCount.Should().Be(deletesBefore);
            fixture.Store.UpsertCount.Should().Be(upsertsBefore);
            fixture.Gateway.ProbeCount.Should().Be(probeCallsBefore);
        }
        finally
        {
            deleteLatch.Release();
        }

        await deleteLatch.WaitUntilCompletedAsync(TestContext.Current.CancellationToken);
        exception!.CredentialState.Should().Be(CredentialState.CleanupRequired);
    }

    [Fact]
    public async Task Cancellation_reports_unknown_when_restore_write_fails()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var upsertEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.UpsertHandler = async (_, cancellationToken) =>
        {
            upsertEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        fixture.Credentials.WriteExceptionOnCall = 3;
        fixture.Credentials.WriteException = new InvalidOperationException("restore failed");
        using var cancellation = new CancellationTokenSource();
        var save = fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "replacement-test-secret",
            cancellation.Token);
        await upsertEntered.Task.WaitAsync(TestContext.Current.CancellationToken);

        cancellation.Cancel();
        var thrown = await FluentActions.Awaiting(() => save)
            .Should().ThrowAsync<DeviceCredentialRecoveryCanceledException>();

        thrown.Which.CredentialState.Should().Be(CredentialState.Unknown);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
        thrown.Which.InnerException.Should().BeNull();
        thrown.Which.ToString().Should().NotContain("restore failed");
    }

    [Fact]
    public async Task Save_migrates_safely_owned_legacy_credential_target()
    {
        var fixture = new ConfigurationFixture();
        var legacyTarget = $"DsControl/device/{fixture.DeviceId:B}";
        SeedExistingConfiguration(fixture, legacyTarget);

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "replacement-test-secret",
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.CredentialState.Should().Be(CredentialState.Committed);
        fixture.Store.Get(fixture.DeviceId)!.CredentialTarget.Should().Be(
            $"DsControl/device/{fixture.DeviceId:D}");
        fixture.Credentials.GetPassword(legacyTarget).Should().BeNull();
        fixture.Credentials.DeletedTargets.Should().ContainSingle().Which.Should().Be(legacyTarget);
        fixture.Credentials.DeleteCanBeCanceledStates.Should().ContainSingle().Which.Should().BeTrue();
        fixture.Credentials.DeleteCancellationStates.Should().ContainSingle().Which.Should().BeFalse();
    }

    [Fact]
    public async Task Save_reports_cleanup_required_when_legacy_target_delete_fails()
    {
        var fixture = new ConfigurationFixture();
        var legacyTarget = $"DsControl/device/{fixture.DeviceId:B}";
        SeedExistingConfiguration(fixture, legacyTarget);
        fixture.Credentials.DeleteException = new InvalidOperationException("delete failed");

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "replacement-test-secret",
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.CredentialState.Should().Be(CredentialState.CleanupRequired);
        fixture.Credentials.GetPassword(legacyTarget).Should().Be(TestPassword);
        fixture.Store.Get(fixture.DeviceId)!.CredentialTarget.Should().Be(
            $"DsControl/device/{fixture.DeviceId:D}");
    }

    [Fact]
    public async Task Save_hard_times_out_noncooperative_legacy_cleanup_delete()
    {
        var fixture = new ConfigurationFixture();
        fixture.RebuildService(TimeProvider.System, TimeSpan.FromMilliseconds(30));
        var legacyTarget = $"DsControl/device/{fixture.DeviceId:B}";
        SeedExistingConfiguration(fixture, legacyTarget);
        var deleteLatch = fixture.Credentials.SetDeleteLatch(
            callNumber: 1,
            honorCancellation: false);
        DeviceConfigurationOperationResult result;
        try
        {
            result = await fixture.Service.SaveAsync(
                    ValidInput() with { Id = fixture.DeviceId },
                    "replacement-test-secret",
                    TestContext.Current.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(250),
                    TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeTrue();
            result.CredentialState.Should().Be(CredentialState.CleanupRequired);
            fixture.Store.Get(fixture.DeviceId)!.CredentialTarget.Should().Be(
                $"DsControl/device/{fixture.DeviceId:D}");
        }
        finally
        {
            deleteLatch.Release();
        }

        await deleteLatch.WaitUntilCompletedAsync(TestContext.Current.CancellationToken);
        result!.CredentialState.Should().Be(CredentialState.CleanupRequired);
    }

    [Fact]
    public async Task Save_never_deletes_unowned_legacy_target_and_reports_cleanup_required()
    {
        var fixture = new ConfigurationFixture();
        const string unownedTarget = "unrelated-credential-target";
        SeedExistingConfiguration(fixture, unownedTarget);

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "replacement-test-secret",
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.CredentialState.Should().Be(CredentialState.CleanupRequired);
        fixture.Credentials.DeleteCount.Should().Be(0);
        fixture.Credentials.GetPassword(unownedTarget).Should().Be(TestPassword);
    }

    [Fact]
    public async Task Save_does_not_overwrite_conflicting_canonical_credential()
    {
        var fixture = new ConfigurationFixture();
        var legacyTarget = $"DsControl/device/{fixture.DeviceId:B}";
        var canonicalTarget = $"DsControl/device/{fixture.DeviceId:D}";
        SeedExistingConfiguration(fixture, legacyTarget);
        fixture.Credentials.Seed(canonicalTarget, "existing-canonical-secret");

        var result = await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            "replacement-test-secret",
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.CredentialConflict);
        result.CredentialState.Should().Be(CredentialState.Unknown);
        fixture.Credentials.GetPassword(canonicalTarget).Should().Be(
            "existing-canonical-secret");
        fixture.Credentials.WriteCount.Should().Be(0);
        fixture.Credentials.DeleteCount.Should().Be(0);
        fixture.Store.UpsertCount.Should().Be(0);
    }

    [Fact]
    public async Task Save_does_not_overwrite_orphaned_canonical_credential_for_new_device()
    {
        var fixture = new ConfigurationFixture();
        var input = ValidInput();
        var canonicalTarget = $"DsControl/device/{input.Id:D}";
        fixture.Credentials.Seed(canonicalTarget, "existing-canonical-secret");

        var result = await fixture.Service.SaveAsync(
            input,
            "replacement-test-secret",
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.CredentialConflict);
        result.CredentialState.Should().Be(CredentialState.Unknown);
        fixture.Credentials.GetPassword(canonicalTarget).Should().Be(
            "existing-canonical-secret");
        fixture.Credentials.WriteCount.Should().Be(0);
        fixture.Credentials.DeleteCount.Should().Be(0);
        fixture.Store.UpsertCount.Should().Be(0);
    }

    [Fact]
    public async Task Observe_certificate_uses_only_tls_observation_and_remembers_current_endpoint()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('B', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        var credentialReadsBefore = fixture.Credentials.ReadCount;

        var result = await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.FingerprintSha256.Should().Be(fingerprint);
        fixture.Gateway.ObserveCount.Should().Be(1);
        fixture.Gateway.ProbeCount.Should().Be(0);
        fixture.Gateway.ExecuteCount.Should().Be(0);
        fixture.Credentials.ReadCount.Should().Be(credentialReadsBefore);
    }

    [Fact]
    public async Task Trust_accepts_only_exact_most_recent_observation_for_same_current_endpoint()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('C', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        var wrong = await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint.ToLowerInvariant(),
            TestContext.Current.CancellationToken);
        var trusted = await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        wrong.Succeeded.Should().BeFalse();
        wrong.Error.Should().Be(DeviceConfigurationError.CertificateObservationMismatch);
        trusted.Succeeded.Should().BeTrue();
        fixture.Store.Get(fixture.DeviceId)!.TrustedCertificateSha256.Should().Be(fingerprint);
    }

    [Fact]
    public async Task Failed_new_observation_invalidates_previous_observation()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('F', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult("invalid-fingerprint");

        var failedObservation = await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        var staleTrust = await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        failedObservation.Error.Should().Be(
            DeviceConfigurationError.CertificateObservationInvalid);
        staleTrust.Error.Should().Be(
            DeviceConfigurationError.CertificateObservationRequired);
    }

    [Fact]
    public async Task Device_lookup_failure_during_observe_invalidates_previous_observation()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('1', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        fixture.Store.FindException = new InvalidOperationException("storage failed");

        var failedObservation = await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        fixture.Store.FindException = null;
        var staleTrust = await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);
        var probe = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        failedObservation.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        staleTrust.Error.Should().Be(
            DeviceConfigurationError.CertificateObservationRequired);
        probe.Error.Should().Be(DeviceConfigurationError.CertificateNotTrusted);
    }

    [Fact]
    public async Task Cancellation_after_observe_lock_acquisition_invalidates_previous_observation()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('2', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        var findEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.FindHandler = async (_, cancellationToken) =>
        {
            findEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };
        using var cancellation = new CancellationTokenSource();
        var observation = fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            cancellation.Token);
        await findEntered.Task;

        cancellation.Cancel();
        await FluentActions.Awaiting(() => observation)
            .Should().ThrowAsync<OperationCanceledException>();
        fixture.Store.FindHandler = null;
        var staleTrust = await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);
        var probe = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        staleTrust.Error.Should().Be(
            DeviceConfigurationError.CertificateObservationRequired);
        probe.Error.Should().Be(DeviceConfigurationError.CertificateNotTrusted);
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_observe_lock_keeps_current_observation()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('3', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        var findEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFind = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.FindHandler = async (deviceId, _) =>
        {
            findEntered.TrySetResult();
            await releaseFind.Task;
            return fixture.Store.Get(deviceId);
        };
        var trust = fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);
        await findEntered.Task;
        using var cancellation = new CancellationTokenSource();
        var waitingObservation = fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            cancellation.Token);

        cancellation.Cancel();
        await FluentActions.Awaiting(() => waitingObservation)
            .Should().ThrowAsync<OperationCanceledException>();
        releaseFind.TrySetResult();
        var trustResult = await trust;
        fixture.Store.FindHandler = null;

        trustResult.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task Endpoint_change_invalidates_old_observation_and_trust()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('D', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        var changed = ValidInput() with
        {
            Id = fixture.DeviceId,
            Port = 8443,
        };
        await fixture.Service.SaveAsync(
            changed,
            TestPassword,
            TestContext.Current.CancellationToken);
        var staleTrust = await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        staleTrust.Succeeded.Should().BeFalse();
        staleTrust.Error.Should().Be(DeviceConfigurationError.CertificateObservationRequired);
        fixture.Store.Get(fixture.DeviceId)!.TrustedCertificateSha256.Should().BeNull();
    }

    [Fact]
    public async Task Probe_requires_matching_observed_and_trusted_certificate_before_reading_password()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var credentialReadsBefore = fixture.Credentials.ReadCount;

        var result = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.CertificateNotTrusted);
        fixture.Credentials.ReadCount.Should().Be(credentialReadsBefore);
        fixture.Gateway.ProbeCount.Should().Be(0);
    }

    [Fact]
    public async Task Successful_probe_persists_non_secret_identity_capabilities_and_connection_time()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('E', 64);
        var identity = new DeviceIdentity("safe-model", "safe-firmware", 2);
        var capabilities = new DeviceCapabilities(
            true,
            false,
            new HashSet<string>(StringComparer.Ordinal) { "open", "close" });
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        fixture.Gateway.ProbeHandler = (_, _, _) => Task.FromResult((identity, capabilities));
        var credentialReadsBefore = fixture.Credentials.ReadCount;
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        var result = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        fixture.Gateway.ProbeCount.Should().Be(1);
        fixture.Credentials.ReadCount.Should().Be(credentialReadsBefore + 1);
        var stored = fixture.Store.Get(fixture.DeviceId)!;
        stored.Identity.Should().Be(identity);
        stored.Capabilities.Should().BeEquivalentTo(capabilities);
        stored.LastConnectedAt.Should().Be(Now);
        stored.ToString().Should().NotContain(TestPassword);
    }

    [Fact]
    public async Task Probe_rejects_empty_gateway_identity_with_stable_error()
    {
        var fixture = await SavedFixtureAsync(TestContext.Current.CancellationToken);
        var fingerprint = new string('A', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        fixture.Gateway.ProbeHandler = (_, _, _) => Task.FromResult((
            (DeviceIdentity)null!,
            new DeviceCapabilities(
                true,
                false,
                new HashSet<string>(StringComparer.Ordinal))));
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        var result = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.GatewayUnavailable);
    }

    [Fact]
    public async Task Probe_rejects_configuration_for_door_beyond_device_door_count()
    {
        var fixture = new ConfigurationFixture();
        await fixture.Service.SaveAsync(
            ValidInput() with
            {
                Id = fixture.DeviceId,
                DoorNumber = 2,
            },
            TestPassword,
            TestContext.Current.CancellationToken);
        var fingerprint = new string('B', 64);
        fixture.Gateway.ObserveHandler = (_, _) => Task.FromResult(fingerprint);
        fixture.Gateway.ProbeHandler = (_, _, _) => Task.FromResult((
            new DeviceIdentity("model", "firmware", 1),
            new DeviceCapabilities(
                true,
                false,
                new HashSet<string>(StringComparer.Ordinal))));
        await fixture.Service.ObserveCertificateAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);
        await fixture.Service.TrustObservedCertificateAsync(
            fixture.DeviceId,
            fingerprint,
            TestContext.Current.CancellationToken);

        var result = await fixture.Service.ProbeAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        result.Error.Should().Be(DeviceConfigurationError.GatewayUnavailable);
        fixture.Store.Get(fixture.DeviceId)!.Identity.Should().BeNull();
    }

    [Fact]
    public async Task Dependency_failures_return_stable_error_without_raw_exception_or_password()
    {
        var fixture = new ConfigurationFixture();
        const string rawFailure = "raw failure containing credential material";
        fixture.Credentials.WriteException = new InvalidOperationException(rawFailure);

        var result = await fixture.Service.SaveAsync(
            ValidInput(),
            TestPassword,
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(DeviceConfigurationError.StorageUnavailable);
        result.CredentialState.Should().Be(CredentialState.Unknown);
        result.ToString().Should().NotContain(rawFailure);
        result.ToString().Should().NotContain(TestPassword);
    }

    [Fact]
    public async Task Save_waits_for_shared_device_operation_lock()
    {
        var fixture = new ConfigurationFixture();
        var operationLock = new DeviceOperationLock();
        fixture.RebuildService(operationLock: operationLock);
        var input = ValidInput() with { Id = fixture.DeviceId };
        var held = await operationLock.AcquireAsync(
            fixture.DeviceId,
            TestContext.Current.CancellationToken);

        var save = fixture.Service.SaveAsync(
            input,
            TestPassword,
            TestContext.Current.CancellationToken);
        await Task.Yield();

        save.IsCompleted.Should().BeFalse();
        fixture.Credentials.WriteCount.Should().Be(0);

        await held.DisposeAsync();
        (await save).Succeeded.Should().BeTrue();
    }

    private static DeviceConfigurationInput ValidInput() => new(
        Guid.NewGuid(),
        "Test controller",
        "https",
        "controller.test",
        443,
        1,
        "operator",
        TimeSpan.FromSeconds(8),
        true);

    private static void SeedExistingConfiguration(
        ConfigurationFixture fixture,
        string credentialTarget)
    {
        fixture.Store.Seed(new DeviceConfiguration(
            fixture.DeviceId,
            "Test controller",
            "https",
            "controller.test",
            443,
            "operator",
            credentialTarget,
            1,
            TimeSpan.FromSeconds(8),
            null,
            null,
            null,
            true,
            null));
        fixture.Credentials.Seed(credentialTarget, TestPassword);
    }

    private static async Task<ConfigurationFixture> SavedFixtureAsync(
        CancellationToken cancellationToken)
    {
        var fixture = new ConfigurationFixture();
        await fixture.Service.SaveAsync(
            ValidInput() with { Id = fixture.DeviceId },
            TestPassword,
            cancellationToken);
        return fixture;
    }

    private static void AssertNoGatewayCalls(HikvisionGatewayDouble gateway)
    {
        gateway.ObserveCount.Should().Be(0);
        gateway.ProbeCount.Should().Be(0);
        gateway.GetStatusCount.Should().Be(0);
        gateway.ExecuteCount.Should().Be(0);
    }

    private sealed class ConfigurationFixture
    {
        public Guid DeviceId { get; } = Guid.NewGuid();

        public DeviceStoreDouble Store { get; } = new();

        public DeviceCredentialStoreDouble Credentials { get; } = new();

        public HikvisionGatewayDouble Gateway { get; } = new();

        public DeviceConfigurationService Service { get; private set; } = null!;

        public ConfigurationFixture()
        {
            RebuildService();
        }

        public void RebuildService(
            TimeProvider? timeProvider = null,
            TimeSpan? credentialRecoveryTimeout = null,
            DeviceOperationLock? operationLock = null) =>
            Service = new DeviceConfigurationService(
                Store,
                Credentials,
                Gateway,
                timeProvider ?? new FakeTimeProvider(Now),
                credentialRecoveryTimeout,
                operationLock);
    }
}
