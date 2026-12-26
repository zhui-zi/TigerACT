using System.IO;
using System.Windows.Forms;

namespace TigerACT.Host;

public static partial class HostPluginBridge
{
    private sealed class StartupReads
    {
        public long RetryUntil;
        public IOException? TimedOut;
    }

    private static volatile StartupReads? startupReads;

    internal static void DuringTriggernometryStartup(Action load)
    {
        startupReads = new();
        try { load(); }
        finally { startupReads = null; }
    }

    public static FileStream OpenTriggernometryInput(string path, FileMode mode, FileAccess access)
    {
        var startup = startupReads;
        if (startup == null || mode != FileMode.Open || access != FileAccess.Read)
            return File.Open(path, mode, access);
        return ReadShared(path, startup);
    }

    public static StreamReader ReadTriggernometryInput(string path)
        => startupReads is { } startup ? new StreamReader(ReadShared(path, startup)) : new StreamReader(path);

    private static FileStream ReadShared(string path, StartupReads startup)
    {
        // All startup files share one retry window so multiple locks cannot exhaust the Host timeout.
        while (true)
        {
            try
            {
                return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                var now = Environment.TickCount64;
                Interlocked.CompareExchange(ref startup.RetryUntil, now + 2000, 0);
                if (now >= Volatile.Read(ref startup.RetryUntil))
                {
                    startup.TimedOut = ex;
                    throw;
                }
                Thread.Sleep(50);
            }
        }
    }

    internal static bool IsTriggernometryStartupLock(Exception error, MessageBoxButtons buttons)
        => buttons == MessageBoxButtons.OK && error is IOException && startupReads?.TimedOut == error;

    public static DialogResult ShowTriggernometryReadError(IWin32Window? owner, string text, string caption,
        MessageBoxButtons buttons, MessageBoxIcon icon, Exception error)
    {
        if (!IsTriggernometryStartupLock(error, buttons))
            return MessageBox.Show(owner, text, caption, buttons, icon);

        Console.Error.WriteLine($"Triggernometry startup read failed: {text}");
        ReportException("triggernometry", "Startup read", error);
        return DialogResult.OK;
    }
}
