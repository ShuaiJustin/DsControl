using System.Runtime.ExceptionServices;
using DsControl.Infrastructure.Security;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Security;

public sealed class WindowsCredentialStoreTests
{
    private const int MaximumCredentialBlobSize = 5 * 512;

    [Theory]
    [InlineData(null, "username", "password")]
    [InlineData("", "username", "password")]
    [InlineData("   ", "username", "password")]
    [InlineData("target", null, "password")]
    [InlineData("target", "", "password")]
    [InlineData("target", "\t", "password")]
    [InlineData("target", "username", null)]
    [InlineData("target", "username", "")]
    [InlineData("target", "username", "\r\n")]
    public async Task Write_rejects_blank_inputs(
        string? target,
        string? username,
        string? password)
    {
        var store = new WindowsCredentialStore();

        var act = () => store.WriteAsync(
            target!,
            username!,
            password!,
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Read_rejects_blank_targets(string? target)
    {
        var store = new WindowsCredentialStore();

        var act = () => store.ReadPasswordAsync(
            target!,
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Delete_rejects_blank_targets(string? target)
    {
        var store = new WindowsCredentialStore();

        var act = () => store.DeleteAsync(
            target!,
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Operations_honor_cancellation_before_validation_or_native_calls()
    {
        var store = new WindowsCredentialStore();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var write = () => store.WriteAsync("", "", "", cancellation.Token);
        var read = () => store.ReadPasswordAsync("", cancellation.Token);
        var delete = () => store.DeleteAsync("", cancellation.Token);

        await write.Should().ThrowAsync<OperationCanceledException>();
        await read.Should().ThrowAsync<OperationCanceledException>();
        await delete.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Write_rejects_oversized_utf16_blob_before_native_access()
    {
        var store = new WindowsCredentialStore();
        var oversizedPassword = new string('p', (MaximumCredentialBlobSize / sizeof(char)) + 1);
        var target = $"DsControl.Tests/{Guid.NewGuid():N}";

        var act = () => store.WriteAsync(
            target,
            "username",
            oversizedPassword,
            TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        exception.Which.ParamName.Should().Be("password");
        exception.Which.Message.Should().NotContain(oversizedPassword);
    }

    [Fact]
    public async Task Valid_operations_are_rejected_on_non_windows_platforms()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new WindowsCredentialStore();
        var target = $"DsControl.Tests/{Guid.NewGuid():N}";

        var write = () => store.WriteAsync(target, "username", "password", CancellationToken.None);
        var read = () => store.ReadPasswordAsync(target, CancellationToken.None);
        var delete = () => store.DeleteAsync(target, CancellationToken.None);

        await write.Should().ThrowAsync<PlatformNotSupportedException>();
        await read.Should().ThrowAsync<PlatformNotSupportedException>();
        await delete.Should().ThrowAsync<PlatformNotSupportedException>();
    }

    [Fact]
    public async Task Write_read_overwrite_and_delete_round_trip_unicode_passwords()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new WindowsCredentialStore();
        var target = $"DsControl.Tests/{Guid.NewGuid():N}";
        var cancellationToken = TestContext.Current.CancellationToken;
        ExceptionDispatchInfo? primaryFailure = null;

        try
        {
            try
            {
                await store.DeleteAsync(target, cancellationToken);

                await store.WriteAsync(
                    target,
                    "DsControl-Test-User",
                    "P\u0101ss-\u5bc6\u7801-\U0001F512",
                    cancellationToken);
                (await store.ReadPasswordAsync(target, cancellationToken))
                    .Should().Be("P\u0101ss-\u5bc6\u7801-\U0001F512");

                await store.WriteAsync(
                    target,
                    "DsControl-Test-User",
                    "N\u00e9w-\u5bc6\u7801-\U0001F511",
                    cancellationToken);
                (await store.ReadPasswordAsync(target, cancellationToken))
                    .Should().Be("N\u00e9w-\u5bc6\u7801-\U0001F511");

                var maximumPassword = new string(
                    'm',
                    MaximumCredentialBlobSize / sizeof(char));
                await store.WriteAsync(
                    target,
                    "DsControl-Test-User",
                    maximumPassword,
                    cancellationToken);
                (await store.ReadPasswordAsync(target, cancellationToken))
                    .Should().Be(maximumPassword);

                await store.DeleteAsync(target, cancellationToken);
                (await store.ReadPasswordAsync(target, cancellationToken)).Should().BeNull();
                await store.DeleteAsync(target, cancellationToken);
            }
            catch (Exception exception)
            {
                primaryFailure = ExceptionDispatchInfo.Capture(exception);
            }
        }
        finally
        {
            ExceptionDispatchInfo? cleanupFailure = null;
            try
            {
                await store.DeleteAsync(target, CancellationToken.None);
                (await store.ReadPasswordAsync(target, CancellationToken.None)).Should().BeNull();
            }
            catch (Exception exception)
            {
                cleanupFailure = ExceptionDispatchInfo.Capture(exception);
            }

            if (primaryFailure is not null && cleanupFailure is not null)
            {
                throw new AggregateException(
                    primaryFailure.SourceException,
                    cleanupFailure.SourceException);
            }

            if (cleanupFailure is not null)
            {
                cleanupFailure.Throw();
            }

            if (primaryFailure is not null)
            {
                primaryFailure.Throw();
            }
        }
    }
}
