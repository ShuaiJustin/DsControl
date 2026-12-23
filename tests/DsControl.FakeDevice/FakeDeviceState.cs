using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace DsControl.FakeDevice;

public enum FakeDeviceMode
{
    Success = 0,
    Timeout = 1,
    Rejection = 2,
    MalformedResponse = 3,
    InconclusiveStatus = 4
}

public sealed record FakeDeviceCommandRecord(
    string Path,
    string Command,
    string Body,
    string? ContentType);

public sealed class FakeDeviceState
{
    public const string Username = "fake-device-user";
    public const string Password = "fD7!pQ9#vL2@";

    private const string DigestRealm = "DsControlFakeDevice";
    private const int MaximumAuthorizationLength = 4096;

    private readonly object _commandSync = new();
    private readonly List<FakeDeviceCommandRecord> _commandRecords = [];
    private readonly TaskCompletionSource _authenticatedRequest =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _rejectionHeaders =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _putDispatched =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _workStatusRequest =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private bool _abortPutAfterDispatch;
    private bool _abortRejectionBodyAfterHeaders;
    private int _authenticatedRequestCount;
    private bool _challengeWithBasic;
    private bool _challengeWithUtf8Digest;
    private bool _delayRejectionBody;
    private bool _delayPutResponseAfterDispatch;
    private string _expectedPassword = Password;
    private string _expectedUsername = Username;
    private bool _malformedRejectionBody;
    private bool _abortStatusBodyAfterHeaders;
    private int _mode;
    private int _putAttemptCount;
    private int _putRequestCount;
    private int _totalRequestCount;
    private string? _lastCommand;

    public FakeDeviceState(FakeDeviceMode mode = FakeDeviceMode.Success)
    {
        _mode = (int)mode;
    }

    public FakeDeviceMode Mode
    {
        get => (FakeDeviceMode)Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, (int)value);
    }

    public int TotalRequestCount => Volatile.Read(ref _totalRequestCount);

    public int AuthenticatedRequestCount => Volatile.Read(ref _authenticatedRequestCount);

    public int PutAttemptCount => Volatile.Read(ref _putAttemptCount);

    public int PutRequestCount => Volatile.Read(ref _putRequestCount);

    public bool AbortPutAfterDispatch
    {
        get => Volatile.Read(ref _abortPutAfterDispatch);
        set => Volatile.Write(ref _abortPutAfterDispatch, value);
    }

    public bool AbortRejectionBodyAfterHeaders
    {
        get => Volatile.Read(ref _abortRejectionBodyAfterHeaders);
        set => Volatile.Write(ref _abortRejectionBodyAfterHeaders, value);
    }

    public bool ChallengeWithBasic
    {
        get => Volatile.Read(ref _challengeWithBasic);
        set => Volatile.Write(ref _challengeWithBasic, value);
    }

    public bool ChallengeWithUtf8Digest
    {
        get => Volatile.Read(ref _challengeWithUtf8Digest);
        set => Volatile.Write(ref _challengeWithUtf8Digest, value);
    }

    public string ExpectedPassword
    {
        get => Volatile.Read(ref _expectedPassword);
        set => Volatile.Write(ref _expectedPassword, value);
    }

    public string ExpectedUsername
    {
        get => Volatile.Read(ref _expectedUsername);
        set => Volatile.Write(ref _expectedUsername, value);
    }

    public bool DelayPutResponseAfterDispatch
    {
        get => Volatile.Read(ref _delayPutResponseAfterDispatch);
        set => Volatile.Write(ref _delayPutResponseAfterDispatch, value);
    }

    public bool DelayRejectionBody
    {
        get => Volatile.Read(ref _delayRejectionBody);
        set => Volatile.Write(ref _delayRejectionBody, value);
    }

    public bool MalformedRejectionBody
    {
        get => Volatile.Read(ref _malformedRejectionBody);
        set => Volatile.Write(ref _malformedRejectionBody, value);
    }

    public bool AbortStatusBodyAfterHeaders
    {
        get => Volatile.Read(ref _abortStatusBodyAfterHeaders);
        set => Volatile.Write(ref _abortStatusBodyAfterHeaders, value);
    }

    public IReadOnlyList<FakeDeviceCommandRecord> CommandRecords
    {
        get
        {
            lock (_commandSync)
            {
                return _commandRecords.ToArray();
            }
        }
    }

    internal string? LastCommand
    {
        get
        {
            lock (_commandSync)
            {
                return _lastCommand;
            }
        }
    }

    public Task WaitForAuthenticatedRequestAsync(CancellationToken cancellationToken) =>
        _authenticatedRequest.Task.WaitAsync(cancellationToken);

    public Task WaitForRejectionHeadersAsync(CancellationToken cancellationToken) =>
        _rejectionHeaders.Task.WaitAsync(cancellationToken);

    public Task WaitForPutDispatchAsync(CancellationToken cancellationToken) =>
        _putDispatched.Task.WaitAsync(cancellationToken);

    public Task WaitForWorkStatusRequestAsync(CancellationToken cancellationToken) =>
        _workStatusRequest.Task.WaitAsync(cancellationToken);

    internal void RecordRequest(HttpRequest request)
    {
        Interlocked.Increment(ref _totalRequestCount);
        if (HttpMethods.IsPut(request.Method))
        {
            Interlocked.Increment(ref _putAttemptCount);
        }
    }

    internal void RecordAuthenticatedRequest()
    {
        Interlocked.Increment(ref _authenticatedRequestCount);
        _authenticatedRequest.TrySetResult();
    }

    internal void SignalRejectionHeaders() => _rejectionHeaders.TrySetResult();

    internal void RecordCommand(FakeDeviceCommandRecord command)
    {
        Interlocked.Increment(ref _putRequestCount);
        lock (_commandSync)
        {
            _commandRecords.Add(command);
            _lastCommand = command.Command;
        }

        _putDispatched.TrySetResult();
    }

    internal void SignalWorkStatusRequest() => _workStatusRequest.TrySetResult();

    internal void WriteAuthenticationChallenge(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status401Unauthorized;
        response.Headers.WWWAuthenticate = ChallengeWithBasic
            ? $"Basic realm=\"{DigestRealm}\""
            : $"Digest realm=\"{DigestRealm}\", nonce=\"{_nonce}\", algorithm=MD5, qop=\"auth\""
                + (ChallengeWithUtf8Digest ? ", charset=UTF-8" : string.Empty);
    }

    internal bool IsDigestAuthenticated(HttpRequest request)
    {
        if (request.Headers.Authorization.Count != 1)
        {
            return false;
        }

        var authorization = request.Headers.Authorization[0];
        if (string.IsNullOrEmpty(authorization)
            || authorization.Length > MaximumAuthorizationLength
            || !authorization.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase)
            || !TryParseDigestParameters(authorization.AsSpan("Digest ".Length), out var parameters))
        {
            return false;
        }

        var requestTarget = request.Path.Value + request.QueryString.Value;
        var expectedUsername = ExpectedUsername;
        var expectedPassword = ExpectedPassword;
        var encoding = ChallengeWithUtf8Digest ? Encoding.UTF8 : Encoding.Latin1;
        if (!HasExactValue(parameters, "username", expectedUsername)
            || !HasExactValue(parameters, "realm", DigestRealm)
            || !HasExactValue(parameters, "nonce", _nonce)
            || !HasExactValue(parameters, "uri", requestTarget)
            || !HasExactValue(parameters, "qop", "auth")
            || !parameters.TryGetValue("nc", out var nonceCount)
            || nonceCount.Length != 8
            || !uint.TryParse(
                nonceCount,
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out _)
            || !parameters.TryGetValue("cnonce", out var clientNonce)
            || string.IsNullOrWhiteSpace(clientNonce)
            || !parameters.TryGetValue("response", out var responseHash)
            || (parameters.TryGetValue("algorithm", out var algorithm)
                && !string.Equals(algorithm, "MD5", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var ha1 = Md5Hex($"{expectedUsername}:{DigestRealm}:{expectedPassword}", encoding);
        var ha2 = Md5Hex($"{request.Method}:{requestTarget}", encoding);
        var expected = Md5Bytes(
            $"{ha1}:{_nonce}:{nonceCount}:{clientNonce}:auth:{ha2}");

        byte[] presented;
        try
        {
            presented = Convert.FromHexString(responseHash);
        }
        catch (FormatException)
        {
            return false;
        }

        return presented.Length == expected.Length
            && CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    private static bool HasExactValue(
        IReadOnlyDictionary<string, string> parameters,
        string name,
        string expected) =>
        parameters.TryGetValue(name, out var value)
        && string.Equals(value, expected, StringComparison.Ordinal);

    private static bool TryParseDigestParameters(
        ReadOnlySpan<char> input,
        out IReadOnlyDictionary<string, string> parameters)
    {
        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < input.Length)
        {
            while (index < input.Length && (char.IsWhiteSpace(input[index]) || input[index] == ','))
            {
                index++;
            }

            if (index == input.Length)
            {
                parameters = parsed;
                return true;
            }

            var nameStart = index;
            while (index < input.Length
                   && (char.IsAsciiLetterOrDigit(input[index]) || input[index] is '-' or '_'))
            {
                index++;
            }

            if (index == nameStart)
            {
                parameters = parsed;
                return false;
            }

            var name = input[nameStart..index].ToString();
            while (index < input.Length && char.IsWhiteSpace(input[index]))
            {
                index++;
            }

            if (index == input.Length || input[index] != '=')
            {
                parameters = parsed;
                return false;
            }

            index++;
            while (index < input.Length && char.IsWhiteSpace(input[index]))
            {
                index++;
            }

            string value;
            if (index < input.Length && input[index] == '"')
            {
                index++;
                var builder = new StringBuilder();
                var closed = false;
                while (index < input.Length)
                {
                    var character = input[index++];
                    if (character == '"')
                    {
                        closed = true;
                        break;
                    }

                    if (character == '\\')
                    {
                        if (index == input.Length)
                        {
                            parameters = parsed;
                            return false;
                        }

                        character = input[index++];
                    }

                    if (char.IsControl(character))
                    {
                        parameters = parsed;
                        return false;
                    }

                    builder.Append(character);
                }

                if (!closed)
                {
                    parameters = parsed;
                    return false;
                }

                value = builder.ToString();
            }
            else
            {
                var valueStart = index;
                while (index < input.Length && input[index] != ',')
                {
                    index++;
                }

                value = input[valueStart..index].Trim().ToString();
            }

            if (!parsed.TryAdd(name, value))
            {
                parameters = parsed;
                return false;
            }

            while (index < input.Length && char.IsWhiteSpace(input[index]))
            {
                index++;
            }

            if (index < input.Length && input[index] != ',')
            {
                parameters = parsed;
                return false;
            }
        }

        parameters = parsed;
        return true;
    }

    private static string Md5Hex(string value, Encoding encoding) =>
        Convert.ToHexString(MD5.HashData(encoding.GetBytes(value))).ToLowerInvariant();

    private static byte[] Md5Bytes(string value) => MD5.HashData(Encoding.ASCII.GetBytes(value));
}

public sealed class FakeDeviceHost : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly X509Certificate2 _certificate;
    private int _disposed;

    private FakeDeviceHost(
        WebApplication application,
        X509Certificate2 certificate,
        FakeDeviceState state,
        Uri baseUri)
    {
        _application = application;
        _certificate = certificate;
        State = state;
        BaseUri = baseUri;
        FingerprintSha256 = Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }

    public Uri BaseUri { get; }

    public string FingerprintSha256 { get; }

    public FakeDeviceState State { get; }

    public static async Task<FakeDeviceHost> StartAsync(
        FakeDeviceMode mode = FakeDeviceMode.Success,
        CancellationToken cancellationToken = default)
    {
        var state = new FakeDeviceState(mode);
        var certificate = FakeDeviceApplication.CreateCertificate();
        var application = FakeDeviceApplication.Build([], state, certificate);
        try
        {
            await application.StartAsync(cancellationToken);
            var addresses = application.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()
                ?.Addresses;
            var address = addresses?.SingleOrDefault()
                ?? throw new InvalidOperationException("The fake device did not publish a listening address.");
            var baseUri = new Uri(address, UriKind.Absolute);
            if (!baseUri.IsLoopback
                || !IPAddress.TryParse(baseUri.Host, out var ipAddress)
                || !IPAddress.Loopback.Equals(ipAddress))
            {
                throw new InvalidOperationException("The fake device must bind only to IPv4 loopback.");
            }

            return new FakeDeviceHost(application, certificate, state, baseUri);
        }
        catch
        {
            await application.DisposeAsync();
            certificate.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _application.StopAsync(cancellation.Token);
        }
        finally
        {
            await _application.DisposeAsync();
            _certificate.Dispose();
        }
    }
}

public static class FakeDeviceApplication
{
    private const int MaximumCommandBodyBytes = 64 * 1024;
    private const string DeviceInfoPath = "/ISAPI/System/deviceInfo";
    private const string AccessCapabilitiesPath = "/ISAPI/AccessControl/capabilities";
    private const string RemoteDoorCapabilitiesPath =
        "/ISAPI/AccessControl/RemoteControl/door/capabilities";
    private const string WorkStatusPath = "/ISAPI/AccessControl/AcsWorkStatus";
    private const string DoorCommandPath = "/ISAPI/AccessControl/RemoteControl/door/{doorNo:int}";
    private const string WeekPlanCapabilitiesPath =
        "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/capabilities";
    private const string WeekPlanPath =
        "/ISAPI/AccessControl/DoorStatusWeekPlanCfg/1";
    private const string HolidayPlanPath =
        "/ISAPI/AccessControl/DoorStatusHolidayPlanCfg/1";
    private const string HolidayGroupPath =
        "/ISAPI/AccessControl/DoorStatusHolidayGroupCfg/1";
    private const string PlanTemplatePath =
        "/ISAPI/AccessControl/DoorStatusPlanTemplate/1";
    private const string DoorPlanPath =
        "/ISAPI/AccessControl/DoorStatusPlan/1";

    public static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") },
                true));
        var subjectAlternativeName = new SubjectAlternativeNameBuilder();
        subjectAlternativeName.AddDnsName("localhost");
        subjectAlternativeName.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(subjectAlternativeName.Build());

        using var generated = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1));
        return new X509Certificate2(
            generated.Export(X509ContentType.Pfx),
            string.Empty,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    public static WebApplication Build(
        string[] args,
        FakeDeviceState state,
        X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(certificate);

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                Args = args,
                ApplicationName = typeof(FakeDeviceApplication).Assembly.FullName
            });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(
                IPAddress.Loopback,
                0,
                listenOptions =>
                {
                    listenOptions.Protocols = HttpProtocols.Http1;
                    listenOptions.UseHttps(certificate);
                }));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            state.RecordRequest(context.Request);
            if (!state.IsDigestAuthenticated(context.Request))
            {
                state.WriteAuthenticationChallenge(context.Response);
                return;
            }

            state.RecordAuthenticatedRequest();
            await next(context);
        });

        app.MapGet(DeviceInfoPath, context => WriteDiscoveryResponseAsync(
            context,
            state,
            """
            <DeviceInfo xmlns="http://www.isapi.org/ver20/XMLSchema">
              <model>DS-K1T341BMW</model>
              <firmwareVersion>V3.7.20</firmwareVersion>
              <electroLockNum>1</electroLockNum>
            </DeviceInfo>
            """));
        app.MapGet(AccessCapabilitiesPath, context => WriteDiscoveryResponseAsync(
            context,
            state,
            """
            <AccessControlCap xmlns="http://www.isapi.org/ver20/XMLSchema">
              <isSupportRemoteControl>true</isSupportRemoteControl>
              <isSupportDoorStatusPlan>true</isSupportDoorStatusPlan>
            </AccessControlCap>
            """));
        app.MapGet(RemoteDoorCapabilitiesPath, context => WriteTextAsync(
            context.Response,
            """
            <RemoteControlDoorCap xmlns="http://www.isapi.org/ver20/XMLSchema">
              <cmd opt="open,close,alwaysOpen,alwaysClose">open</cmd>
            </RemoteControlDoorCap>
            """,
            "application/xml",
            context.RequestAborted));
        app.MapGet(WorkStatusPath, context => WriteWorkStatusAsync(context, state));
        app.MapGet(WeekPlanCapabilitiesPath, context => WriteTextAsync(
            context.Response,
            """
            {"DoorStatusWeekPlanCfg":{"planNo":{"@min":1,"@max":1},"WeekPlanCfg":{"@maxSize":56,"doorStatus":{"@opt":"remainOpen,remainClosed,normal,invalid"}}}}
            """,
            "application/json",
            context.RequestAborted));
        app.MapGet(WeekPlanPath, context => WriteTextAsync(
            context.Response,
            """
            {"DoorStatusWeekPlanCfg":{"planNo":1,"WeekPlanCfg":[{"week":"Monday","id":1,"enable":false,"doorStatus":"invalid","TimeSegment":{"beginTime":"00:00:00","endTime":"00:00:00"}}]}}
            """,
            "application/json",
            context.RequestAborted));
        app.MapGet(HolidayPlanPath, context => WriteTextAsync(
            context.Response,
            """
            {"DoorStatusHolidayPlanCfg":{"planNo":1,"enable":false,"beginDate":"2026-01-01","endDate":"2026-01-01","HolidayPlanCfg":[{"id":1,"enable":false,"doorStatus":"invalid","TimeSegment":{"beginTime":"00:00:00","endTime":"00:00:00"}}]}}
            """,
            "application/json",
            context.RequestAborted));
        app.MapGet(HolidayGroupPath, context => WriteTextAsync(
            context.Response,
            """
            {"DoorStatusHolidayGroupCfg":{"groupNo":1,"enable":false,"name":"DsControl read-only fixture","holidayPlanNo":[1]}}
            """,
            "application/json",
            context.RequestAborted));
        app.MapGet(PlanTemplatePath, context => WriteTextAsync(
            context.Response,
            """
            {"DoorStatusPlanTemplate":{"templateNo":1,"name":"Existing template","weekPlanNo":1,"holidayGroupNo":1}}
            """,
            "application/json",
            context.RequestAborted));
        app.MapGet(DoorPlanPath, context => WriteTextAsync(
            context.Response,
            """
            {"DoorStatusPlan":{"doorNo":1,"enable":true,"planTemplateNo":1}}
            """,
            "application/json",
            context.RequestAborted));
        app.MapPut(DoorCommandPath, context => HandleDoorCommandAsync(context, state));
        return app;
    }

    private static async Task WriteDiscoveryResponseAsync(
        HttpContext context,
        FakeDeviceState state,
        string successBody)
    {
        if (state.Mode == FakeDeviceMode.Timeout)
        {
            await WaitForAbortAsync(context.RequestAborted);
            return;
        }

        if (state.Mode == FakeDeviceMode.Rejection)
        {
            await WriteRejectionResponseAsync(context, state);
            return;
        }

        var body = state.Mode == FakeDeviceMode.MalformedResponse
            ? "<malformed>"
            : successBody;
        await WriteTextAsync(context.Response, body, "application/xml", context.RequestAborted);
    }

    private static async Task WriteWorkStatusAsync(HttpContext context, FakeDeviceState state)
    {
        state.SignalWorkStatusRequest();
        if (state.AbortStatusBodyAfterHeaders)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength = 2;
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.Body.WriteAsync(
                new byte[] { (byte)'{' },
                context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            context.Abort();
            return;
        }

        if (state.Mode == FakeDeviceMode.Timeout)
        {
            await WaitForAbortAsync(context.RequestAborted);
            return;
        }

        if (state.Mode == FakeDeviceMode.Rejection)
        {
            await WriteRejectionResponseAsync(context, state);
            return;
        }

        if (state.Mode == FakeDeviceMode.MalformedResponse)
        {
            await WriteTextAsync(
                context.Response,
                "{\"AcsWorkStatus\":malformed}",
                "application/json",
                context.RequestAborted);
            return;
        }

        var body = state.Mode == FakeDeviceMode.InconclusiveStatus
            ? CreateWorkStatus(99, 99, 99)
            : state.LastCommand switch
            {
                "open" => CreateWorkStatus(4, 1, 0),
                "close" => CreateWorkStatus(4, 0, 1),
                "alwaysOpen" => CreateWorkStatus(2, 1, 1),
                "alwaysClose" => CreateWorkStatus(3, 0, 1),
                _ => CreateWorkStatus(4, 0, 1)
            };
        await WriteTextAsync(
            context.Response,
            body,
            "application/json",
            context.RequestAborted);
    }

    private static async Task HandleDoorCommandAsync(HttpContext context, FakeDeviceState state)
    {
        string body;
        try
        {
            body = await ReadBoundedBodyAsync(context.Request, context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var command = TryReadCommand(body);
        state.RecordCommand(
            new FakeDeviceCommandRecord(
                context.Request.Path.Value ?? string.Empty,
                command ?? "invalid",
                body,
                context.Request.ContentType));

        if (state.AbortPutAfterDispatch)
        {
            context.Abort();
            return;
        }

        if (state.DelayPutResponseAfterDispatch)
        {
            await WaitForAbortAsync(context.RequestAborted);
            return;
        }

        if (state.Mode == FakeDeviceMode.Rejection)
        {
            await WriteRejectionResponseAsync(context, state);
            return;
        }

        if (command is not ("open" or "close" or "alwaysOpen" or "alwaysClose"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteTextAsync(
                context.Response,
                """
                <ResponseStatus><statusCode>4</statusCode><subStatusCode>badParameters</subStatusCode></ResponseStatus>
                """,
                "application/xml",
                context.RequestAborted);
            return;
        }

        await WriteTextAsync(
            context.Response,
            "<ResponseStatus><statusCode>1</statusCode><statusString>OK</statusString></ResponseStatus>",
            "application/xml",
            context.RequestAborted);
    }

    private static async Task WaitForAbortAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static async Task WriteRejectionResponseAsync(
        HttpContext context,
        FakeDeviceState state)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        if (state.MalformedRejectionBody)
        {
            await WriteTextAsync(
                context.Response,
                "<ResponseStatus><errorMsg>raw-rejection-secret</ResponseStatus>",
                "application/xml",
                context.RequestAborted);
            return;
        }

        if (state.DelayRejectionBody || state.AbortRejectionBodyAfterHeaders)
        {
            context.Response.ContentType = "application/xml; charset=utf-8";
            context.Response.ContentLength = 2;
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.Body.WriteAsync(
                new byte[] { (byte)'<' },
                context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            state.SignalRejectionHeaders();
            if (state.AbortRejectionBodyAfterHeaders)
            {
                context.Abort();
                return;
            }

            await WaitForAbortAsync(context.RequestAborted);
            return;
        }

        await WriteTextAsync(
            context.Response,
            $"""
            <ResponseStatus xmlns="http://www.isapi.org/ver20/XMLSchema">
              <requestURL>/private/path?token=raw-header-secret</requestURL>
              <statusCode>4</statusCode>
              <statusString>Invalid Operation</statusString>
              <subStatusCode>deviceBusy</subStatusCode>
              <errorMsg>Rejected {FakeDeviceState.Password} by policy</errorMsg>
              <authorization>Digest raw-header-secret</authorization>
            </ResponseStatus>
            """,
            "application/xml",
            context.RequestAborted);
    }

    private static async Task<string> ReadBoundedBodyAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaximumCommandBodyBytes)
        {
            throw new InvalidDataException("Command body is too large.");
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumCommandBodyBytes)
            {
                throw new InvalidDataException("Command body is too large.");
            }

            buffer.Write(chunk, 0, read);
        }

        return new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static string? TryReadCommand(string body)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumCommandBodyBytes
            };
            using var textReader = new StringReader(body);
            using var reader = XmlReader.Create(textReader, settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            return document
                .Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "cmd")
                ?.Value;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static async Task WriteTextAsync(
        HttpResponse response,
        string body,
        string contentType,
        CancellationToken cancellationToken)
    {
        response.ContentType = $"{contentType}; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(body);
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, cancellationToken);
    }

    private static string CreateWorkStatus(int mode, int lockState, int magneticState) =>
        $"{{\"AcsWorkStatus\":{{\"doorStatus\":[{mode}],\"doorLockStatus\":[{lockState}],\"magneticStatus\":[{magneticState}]}}}}";
}
