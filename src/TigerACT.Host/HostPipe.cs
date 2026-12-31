using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace TigerACT.Host;

internal static class HostPipe
{
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    internal static bool IsParent(NamedPipeServerStream pipe, int parent)
        => parent > 0 && GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) && pid == parent;

    internal static NamedPipeServerStream Create(string name, PipeDirection direction, int count = 1)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new UnauthorizedAccessException("Missing Windows user.");
        var security = new PipeSecurity();
        security.SetOwner(owner);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        var options = PipeOptions.Asynchronous;
        if (count == 1) options |= PipeOptions.FirstPipeInstance;
        return NamedPipeServerStreamAcl.Create(name, direction, count, PipeTransmissionMode.Byte,
            options, 0, 0, security);
    }
}
