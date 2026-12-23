namespace DsControl.Core.Authentication;

public sealed record PasswordHash
{
    private readonly byte[] _salt;
    private readonly byte[] _hash;

    public PasswordHash(byte[] Salt, byte[] Hash)
    {
        ArgumentNullException.ThrowIfNull(Salt);
        ArgumentNullException.ThrowIfNull(Hash);
        _salt = (byte[])Salt.Clone();
        _hash = (byte[])Hash.Clone();
    }

    public byte[] Salt => (byte[])_salt.Clone();

    public byte[] Hash => (byte[])_hash.Clone();

    public override string ToString() =>
        $"{nameof(PasswordHash)} {{ Salt = [REDACTED], Hash = [REDACTED] }}";
}

public interface IPasswordHasher
{
    PasswordHash Hash(string password);

    bool Verify(string password, PasswordHash passwordHash);
}
