using System.Security.Cryptography;

namespace DsControl.Core.Authentication;

public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    public const int Iterations = 600_000;
    public const int SaltSize = 32;
    public const int OutputSize = 32;
    public const int MaximumPasswordLength = 1024;

    public PasswordHash Hash(string password)
    {
        ValidatePasswordForHashing(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[]? hash = null;
        try
        {
            hash = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                Iterations,
                HashAlgorithmName.SHA256,
                OutputSize);
            return new PasswordHash(salt, hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            if (hash is not null)
            {
                CryptographicOperations.ZeroMemory(hash);
            }
        }
    }

    public bool Verify(string password, PasswordHash passwordHash)
    {
        if (password is null || password.Length > MaximumPasswordLength || passwordHash is null)
        {
            return false;
        }

        var salt = passwordHash.Salt;
        var expectedHash = passwordHash.Hash;
        if (salt.Length != SaltSize || expectedHash.Length != OutputSize)
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(expectedHash);
            return false;
        }

        byte[]? actualHash = null;
        try
        {
            actualHash = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                Iterations,
                HashAlgorithmName.SHA256,
                OutputSize);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        finally
        {
            if (actualHash is not null)
            {
                CryptographicOperations.ZeroMemory(actualHash);
            }

            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(expectedHash);
        }
    }

    private static void ValidatePasswordForHashing(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (password.Length > MaximumPasswordLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(password),
                $"Password cannot exceed {MaximumPasswordLength} characters.");
        }
    }
}
