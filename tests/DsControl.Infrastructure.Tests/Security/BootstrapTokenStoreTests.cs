using DsControl.Infrastructure.Security;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.Security;

public sealed class BootstrapTokenStoreTests
{
    [Fact]
    public async Task Provisioned_credential_matches_only_the_written_value()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = TempPath();
        try
        {
            var store = new FileBootstrapTokenStore(path);

            await store.EnsureTrustedAsync(cancellationToken);

            var token = File.ReadAllText(path);
            token.Should().HaveLength(64);
            store.Matches(token).Should().BeTrue();
            store.Matches($" {token} ").Should().BeTrue();
            store.Matches(token.ToLowerInvariant()).Should().BeFalse();
            store.Matches("not-the-token").Should().BeFalse();
            store.Matches(string.Empty).Should().BeFalse();
            store.Matches(null).Should().BeFalse();
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task A_credential_that_predates_provisioning_is_replaced_not_adopted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = TempPath();
        try
        {
            // An attacker with write access before the service ever secured the directory
            // could plant a value they know; provisioning must overwrite it.
            await File.WriteAllTextAsync(path, "attacker-known-value", cancellationToken);
            var store = new FileBootstrapTokenStore(path);

            var trusted = await store.EnsureTrustedAsync(cancellationToken);

            trusted.Should().BeFalse();
            File.ReadAllText(path).Should().NotBe("attacker-known-value");
            store.Matches("attacker-known-value").Should().BeFalse();
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task Repeated_provisioning_within_one_process_keeps_the_credential()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = TempPath();
        try
        {
            var store = new FileBootstrapTokenStore(path);
            await store.EnsureTrustedAsync(cancellationToken);
            var first = File.ReadAllText(path);

            var second = await store.EnsureTrustedAsync(cancellationToken);

            second.Should().BeTrue();
            File.ReadAllText(path).Should().Be(first);
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task A_new_process_regenerates_the_credential_from_disk()
    {
        // Across a service restart the in-memory trust anchor is gone; the file store must
        // treat the on-disk value as untrusted and rotate it, exactly like a planted file.
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = TempPath();
        try
        {
            var first = new FileBootstrapTokenStore(path);
            var trustedFirst = await first.EnsureTrustedAsync(cancellationToken);
            var firstToken = File.ReadAllText(path);

            var second = new FileBootstrapTokenStore(path);
            var trustedSecond = await second.EnsureTrustedAsync(cancellationToken);

            trustedFirst.Should().BeFalse();
            trustedSecond.Should().BeFalse();
            File.ReadAllText(path).Should().NotBe(firstToken);
            second.Matches(firstToken).Should().BeFalse();
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task Deleted_credential_no_longer_matches()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = TempPath();
        var store = new FileBootstrapTokenStore(path);
        await store.EnsureTrustedAsync(cancellationToken);
        var token = File.ReadAllText(path);

        store.Delete();

        File.Exists(path).Should().BeFalse();
        store.Matches(token).Should().BeFalse();
        // Deleting twice must stay harmless: provisioning may run again after a restart.
        store.Delete();
    }

    private static string TempPath() => Path.Combine(
        Path.GetTempPath(),
        $"DsControl.Bootstrap-{Guid.NewGuid():N}.token");

    private static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
