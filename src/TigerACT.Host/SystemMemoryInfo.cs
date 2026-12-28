using System.Runtime.InteropServices;

namespace TigerACT.Host;

internal static class SystemMemoryInfo
{
    // Process.Threads and the managed memory counters enumerate the system process list.
    // A heartbeat only needs this Host's counters, even when system commit is scarce.
    public static (long WorkingSet, long PrivateBytes, int ThreadCount) ReadHostCounters()
    {
        var process = GetCurrentProcess();
        var memory = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        if (!K32GetProcessMemoryInfo(process, ref memory, memory.Size)) memory = default;

        const uint captureThreads = 0x80;
        const uint threadInformation = 5;
        var threads = 0;
        if (PssCaptureSnapshot(process, captureThreads, 0, out var snapshot) == 0)
        {
            try
            {
                if (PssQuerySnapshot(snapshot, threadInformation, out var info,
                        (uint)Marshal.SizeOf<ThreadInformation>()) == 0)
                    threads = (int)info.Count;
            }
            finally { PssFreeSnapshot(process, snapshot); }
        }
        return ((long)memory.WorkingSetSize, (long)memory.PrivateUsage, threads);
    }

    public static long GetAvailablePhysicalMemoryBytes()
    {
        var status = new MemoryStatusEx
        {
            Length = checked((uint)Marshal.SizeOf<MemoryStatusEx>()),
        };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return 0;
        }

        return status.AvailablePhysicalMemory > long.MaxValue
            ? long.MaxValue
            : checked((long)status.AvailablePhysicalMemory);
    }

    // The Host is Windows-only. Querying the kernel avoids treating the managed GC budget
    // as system headroom when deciding whether a leaking compatibility process is urgent.
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, ref ProcessMemoryCounters counters, uint size);

    [DllImport("kernel32.dll")]
    private static extern uint PssCaptureSnapshot(nint process, uint flags, uint contextFlags, out nint snapshot);

    [DllImport("kernel32.dll")]
    private static extern uint PssQuerySnapshot(nint snapshot, uint kind, out ThreadInformation info, uint size);

    [DllImport("kernel32.dll")]
    private static extern uint PssFreeSnapshot(nint process, nint snapshot);

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInformation
    {
        public uint Count, ContextLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage;
        public nuint PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysicalMemory;
        public ulong AvailablePhysicalMemory;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}
