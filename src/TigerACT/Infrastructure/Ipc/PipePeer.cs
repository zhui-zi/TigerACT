using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TigerACT.Infrastructure.Ipc;

internal static class PipePeer
{
    internal static int VerifyServer(NamedPipeClientStream pipe, int? expectedId)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var id))
            throw new IOException("Could not identify the pipe server.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (id == 0 || (expectedId.HasValue && id != expectedId.Value))
            throw new IOException("The pipe server does not match the expected process.");
        return id;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int serverProcessId);
}
