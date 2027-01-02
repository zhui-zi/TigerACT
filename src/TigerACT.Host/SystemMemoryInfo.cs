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

        return ((long)memory.WorkingSetSize, (long)memory.PrivateUsage, CountLiveThreads(process));
    }

    private static int CountLiveThreads(nint process)
    {
        const uint PssCaptureThreads = 0x80;
        const uint PssWalkThreads = 3;
        const uint PssThreadFlagsTerminated = 1;
        const uint ErrorNoMoreItems = 259;
        if (PssCaptureSnapshot(process, PssCaptureThreads, 0, out var snapshot) != 0) return 0;
        try
        {
            if (PssWalkMarkerCreate(0, out var marker) != 0) return 0;
            try
            {
                // Snapshot totals include terminated workers while .NET retains their handles.
                // Walk PSS_WALK_THREADS to exclude entries marked PSS_THREAD_FLAGS_TERMINATED.
                var size = (uint)Marshal.SizeOf<ThreadEntry>();
                var count = 0;
                uint result;
                while ((result = PssWalkSnapshot(snapshot, PssWalkThreads, marker, out var entry, size)) == 0)
                {
                    if ((entry.Flags & PssThreadFlagsTerminated) == 0) count++;
                }
                return result == ErrorNoMoreItems ? count : 0;
            }
            finally { PssWalkMarkerFree(marker); }
        }
        finally { PssFreeSnapshot(process, snapshot); }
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
    private static extern uint PssWalkMarkerCreate(nint allocator, out nint marker);

    [DllImport("kernel32.dll")]
    private static extern uint PssWalkSnapshot(nint snapshot, uint informationClass, nint marker,
        out ThreadEntry buffer, uint bufferLength);

    [DllImport("kernel32.dll")]
    private static extern uint PssWalkMarkerFree(nint marker);

    [DllImport("kernel32.dll")]
    private static extern uint PssFreeSnapshot(nint process, nint snapshot);

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileTime
    {
        public uint Low, High;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ThreadEntry
    {
        public uint ExitStatus;
        public nint TebBaseAddress;
        public uint ProcessId, ThreadId;
        public nuint AffinityMask;
        public int Priority, BasePriority;
        public nint LastSyscallFirstArgument;
        public ushort LastSyscallNumber;
        public FileTime CreateTime, ExitTime, KernelTime, UserTime;
        public nint Win32StartAddress;
        public FileTime CaptureTime;
        public uint Flags;
        public ushort SuspendCount, SizeOfContextRecord;
        public nint ContextRecord;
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
