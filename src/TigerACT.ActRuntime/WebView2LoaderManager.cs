using System.Runtime.InteropServices;

namespace TigerACT.ActRuntime;

internal sealed class WebView2LoaderManager
{
    internal static readonly SemaphoreSlim WebViewInitializationGate = new(1, 1);
    private static readonly object Sync = new();
    private static nint handle;
    private static string? loadedPath;
    private static int users;
    private bool acquired;

    internal void Acquire(string path)
    {
        var fullPath = Path.GetFullPath(path);
        lock (Sync)
        {
            if (handle == 0)
            {
                handle = NativeLibrary.Load(fullPath);
                loadedPath = fullPath;
            }
            else if (!string.Equals(loadedPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"WebView2Loader.dll is already loaded from '{loadedPath}'.");
            }

            if (acquired) return;
            acquired = true;
            users++;
        }
    }

    internal void Release()
    {
        lock (Sync)
        {
            if (!acquired) return;
            acquired = false;
            if (--users != 0) return;
            NativeLibrary.Free(handle);
            handle = 0;
            loadedPath = null;
        }
    }
}
