using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DsControl.Core.Devices;
using DsControl.Infrastructure.Isapi.Plans;

namespace DsControl.Infrastructure.Isapi;

public sealed class HikvisionIsapiGateway : IHikvisionGateway, IHikvisionPlanApiGateway
{
    private const int MaximumResponseBytes = 1024 * 1024;
    private const string DeviceInfoPath = "/ISAPI/System/deviceInfo";
    private const string AccessCapabilitiesPath = "/ISAPI/AccessControl/capabilities";
    private const string RemoteDoorCapabilitiesPath =
        "/ISAPI/AccessControl/RemoteControl/door/capabilities";
    private const string WorkStatusPath = "/ISAPI/AccessControl/AcsWorkStatus";
    private const string DoorCommandPathPrefix =
        "/ISAPI/AccessControl/RemoteControl/door/";

    private readonly IIsapiHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    public HikvisionIsapiGateway(
        IIsapiHttpClientFactory httpClientFactory,
        TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory
            ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<HikvisionWeekPlanCapabilities> GetWeekPlanCapabilitiesAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            static (api, token) => api.GetWeekPlanCapabilitiesAsync(token),
            cancellationToken);

    public Task<DoorStatusWeekPlanCfg> GetWeekPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        int planNo,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            (api, token) => api.GetWeekPlanAsync(planNo, token),
            cancellationToken);

    public Task PutWeekPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusWeekPlanCfg value,
        CancellationToken cancellationToken) =>
        ExecutePlanPutAsync(
            endpoint,
            password,
            (api, token) => api.PutWeekPlanAsync(value, token),
            cancellationToken);

    public Task<DoorStatusHolidayPlanCfg> GetHolidayPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        int planNo,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            (api, token) => api.GetHolidayPlanAsync(planNo, token),
            cancellationToken);

    public Task PutHolidayPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusHolidayPlanCfg value,
        CancellationToken cancellationToken) =>
        ExecutePlanPutAsync(
            endpoint,
            password,
            (api, token) => api.PutHolidayPlanAsync(value, token),
            cancellationToken);

    public Task<DoorStatusHolidayGroupCfg> GetHolidayGroupAsync(
        DeviceEndpoint endpoint,
        string password,
        int groupNo,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            (api, token) => api.GetHolidayGroupAsync(groupNo, token),
            cancellationToken);

    public Task PutHolidayGroupAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusHolidayGroupCfg value,
        CancellationToken cancellationToken) =>
        ExecutePlanPutAsync(
            endpoint,
            password,
            (api, token) => api.PutHolidayGroupAsync(value, token),
            cancellationToken);

    public Task<DoorStatusPlanTemplate> GetPlanTemplateAsync(
        DeviceEndpoint endpoint,
        string password,
        int templateNo,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            (api, token) => api.GetPlanTemplateAsync(templateNo, token),
            cancellationToken);

    public Task PutPlanTemplateAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusPlanTemplate value,
        CancellationToken cancellationToken) =>
        ExecutePlanPutAsync(
            endpoint,
            password,
            (api, token) => api.PutPlanTemplateAsync(value, token),
            cancellationToken);

    public Task<DoorStatusPlan> GetDoorPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        int doorNo,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            (api, token) => api.GetDoorPlanAsync(doorNo, token),
            cancellationToken);

    public Task PutDoorPlanAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorStatusPlan value,
        CancellationToken cancellationToken) =>
        ExecutePlanPutAsync(
            endpoint,
            password,
            (api, token) => api.PutDoorPlanAsync(value, token),
            cancellationToken);

    private async Task<T> ExecutePlanAsync<T>(
        DeviceEndpoint endpoint,
        string password,
        Func<HikvisionPlanApi, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ValidateOperationalInputs(endpoint, password, requireDoor: false);
        using var timeout = CreateTimeout(endpoint.Timeout, cancellationToken);
        using var client = _httpClientFactory.Create(endpoint, password);
        try
        {
            return await operation(new HikvisionPlanApi(client), timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ISAPI operation timed out.");
        }
        catch (HttpRequestException)
        {
            throw;
        }
        catch (IOException)
        {
            throw new HttpRequestException("ISAPI transport failed.");
        }
    }

    private Task ExecutePlanPutAsync(
        DeviceEndpoint endpoint,
        string password,
        Func<HikvisionPlanApi, CancellationToken, Task> operation,
        CancellationToken cancellationToken) =>
        ExecutePlanAsync(
            endpoint,
            password,
            async (api, token) =>
            {
                _ = await api.GetWeekPlanCapabilitiesAsync(token);
                await operation(api, token);
                return true;
            },
            cancellationToken);

    public async Task<string> ObserveCertificateSha256Async(
        DeviceEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        ValidateEndpoint(endpoint, requireOperationalData: false, requireDoor: false);
        using var timeout = CreateTimeout(endpoint.Timeout, cancellationToken);

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(
                endpoint.BaseUri.Host,
                endpoint.BaseUri.Port,
                timeout.Token);
            await using var networkStream = client.GetStream();
            using var tlsStream = new SslStream(
                networkStream,
                leaveInnerStreamOpen: false,
                static (_, _, _, _) => true);
            var authenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = endpoint.BaseUri.Host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            };
            await tlsStream.AuthenticateAsClientAsync(authenticationOptions, timeout.Token);

            var certificate = tlsStream.RemoteCertificate
                ?? throw new IOException("TLS certificate observation returned no leaf certificate.");
            return Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("TLS certificate observation timed out.");
        }
        catch (AuthenticationException)
        {
            throw new IOException("TLS certificate observation failed.");
        }
        catch (SocketException)
        {
            throw new IOException("TLS certificate observation failed.");
        }
    }

    public async Task<(DeviceIdentity Identity, DeviceCapabilities Capabilities)> ProbeAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken)
    {
        ValidateOperationalInputs(endpoint, password, requireDoor: false);
        using var timeout = CreateTimeout(endpoint.Timeout, cancellationToken);
        using var client = _httpClientFactory.Create(endpoint, password);

        try
        {
            var deviceInfo = await GetBodyAsync(client, DeviceInfoPath, password, timeout.Token);
            var accessCapabilities = await GetBodyAsync(
                client,
                AccessCapabilitiesPath,
                password,
                timeout.Token);
            var remoteDoorCapabilities = await GetBodyAsync(
                client,
                RemoteDoorCapabilitiesPath,
                password,
                timeout.Token);
            return (
                IsapiParsers.ParseDeviceIdentity(deviceInfo),
                IsapiParsers.ParseDeviceCapabilities(
                    accessCapabilities,
                    remoteDoorCapabilities));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ISAPI operation timed out.");
        }
        catch (SafeHttpRequestException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw new HttpRequestException("ISAPI transport failed.");
        }
    }

    public async Task<DoorStatus> GetDoorStatusAsync(
        DeviceEndpoint endpoint,
        string password,
        CancellationToken cancellationToken)
    {
        ValidateOperationalInputs(endpoint, password, requireDoor: false);
        using var timeout = CreateTimeout(endpoint.Timeout, cancellationToken);
        using var client = _httpClientFactory.Create(endpoint, password);

        try
        {
            return await GetDoorStatusCoreAsync(
                client,
                requestedCommand: null,
                password,
                timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ISAPI operation timed out.");
        }
        catch (SafeHttpRequestException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw new HttpRequestException("ISAPI transport failed.");
        }
    }

    public async Task<GatewayCommandResult> ExecuteAsync(
        DeviceEndpoint endpoint,
        string password,
        DoorCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset? validUntilUtc = null)
    {
        ValidateOperationalInputs(endpoint, password, requireDoor: true);
        _ = command.ToIsapiValue();
        if (validUntilUtc is { } initialDeadline && _timeProvider.GetUtcNow() >= initialDeadline)
            return new GatewayCommandResult(false, null, DoorControlSafeErrors.CommandExpired);
        using var timeout = CreateTimeout(endpoint.Timeout, cancellationToken);
        using var client = _httpClientFactory.Create(endpoint, password);

        try
        {
            _ = await GetBodyAsync(
                client,
                RemoteDoorCapabilitiesPath,
                password,
                timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ISAPI operation timed out.");
        }
        catch (SafeHttpRequestException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw new HttpRequestException("ISAPI transport failed.");
        }

        var commandXml = IsapiParsers.CreateDoorCommandXml(command);
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            DoorCommandPathPrefix + endpoint.DoorNumber.ToString(
                System.Globalization.CultureInfo.InvariantCulture))
        {
            Content = new StringContent(commandXml, Encoding.UTF8, "application/xml")
        };
        ThrowIfDispatchCanceled(cancellationToken, timeout.Token);
        if (validUntilUtc is { } deadline && _timeProvider.GetUtcNow() >= deadline)
            return new GatewayCommandResult(false, null, DoorControlSafeErrors.CommandExpired);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return UnknownDispatchResult();
        }
        catch (HttpRequestException)
        {
            return UnknownDispatchResult();
        }
        catch (IOException)
        {
            return UnknownDispatchResult();
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var rejected = await CreateRejectedResultAsync(
                    response,
                    password,
                    timeout.Token,
                    cancellationToken);
                // The transport can swallow the abort and surface cancellation only after
                // the rejection path returned normally; re-check before treating it as a
                // definitive rejected outcome.
                cancellationToken.ThrowIfCancellationRequested();
                return rejected;
            }
        }

        DoorStatus status;
        try
        {
            status = await GetDoorStatusCoreAsync(client, command, password, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new GatewayCommandResult(
                true,
                null,
                "Command accepted; follow-up status was canceled.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new GatewayCommandResult(
                true,
                null,
                "Command accepted; follow-up status timed out.");
        }
        catch (JsonException)
        {
            return new GatewayCommandResult(
                true,
                null,
                "Command accepted; follow-up status was invalid.");
        }
        catch (InvalidDataException)
        {
            return new GatewayCommandResult(
                true,
                null,
                "Command accepted; follow-up status was invalid.");
        }
        catch (HttpRequestException)
        {
            return new GatewayCommandResult(
                true,
                null,
                "Command accepted; follow-up status was unavailable.");
        }
        catch (IOException)
        {
            return new GatewayCommandResult(
                true,
                null,
                "Command accepted; follow-up status was unavailable.");
        }

        return status.IsConclusive
            ? new GatewayCommandResult(true, status, null)
            : new GatewayCommandResult(
                true,
                status,
                "Command accepted but status was not conclusive.");
    }

    private static void ThrowIfDispatchCanceled(
        CancellationToken callerCancellationToken,
        CancellationToken operationCancellationToken)
    {
        callerCancellationToken.ThrowIfCancellationRequested();
        if (operationCancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ISAPI operation timed out.");
        }
    }

    private static GatewayCommandResult UnknownDispatchResult() =>
        new(true, null, "Command dispatch outcome is unknown.");

    private async Task<DoorStatus> GetDoorStatusCoreAsync(
        HttpClient client,
        DoorCommand? requestedCommand,
        string password,
        CancellationToken cancellationToken)
    {
        var body = await GetBodyAsync(client, WorkStatusPath, password, cancellationToken);
        return IsapiParsers.ParseDoorStatus(
            body,
            _timeProvider.GetUtcNow(),
            requestedCommand);
    }

    private static async Task<string> GetBodyAsync(
        HttpClient client,
        string path,
        string password,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowForStatusAsync(response, password, cancellationToken);
        }

        return await ReadBoundedBodyAsync(response, cancellationToken);
    }

    private static async Task<GatewayCommandResult> CreateRejectedResultAsync(
        HttpResponseMessage response,
        string password,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new GatewayCommandResult(false, null, "Device authentication failed.");
        }

        try
        {
            var body = await ReadBoundedBodyAsync(response, cancellationToken);
            return new GatewayCommandResult(
                false,
                null,
                IsapiParsers.ParseResponseStatus(body, password));
        }
        catch (OperationCanceledException)
        {
            callerCancellationToken.ThrowIfCancellationRequested();
            return new GatewayCommandResult(
                false,
                null,
                "Device rejected the request; response details timed out.");
        }
        catch (HttpRequestException)
        {
            // A canceled read can surface as a transport failure instead of
            // OperationCanceledException depending on where the abort lands; the caller's
            // cancellation must still propagate as such rather than as a rejected result.
            callerCancellationToken.ThrowIfCancellationRequested();
            return new GatewayCommandResult(
                false,
                null,
                "Device rejected the request; response details were unavailable.");
        }
        catch (IOException)
        {
            callerCancellationToken.ThrowIfCancellationRequested();
            return new GatewayCommandResult(
                false,
                null,
                "Device rejected the request; response details were unavailable.");
        }
        catch (InvalidDataException)
        {
            return new GatewayCommandResult(
                false,
                null,
                "Device rejected the request; response details were invalid.");
        }
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaximumResponseBytes)
        {
            throw new InvalidDataException("ISAPI response exceeds the allowed size.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            // Wrap the read so cancellation reliably surfaces as OperationCanceledException:
            // depending on where the transport abort lands, ReadAsync can otherwise complete
            // normally (or throw a transport error) even after the token fired.
            var read = await stream.ReadAsync(chunk, cancellationToken).AsTask()
                .WaitAsync(cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumResponseBytes)
            {
                throw new InvalidDataException("ISAPI response exceeds the allowed size.");
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(
                buffer.GetBuffer(),
                0,
                checked((int)buffer.Length));
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("ISAPI response encoding is invalid.");
        }
    }

    private static async Task ThrowForStatusAsync(
        HttpResponseMessage response,
        string password,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new SafeHttpRequestException("Device authentication failed.");
        }

        string deviceError;
        try
        {
            var body = await ReadBoundedBodyAsync(response, cancellationToken);
            deviceError = IsapiParsers.ParseResponseStatus(body, password);
        }
        catch (InvalidDataException)
        {
            deviceError = "Device rejected the request.";
        }

        throw new SafeHttpRequestException(deviceError);
    }

    private static void ValidateOperationalInputs(
        DeviceEndpoint endpoint,
        string password,
        bool requireDoor)
    {
        ValidateEndpoint(endpoint, requireOperationalData: true, requireDoor);
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new ArgumentException("Password is required.", nameof(password));
        }
    }

    private static void ValidateEndpoint(
        DeviceEndpoint endpoint,
        bool requireOperationalData,
        bool requireDoor)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var baseUri = endpoint.BaseUri
            ?? throw new ArgumentException("Base URI is required.", nameof(endpoint));
        if (!baseUri.IsAbsoluteUri
            || !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(baseUri.Host)
            || Uri.CheckHostName(baseUri.Host) == UriHostNameType.Unknown
            || baseUri.Port is < 1 or > 65535
            || !string.IsNullOrEmpty(baseUri.UserInfo)
            || !string.IsNullOrEmpty(baseUri.Query)
            || !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("A valid HTTPS base URI is required.", nameof(endpoint));
        }

        if (endpoint.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endpoint),
                "Endpoint timeout must be positive.");
        }

        if (requireDoor && endpoint.DoorNumber < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(endpoint),
                "Door number must be at least one.");
        }

        if (!requireOperationalData)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(endpoint.Username)
            || endpoint.Username.Length > 256
            || endpoint.Username.Any(char.IsControl))
        {
            throw new ArgumentException("Device username is invalid.", nameof(endpoint));
        }

        if (!IsapiHttpClientFactory.IsSha256Fingerprint(
                endpoint.TrustedCertificateSha256))
        {
            throw new InvalidOperationException(
                "A valid trusted certificate fingerprint is required.");
        }
    }

    private static CancellationTokenSource CreateTimeout(
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        return linked;
    }

    private sealed class SafeHttpRequestException : HttpRequestException
    {
        public SafeHttpRequestException(string message)
            : base(message)
        {
        }
    }
}
