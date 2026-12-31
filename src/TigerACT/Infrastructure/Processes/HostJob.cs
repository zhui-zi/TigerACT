using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TigerACT.Infrastructure.Processes;

internal static class HostJob
{
    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on Windows x64.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Limits
    {
        [FieldOffset(16)] public uint LimitFlags;
    }

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int length);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    internal static IDisposable? Attach(Process child)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) return null;
        var job = CreateJobObjectW(0, 0);
        var limits = new Limits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        try
        {
            if (!job.IsInvalid && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()) &&
                AssignProcessToJobObject(job, child.SafeHandle)) return job;
        }
        catch (InvalidOperationException) { }
        job.Dispose();
        return null;
    }
}
