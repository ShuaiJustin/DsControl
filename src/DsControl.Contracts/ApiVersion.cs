namespace DsControl.Contracts;

public static class ApiVersion
{
    // Polling without renewing a session and controlled restore require both peers to support v2.
    public const int Current = 2;
}
