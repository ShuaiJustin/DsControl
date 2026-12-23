using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using DsControl.Core.Security;

namespace DsControl.Infrastructure.Security;

public sealed class WindowsCredentialStore : IDeviceCredentialStore
{
    private const uint CredentialTypeGeneric = 1;
    private const uint CredentialPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumCredentialBlobSize = 5 * 512;

    public Task WriteAsync(
        string target,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var credentialBlobSize = Encoding.Unicode.GetByteCount(password);
        if (credentialBlobSize > MaximumCredentialBlobSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(password),
                $"The encoded password cannot exceed {MaximumCredentialBlobSize} bytes.");
        }

        EnsureWindows();

        var passwordBytes = Encoding.Unicode.GetBytes(password);
        var passwordHandle = default(GCHandle);
        try
        {
            passwordHandle = GCHandle.Alloc(passwordBytes, GCHandleType.Pinned);
            var credential = new NativeCredentialForWrite
            {
                Type = CredentialTypeGeneric,
                TargetName = target,
                CredentialBlobSize = (uint)passwordBytes.Length,
                CredentialBlob = passwordHandle.AddrOfPinnedObject(),
                Persist = CredentialPersistLocalMachine,
                UserName = username,
            };

            if (!CredWriteW(ref credential, 0))
            {
                throw CreateNativeException(Marshal.GetLastWin32Error(), "write a credential");
            }

            return Task.CompletedTask;
        }
        finally
        {
            try
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
            }
            finally
            {
                if (passwordHandle.IsAllocated)
                {
                    passwordHandle.Free();
                }
            }
        }
    }

    public Task<string?> ReadPasswordAsync(
        string target,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        EnsureWindows();

        var credentialPointer = IntPtr.Zero;
        try
        {
            if (!CredReadW(target, CredentialTypeGeneric, 0, out credentialPointer))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorNotFound)
                {
                    return Task.FromResult<string?>(null);
                }

                throw CreateNativeException(error, "read a credential");
            }

            var credential = Marshal.PtrToStructure<NativeCredentialForRead>(credentialPointer);
            if (credential.CredentialBlobSize > MaximumCredentialBlobSize ||
                (credential.CredentialBlobSize & 1) != 0 ||
                (credential.CredentialBlobSize != 0 && credential.CredentialBlob == IntPtr.Zero))
            {
                throw new InvalidDataException("The stored credential contains a malformed password blob.");
            }

            var passwordBytes = new byte[(int)credential.CredentialBlobSize];
            try
            {
                if (passwordBytes.Length != 0)
                {
                    Marshal.Copy(
                        credential.CredentialBlob,
                        passwordBytes,
                        0,
                        passwordBytes.Length);
                }

                return Task.FromResult<string?>(Encoding.Unicode.GetString(passwordBytes));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
            }
        }
        finally
        {
            if (credentialPointer != IntPtr.Zero)
            {
                CredFree(credentialPointer);
            }
        }
    }

    public Task DeleteAsync(string target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        EnsureWindows();

        if (!CredDeleteW(target, CredentialTypeGeneric, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
            {
                throw CreateNativeException(error, "delete a credential");
            }
        }

        return Task.CompletedTask;
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Windows Credential Manager is available only on Windows.");
        }
    }

    private static Win32Exception CreateNativeException(int error, string operation) =>
        new(error, $"Windows Credential Manager failed to {operation} (error {error}).");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredentialForWrite
    {
        public uint Flags;
        public uint Type;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string TargetName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Comment;

        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? TargetAlias;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string UserName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredentialForRead
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport(
        "Advapi32.dll",
        EntryPoint = "CredWriteW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(
        [In] ref NativeCredentialForWrite credential,
        uint flags);

    [DllImport(
        "Advapi32.dll",
        EntryPoint = "CredReadW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(
        [MarshalAs(UnmanagedType.LPWStr)] string target,
        uint type,
        uint flags,
        out IntPtr credential);

    [DllImport(
        "Advapi32.dll",
        EntryPoint = "CredDeleteW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(
        [MarshalAs(UnmanagedType.LPWStr)] string target,
        uint type,
        uint flags);

    [DllImport("Advapi32.dll", EntryPoint = "CredFree", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
