using System.Text.Json;
using DsControl.Contracts;
using DsControl.Core.Devices;
using FluentAssertions;

namespace DsControl.Core.Tests.Contracts;

public sealed class ContractSerializationTests
{
    private const string Password = "distinct-password-secret";
    private const string SessionToken = "distinct-session-token-secret";

    [Fact]
    public void DoorCommandRequest_RoundTripsThroughJson()
    {
        var request = new DoorCommandRequest(
            "session-token",
            Guid.NewGuid(),
            1,
            DoorCommand.AlwaysOpen,
            true);

        var json = JsonSerializer.Serialize(request);
        var deserialized = JsonSerializer.Deserialize<DoorCommandRequest>(json);

        deserialized.Should().Be(request);
    }

    [Fact]
    public void DoorCommandRequest_SerializesWithExactStringCommandJson()
    {
        var deviceId = new Guid("01234567-89ab-cdef-0123-456789abcdef");
        var request = new DoorCommandRequest(
            "session-token",
            deviceId,
            1,
            DoorCommand.AlwaysOpen,
            true);

        var json = JsonSerializer.Serialize(request);

        json.Should().Be(
            $"{{\"SessionToken\":\"session-token\",\"DeviceId\":\"{deviceId:D}\",\"DoorNumber\":1,\"Command\":\"AlwaysOpen\",\"ConfirmationGranted\":true}}");
        json.Should().NotContain("\"Command\":2");
    }

    [Fact]
    public void DoorCommandRequest_MissingCommandFailsClosed()
    {
        const string json =
            "{\"SessionToken\":\"session-token\",\"DeviceId\":\"01234567-89ab-cdef-0123-456789abcdef\",\"DoorNumber\":1,\"ConfirmationGranted\":false}";

        var request = JsonSerializer.Deserialize<DoorCommandRequest>(json);

        request.Should().NotBeNull();
        ((int)request!.Command).Should().Be(0);

        var confirm = () => request.Command.RequiresConfirmation();
        var map = () => request.Command.ToIsapiValue();

        confirm.Should().Throw<ArgumentOutOfRangeException>();
        map.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DoorCommandResponse_MissingOutcomeDefaultsToUnknown()
    {
        const string json =
            "{\"Status\":null,\"CorrelationId\":\"01234567-89ab-cdef-0123-456789abcdef\",\"Error\":null}";

        var response = JsonSerializer.Deserialize<DoorCommandResponse>(json);

        response.Should().NotBeNull();
        ((int)response!.Outcome).Should().Be(0);
        response.Outcome.ToString().Should().Be("Unknown");
    }

    [Fact]
    public void ContractEnums_HaveStableFailClosedValues()
    {
        ((int)DoorCommand.Open).Should().Be(1);
        ((int)DoorCommand.Close).Should().Be(2);
        ((int)DoorCommand.AlwaysOpen).Should().Be(3);
        ((int)DoorCommand.AlwaysClosed).Should().Be(4);

        ((int)DoorMode.Unknown).Should().Be(0);
        ((int)DoorMode.Normal).Should().Be(1);
        ((int)DoorMode.RemainOpen).Should().Be(2);
        ((int)DoorMode.RemainClosed).Should().Be(3);

        ((int)LockState.Unknown).Should().Be(0);
        ((int)LockState.Locked).Should().Be(1);
        ((int)LockState.Unlocked).Should().Be(2);

        ((int)MagneticState.Unknown).Should().Be(0);
        ((int)MagneticState.Open).Should().Be(1);
        ((int)MagneticState.Closed).Should().Be(2);

        ((int)CommandOutcome.Succeeded).Should().Be(1);
        ((int)CommandOutcome.Failed).Should().Be(2);
        ((int)CommandOutcome.AcceptedUnconfirmed).Should().Be(3);
    }

    [Fact]
    public void ContractEnums_SerializeAsStableStrings()
    {
        JsonSerializer.Serialize(DoorCommand.AlwaysOpen).Should().Be("\"AlwaysOpen\"");
        JsonSerializer.Serialize(CommandOutcome.Succeeded).Should().Be("\"Succeeded\"");
        JsonSerializer.Serialize(DoorMode.Normal).Should().Be("\"Normal\"");
        JsonSerializer.Serialize(LockState.Locked).Should().Be("\"Locked\"");
        JsonSerializer.Serialize(MagneticState.Closed).Should().Be("\"Closed\"");
    }

    [Fact]
    public void CertificateTrustDecision_HasStableValuesAndStringJson()
    {
        ((int)CertificateTrustDecision.Unknown).Should().Be(0);
        ((int)CertificateTrustDecision.Trusted).Should().Be(1);
        ((int)CertificateTrustDecision.RequiresTrust).Should().Be(2);
        ((int)CertificateTrustDecision.Changed).Should().Be(3);
        JsonSerializer.Serialize(CertificateTrustDecision.Changed).Should().Be("\"Changed\"");
    }

    [Fact]
    public void CertificateObservationResponse_SerializesStrongTrustDecision()
    {
        var deviceId = new Guid("01234567-89ab-cdef-0123-456789abcdef");
        var response = new CertificateObservationResponse(
            deviceId,
            "sha256",
            CertificateTrustDecision.RequiresTrust);

        var json = JsonSerializer.Serialize(response);

        json.Should().Be(
            $"{{\"DeviceId\":\"{deviceId:D}\",\"ObservedCertificateSha256\":\"sha256\",\"TrustDecision\":\"RequiresTrust\"}}");
    }

    [Fact]
    public void Holiday_exception_name_round_trips_and_old_json_defaults_to_empty()
    {
        var holiday = new HolidayExceptionDto(
            "2026-10-01",
            "2026-10-07",
            [new ScheduleSegmentDto("00:00:00", "24:00:00", "RemainClosed")],
            "国庆节");

        var json = JsonSerializer.Serialize(holiday);
        var restored = JsonSerializer.Deserialize<HolidayExceptionDto>(json);
        var legacy = JsonSerializer.Deserialize<HolidayExceptionDto>(
            "{\"BeginDate\":\"2026-10-01\",\"EndDate\":\"2026-10-07\",\"Segments\":[]}");

        restored.Should().BeEquivalentTo(holiday);
        legacy.Should().NotBeNull();
        legacy!.Name.Should().BeEmpty();
    }

    [Theory]
    [InlineData("create-administrator")]
    [InlineData("login-request")]
    [InlineData("save-device")]
    [InlineData("trust-certificate")]
    [InlineData("door-command")]
    [InlineData("login-response")]
    public void SecretBearingContract_ToStringRedactsSecrets(string contractName)
    {
        object contract = contractName switch
        {
            "create-administrator" => new CreateAdministratorRequest("administrator", Password),
            "login-request" => new LoginRequest("administrator", Password),
            "save-device" => new SaveDeviceRequest(
                SessionToken,
                Guid.Empty,
                "Front door",
                "https",
                "192.0.2.1",
                443,
                "device-user",
                Password,
                1,
                10),
            "trust-certificate" => new TrustCertificateRequest(SessionToken, Guid.Empty, "sha256"),
            "door-command" => new DoorCommandRequest(
                SessionToken,
                Guid.Empty,
                1,
                DoorCommand.Open,
                false),
            "login-response" => new LoginResponse(
                true,
                SessionToken,
                DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
                null),
            _ => throw new ArgumentOutOfRangeException(nameof(contractName), contractName, null)
        };

        var diagnostic = contract.ToString();

        diagnostic.Should().NotContain(Password);
        diagnostic.Should().NotContain(SessionToken);
        diagnostic.Should().Contain("[REDACTED]");
    }
}
