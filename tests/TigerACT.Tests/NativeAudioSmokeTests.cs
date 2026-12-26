using TigerACT.Audio;

internal static class NativeAudioSmokeTests
{
    public static void Run()
    {
        var devices = AudioDeviceCatalog.GetActiveOutputDevices();
        using var resolved = AudioDeviceCatalog.TryResolveOutputDevice(
            "{0.0.0.00000000}.{non-existent-device-id}",
            out var fellBack);
        if (devices.Count > 0)
        {
            if (resolved is null)
                throw new InvalidOperationException("Disconnected device ID should fall back to the default active WASAPI device.");
            if (!fellBack)
                throw new InvalidOperationException("Fallback flag should be true when requested device ID does not exist.");
        }
        Console.WriteLine($"PASS  WASAPI output device discovery ({devices.Count} active devices)");
    }
}
