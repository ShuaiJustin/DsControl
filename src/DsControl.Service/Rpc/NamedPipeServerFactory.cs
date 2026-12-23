using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using DsControl.Contracts.Rpc;

namespace DsControl.Service.Rpc;

public interface INamedPipeServerFactory
{
    NamedPipeServerStream Create(string pipeName);
}

public sealed class SecureNamedPipeServerFactory : INamedPipeServerFactory
{
    public NamedPipeServerStream Create(string pipeName)
    {
        DsControlRpcClient.ValidatePipeName(pipeName);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Secure named pipes require Windows.");
        }

        var authenticatedUsers = new SecurityIdentifier(
            WellKnownSidType.AuthenticatedUserSid,
            null);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var owner = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The service identity is unavailable.");
        // Clients only connect to an existing instance. Granting CreateNewInstance
        // would let any local process publish a competing server with the same pipe
        // name and receive administrator credentials from the desktop client.
        const PipeAccessRights clientRights = PipeAccessRights.ReadWrite;
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(owner);
        security.AddAccessRule(new PipeAccessRule(
            network,
            clientRights,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            authenticatedUsers,
            clientRights,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            owner,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            inBufferSize: 0,
            outBufferSize: 0,
            security,
            HandleInheritability.None,
            (PipeAccessRights)0);
    }
}
