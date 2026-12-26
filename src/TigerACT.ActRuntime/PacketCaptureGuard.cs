using System.ComponentModel;
using System.Diagnostics;

namespace TigerACT.ActRuntime;

internal static class PacketCaptureGuard
{
    internal static IEnumerable<string> CurrentModules()
    {
        using var process = Process.GetCurrentProcess();
        var modules = process.Modules;
        try
        {
            foreach (ProcessModule module in modules) yield return module.ModuleName;
        }
        finally
        {
            foreach (ProcessModule module in modules) module.Dispose();
        }
    }

    private static bool IsDeucalion(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("deucalion.dll", StringComparison.OrdinalIgnoreCase) ||
               (name.StartsWith("deucalion-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
    }

    internal static (bool UseClientHooks, ParserCaptureBackend Backend, bool DeucalionLoaded) Resolve(
        ParserCaptureMode configuredMode, bool verified, Func<IEnumerable<string>> loadedModules)
    {
        var plan = Day0ParserPolicy.ResolveBackend(configuredMode, verified);
        if (plan.UseClientHooks) return (true, plan.Backend, false);

        // Deucalion can outlive external ACT. Check the game process on every parser start
        // before a new ZoneDown callback can enter an existing receive chain.
        try
        {
            if (!loadedModules().Any(IsDeucalion)) return (false, plan.Backend, false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            if (configuredMode == ParserCaptureMode.OpcodePacket)
                throw new InvalidOperationException("无法检查标准采集冲突，请切换为自动或备用采集。", ex);
            return (true, ParserCaptureBackend.ClientHookAutoFallback, false);
        }

        if (configuredMode == ParserCaptureMode.OpcodePacket)
            throw new InvalidOperationException("外部 ACT 的 Deucalion 已加载。请改用自动或备用采集，或关闭外部 ACT 后重启游戏。");
        return (true, ParserCaptureBackend.ClientHookAutoFallback, true);
    }
}
