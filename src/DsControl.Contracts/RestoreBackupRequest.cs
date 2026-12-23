namespace DsControl.Contracts;

public sealed record RestoreBackupRequest(
    string SessionToken, string FileName, string Username, string Password, string Confirmation)
{
    public override string ToString() => $"{nameof(RestoreBackupRequest)} {{ [REDACTED] }}";
}
