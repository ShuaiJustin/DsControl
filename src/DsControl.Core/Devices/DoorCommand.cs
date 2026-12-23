using System.Text.Json.Serialization;

namespace DsControl.Core.Devices;

[JsonConverter(typeof(JsonStringEnumConverter<DoorCommand>))]
public enum DoorCommand
{
    Unknown = 0,
    Open = 1,
    Close = 2,
    AlwaysOpen = 3,
    AlwaysClosed = 4
}

[JsonConverter(typeof(JsonStringEnumConverter<DoorMode>))]
public enum DoorMode
{
    Unknown = 0,
    Normal = 1,
    RemainOpen = 2,
    RemainClosed = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<LockState>))]
public enum LockState
{
    Unknown = 0,
    Locked = 1,
    Unlocked = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<MagneticState>))]
public enum MagneticState
{
    Unknown = 0,
    Open = 1,
    Closed = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<CommandOutcome>))]
public enum CommandOutcome
{
    Unknown = 0,
    Succeeded = 1,
    Failed = 2,
    AcceptedUnconfirmed = 3
}

public static class DoorCommandExtensions
{
    public static bool RequiresConfirmation(this DoorCommand command) => command switch
    {
        DoorCommand.Open or DoorCommand.Close => false,
        DoorCommand.AlwaysOpen or DoorCommand.AlwaysClosed => true,
        _ => throw new ArgumentOutOfRangeException(nameof(command), command, null)
    };

    public static string ToIsapiValue(this DoorCommand command) => command switch
    {
        DoorCommand.Open => "open",
        DoorCommand.Close => "close",
        DoorCommand.AlwaysOpen => "alwaysOpen",
        DoorCommand.AlwaysClosed => "alwaysClose",
        _ => throw new ArgumentOutOfRangeException(nameof(command), command, null)
    };
}
