using DsControl.Desktop.Services;
using FluentAssertions;

namespace DsControl.Desktop.Tests.Services;

public sealed class SingleInstanceCoordinatorTests
{
    [Fact]
    public void Secondary_signals_primary_and_ownership_can_be_reacquired()
    {
        var instanceName = $"DsControl.Tests.{Guid.NewGuid():N}";
        using var activated = new ManualResetEventSlim();
        var primary = new SingleInstanceCoordinator(instanceName);
        primary.StartListening(activated.Set);
        bool? secondaryIsPrimary = null;
        Exception? secondaryFailure = null;

        var secondaryThread = new Thread(() =>
        {
            try
            {
                using var secondary = new SingleInstanceCoordinator(instanceName);
                secondaryIsPrimary = secondary.IsPrimary;
                secondary.SignalPrimary();
            }
            catch (Exception exception)
            {
                secondaryFailure = exception;
            }
        });
        secondaryThread.Start();

        secondaryThread.Join(TimeSpan.FromSeconds(3)).Should().BeTrue();
        secondaryFailure.Should().BeNull();
        primary.IsPrimary.Should().BeTrue();
        secondaryIsPrimary.Should().BeFalse();
        activated.Wait(
            TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken).Should().BeTrue();

        primary.Dispose();
        using var replacement = new SingleInstanceCoordinator(instanceName);

        replacement.IsPrimary.Should().BeTrue();
    }
}
