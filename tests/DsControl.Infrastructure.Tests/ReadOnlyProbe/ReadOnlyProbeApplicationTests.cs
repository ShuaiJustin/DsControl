using DsControl.FakeDevice;
using DsControl.ReadOnlyProbe;
using DsControl.Infrastructure.Isapi.Plans;
using FluentAssertions;

namespace DsControl.Infrastructure.Tests.ReadOnlyProbe;

public sealed class ReadOnlyProbeApplicationTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void Door_one_accepts_unassigned_or_template_one(
        int templateNumber,
        bool expected)
    {
        ReadOnlyProbeApplication.IsCompatibleDoorAssignment(
                new DoorStatusPlan(1, templateNumber != 0, templateNumber))
            .Should().Be(expected);
    }

    [Fact]
    public void Device_text_is_bounded_and_terminal_control_characters_are_removed()
    {
        var value = "model\u001b[31m\r\n" + new string('x', 300);

        var sanitized = ReadOnlyProbeApplication.SanitizeDeviceValue(value);

        sanitized.Should().NotContain("\u001b");
        sanitized.Should().NotContain("\r");
        sanitized.Should().NotContain("\n");
        sanitized.Length.Should().BeLessThanOrEqualTo(256);
    }

    [Fact]
    public async Task Command_line_arguments_are_rejected_before_environment_is_read()
    {
        var environmentReadCount = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new ReadOnlyProbeApplication(
            _ =>
            {
                environmentReadCount++;
                return null;
            },
            output,
            error);

        var exitCode = await application.RunAsync(
            ["--password=must-not-be-accepted"],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(2);
        environmentReadCount.Should().Be(0);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("environment variables");
        error.ToString().Should().NotContain("must-not-be-accepted");
    }

    [Fact]
    public async Task Missing_environment_is_reported_without_echoing_available_secret_values()
    {
        const string secret = "private-environment-password";
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DSCONTROL_DEVICE_URL"] = null,
            ["DSCONTROL_DEVICE_USER"] = "admin",
            ["DSCONTROL_DEVICE_PASSWORD"] = secret
        };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new ReadOnlyProbeApplication(
            name => environment.GetValueOrDefault(name),
            output,
            error);

        var exitCode = await application.RunAsync(
            [],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(2);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("DSCONTROL_DEVICE_URL");
        error.ToString().Should().NotContain(secret);
    }

    [Fact]
    public async Task Successful_probe_uses_only_read_only_gets_and_redacts_the_password()
    {
        await using var host = await FakeDeviceHost.StartAsync(
            FakeDeviceMode.Success,
            TestContext.Current.CancellationToken);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DSCONTROL_DEVICE_URL"] = host.BaseUri.ToString(),
            ["DSCONTROL_DEVICE_USER"] = FakeDeviceState.Username,
            ["DSCONTROL_DEVICE_PASSWORD"] = FakeDeviceState.Password
        };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var application = new ReadOnlyProbeApplication(
            name => environment.GetValueOrDefault(name),
            output,
            error);

        var exitCode = await application.RunAsync(
            [],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        error.ToString().Should().BeEmpty();
        output.ToString().Should().Contain("DS-K1T341BMW");
        output.ToString().Should().Contain("V3.7.20");
        output.ToString().Should().Contain("TLS");
        output.ToString().Should().Contain(host.FingerprintSha256);
        output.ToString().Should().Contain("alwaysOpen");
        output.ToString().Should().Contain("Plan number range: 1-1");
        output.ToString().Should().Contain("Maximum segments/day: 8");
        output.ToString().Should().Contain("Supported plan states: invalid, normal, remainClosed, remainOpen");
        output.ToString().Should().Contain("Plan template: 1");
        output.ToString().Should().Contain("Door assignment: door 1, template 1");
        output.ToString().Should().NotContain(FakeDeviceState.Password);
        host.State.AuthenticatedRequestCount.Should().Be(10);
        host.State.PutAttemptCount.Should().Be(0);
        host.State.PutRequestCount.Should().Be(0);
        host.State.TotalRequestCount.Should().BeGreaterThanOrEqualTo(4);
    }
}
