using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DsControl.Core.Devices;
using DsControl.Infrastructure.Isapi;
using DsControl.Infrastructure.Isapi.Plans;

namespace DsControl.ReadOnlyProbe;

public sealed class ReadOnlyProbeApplication
{
    private const string UrlVariable = "DSCONTROL_DEVICE_URL";
    private const string UserVariable = "DSCONTROL_DEVICE_USER";
    private const string PasswordVariable = "DSCONTROL_DEVICE_PASSWORD";
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string, string?> _readEnvironment;
    private readonly TextWriter _output;
    private readonly TextWriter _error;

    public ReadOnlyProbeApplication(
        Func<string, string?> readEnvironment,
        TextWriter output,
        TextWriter error)
    {
        _readEnvironment = readEnvironment
            ?? throw new ArgumentNullException(nameof(readEnvironment));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _error = error ?? throw new ArgumentNullException(nameof(error));
    }

    public async Task<int> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count != 0)
        {
            await _error.WriteLineAsync(
                "Command-line arguments are disabled. Configure the read-only probe with environment variables only.");
            return 2;
        }

        var url = _readEnvironment(UrlVariable);
        var username = _readEnvironment(UserVariable);
        var password = _readEnvironment(PasswordVariable);
        var missing = new[]
        {
            (UrlVariable, url),
            (UserVariable, username),
            (PasswordVariable, password)
        }
        .Where(item => string.IsNullOrWhiteSpace(item.Item2))
        .Select(item => item.Item1)
        .ToArray();
        if (missing.Length != 0)
        {
            await _error.WriteLineAsync(
                $"Missing required environment variable(s): {string.Join(", ", missing)}.");
            return 2;
        }

        if (!TryValidateBaseUri(url!, out var baseUri)
            || !IsSafeUsername(username!))
        {
            await _error.WriteLineAsync(
                "Probe configuration is invalid. Use an HTTPS device URL and a valid username.");
            return 2;
        }

        try
        {
            var tls = await ObserveTlsAsync(baseUri!, cancellationToken);
            var endpoint = new DeviceEndpoint(
                Guid.Empty,
                "Read-only probe",
                baseUri!,
                username!,
                "",
                1,
                tls.FingerprintSha256,
                OperationTimeout);
            var gateway = new HikvisionIsapiGateway(new IsapiHttpClientFactory());
            var (identity, capabilities) = await gateway.ProbeAsync(
                endpoint,
                password!,
                cancellationToken);
            var status = await gateway.GetDoorStatusAsync(
                endpoint,
                password!,
                cancellationToken);
            var planGateway = (IHikvisionPlanApiGateway)gateway;
            var planCapabilities = await planGateway.GetWeekPlanCapabilitiesAsync(
                endpoint,
                password!,
                cancellationToken);
            var weekPlan = await planGateway.GetWeekPlanAsync(
                endpoint,
                password!,
                1,
                cancellationToken);
            var holidayPlan = await planGateway.GetHolidayPlanAsync(
                endpoint,
                password!,
                1,
                cancellationToken);
            var holidayGroup = await planGateway.GetHolidayGroupAsync(
                endpoint,
                password!,
                1,
                cancellationToken);
            var template = await planGateway.GetPlanTemplateAsync(
                endpoint,
                password!,
                1,
                cancellationToken);
            var doorPlan = await planGateway.GetDoorPlanAsync(
                endpoint,
                password!,
                1,
                cancellationToken);
            await _output.WriteLineAsync(
                $"Plan number range: {planCapabilities.MinimumPlanNumber}-{planCapabilities.MaximumPlanNumber}");
            await _output.WriteLineAsync(
                $"Maximum segments/day: {planCapabilities.MaximumSegmentsPerDay}");
            await _output.WriteLineAsync(
                $"Supported plan states: {SanitizeDeviceValue(string.Join(", ", planCapabilities.SupportedStatuses.Order(StringComparer.Ordinal)))}");
            await _output.WriteLineAsync($"Week plan: {weekPlan.PlanNo}");
            await _output.WriteLineAsync($"Holiday plan: {holidayPlan.PlanNo}");
            await _output.WriteLineAsync($"Holiday group: {holidayGroup.GroupNo}");
            await _output.WriteLineAsync(
                $"Plan template: {template.TemplateNo} (week {template.WeekPlanNo}, holiday group {template.HolidayGroupNo})");
            await _output.WriteLineAsync(
                $"Door assignment: door {doorPlan.DoorNo}, template {doorPlan.PlanTemplateNo}");
            ValidatePlanCompatibility(
                planCapabilities,
                weekPlan,
                holidayPlan,
                holidayGroup,
                template,
                doorPlan);

            await _output.WriteLineAsync($"Model: {SanitizeDeviceValue(identity.Model)}");
            await _output.WriteLineAsync($"Firmware: {SanitizeDeviceValue(identity.FirmwareVersion)}");
            await _output.WriteLineAsync($"Door count: {identity.DoorCount}");
            await _output.WriteLineAsync($"Supported commands: {string.Join(", ", capabilities.Commands.Order(StringComparer.Ordinal))}");
            await _output.WriteLineAsync($"Device schedules: {capabilities.DeviceSchedules}");
            await _output.WriteLineAsync($"Door mode: {status.Mode}");
            await _output.WriteLineAsync($"Lock state: {status.Lock}");
            await _output.WriteLineAsync($"Magnetic state: {status.Magnetic}");
            await _output.WriteLineAsync($"TLS: {tls.Protocol}");
            await _output.WriteLineAsync($"Certificate SHA-256: {tls.FingerprintSha256}");
            return 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TimeoutException)
        {
            await _error.WriteLineAsync("Read-only probe timed out.");
            return 1;
        }
        catch (AuthenticationException)
        {
            await _error.WriteLineAsync("TLS negotiation failed.");
            return 1;
        }
        catch (HttpRequestException)
        {
            await _error.WriteLineAsync("Authenticated read-only device request failed.");
            return 1;
        }
        catch (IOException)
        {
            await _error.WriteLineAsync("Read-only device transport failed.");
            return 1;
        }
        catch (InvalidDataException exception)
        {
            await _error.WriteLineAsync(
                $"Device returned an invalid read-only response: {exception.Message}");
            return 1;
        }
        catch (FormatException)
        {
            await _error.WriteLineAsync("Device returned an invalid read-only response.");
            return 1;
        }
        catch (JsonException exception)
        {
            await _error.WriteLineAsync(
                $"Read-only plan capability validation failed: {exception.Message}");
            return 1;
        }
    }

    public static string SanitizeDeviceValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        const int maximumLength = 256;
        var buffer = new char[Math.Min(value.Length, maximumLength)];
        var length = 0;
        foreach (var character in value)
        {
            if (length == maximumLength)
            {
                break;
            }

            buffer[length++] = char.IsControl(character) ? ' ' : character;
        }

        return new string(buffer, 0, length).Trim();
    }

    public static bool IsCompatibleDoorAssignment(DoorStatusPlan doorPlan) =>
        doorPlan.DoorNo == 1 && doorPlan.PlanTemplateNo is 0 or 1;

    private static void ValidatePlanCompatibility(
        HikvisionWeekPlanCapabilities capabilities,
        DoorStatusWeekPlanCfg weekPlan,
        DoorStatusHolidayPlanCfg holidayPlan,
        DoorStatusHolidayGroupCfg holidayGroup,
        DoorStatusPlanTemplate template,
        DoorStatusPlan doorPlan)
    {
        var expectedStates = new HashSet<string>(StringComparer.Ordinal)
        {
            "remainOpen",
            "remainClosed",
            "normal",
            "invalid",
        };
        if (capabilities.MinimumPlanNumber != 1
            || capabilities.MaximumPlanNumber != 1
            || capabilities.MaximumSegmentsPerDay != 8
            || !capabilities.SupportedStatuses.SetEquals(expectedStates)
            || weekPlan.PlanNo != 1
            || holidayPlan.PlanNo != 1
            || holidayGroup.GroupNo != 1
            || template.TemplateNo != 1
            || !IsCompatibleDoorAssignment(doorPlan))
        {
            throw new InvalidDataException(
                "Device plan resources are incompatible with the verified profile.");
        }
    }

    private static bool TryValidateBaseUri(string value, out Uri? baseUri)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out baseUri)
            || !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || Uri.CheckHostName(baseUri.Host) == UriHostNameType.Unknown
            || baseUri.Port is < 1 or > 65535
            || !string.IsNullOrEmpty(baseUri.UserInfo)
            || !string.IsNullOrEmpty(baseUri.Query)
            || !string.IsNullOrEmpty(baseUri.Fragment))
        {
            baseUri = null;
            return false;
        }

        return true;
    }

    private static bool IsSafeUsername(string username) =>
        !string.IsNullOrWhiteSpace(username)
        && username.Length <= 256
        && !username.Any(char.IsControl);

    private static async Task<TlsObservation> ObserveTlsAsync(
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OperationTimeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(baseUri.Host, baseUri.Port, timeout.Token);
            await using var networkStream = client.GetStream();
            using var tlsStream = new SslStream(
                networkStream,
                leaveInnerStreamOpen: false,
                static (_, _, _, _) => true);
            await tlsStream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = baseUri.Host,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                },
                timeout.Token);
            var certificate = tlsStream.RemoteCertificate
                ?? throw new IOException("TLS peer did not provide a certificate.");
            var fingerprint = Convert.ToHexString(
                SHA256.HashData(certificate.GetRawCertData()));
            return new TlsObservation(tlsStream.SslProtocol, fingerprint);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("TLS observation timed out.");
        }
    }

    private sealed record TlsObservation(
        SslProtocols Protocol,
        string FingerprintSha256);
}
