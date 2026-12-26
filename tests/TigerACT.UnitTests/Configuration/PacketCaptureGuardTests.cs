using System.ComponentModel;
using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "runtime")]
public sealed class PacketCaptureGuardTests
{
    [Theory]
    [InlineData("deucalion.dll")]
    [InlineData("DEUCALION-1.5.1.DLL")]
    [InlineData(@"C:\Plugins\Deucalion-1.5.1.dll")]
    [InlineData("plugins/deucalion-preview.dll")]
    public void AutomaticCaptureAvoidsLoadedDeucalion(string module)
    {
        var result = PacketCaptureGuard.Resolve(ParserCaptureMode.Auto, true, () => ["kernel32.dll", module]);
        Assert.Equal((true, ParserCaptureBackend.ClientHookAutoFallback, true), result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForcedPacketCaptureRejectsConflicts(bool verified)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            PacketCaptureGuard.Resolve(ParserCaptureMode.OpcodePacket, verified, () => ["deucalion-1.5.1.dll"]));
        Assert.Contains("Deucalion", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ParserCaptureMode.Auto, true)]
    [InlineData(ParserCaptureMode.OpcodePacket, true)]
    [InlineData(ParserCaptureMode.OpcodePacket, false)]
    public void UnrelatedModulesPreservePacketCapture(ParserCaptureMode mode, bool verified)
    {
        var result = PacketCaptureGuard.Resolve(mode, verified, () =>
        [
            "foo-deucalion.dll", "deucalionhelper.dll", "deucalion-1.5.1.exe",
            "deucalion.dll.bak", @"C:\deucalion-1.5.1.dll\other.dll",
        ]);
        Assert.Equal((false, ParserCaptureBackend.OpcodePacket, false), result);
    }

    [Theory]
    [InlineData(ParserCaptureMode.Auto, false, ParserCaptureBackend.ClientHookAutoFallback)]
    [InlineData(ParserCaptureMode.ClientHook, true, ParserCaptureBackend.ClientHookForced)]
    [InlineData(ParserCaptureMode.ClientHook, false, ParserCaptureBackend.ClientHookForced)]
    public void ClientCaptureSkipsModuleProbe(ParserCaptureMode mode, bool verified, ParserCaptureBackend expected)
    {
        var probes = 0;
        var result = PacketCaptureGuard.Resolve(mode, verified, () =>
        {
            probes++;
            return ["deucalion.dll"];
        });
        Assert.Equal(0, probes);
        Assert.Equal((true, expected, false), result);
    }

    [Fact]
    public void FailedModuleEnumerationPreventsPacketCapture()
    {
        static IEnumerable<string> Unavailable()
        {
            yield return "kernel32.dll";
            throw new Win32Exception(5);
        }

        var result = PacketCaptureGuard.Resolve(ParserCaptureMode.Auto, true, Unavailable);
        Assert.Equal((true, ParserCaptureBackend.ClientHookAutoFallback, false), result);
        Assert.Throws<InvalidOperationException>(() =>
            PacketCaptureGuard.Resolve(ParserCaptureMode.OpcodePacket, true, Unavailable));
    }

    [Fact]
    public void RestartChecksForExternalCaptureLoadedAfterInitialStartup()
    {
        var modules = new List<string> { "kernel32.dll" };
        ParserCaptureBackend Start() =>
            PacketCaptureGuard.Resolve(ParserCaptureMode.Auto, true, () => modules).Backend;
        Assert.Equal(ParserCaptureBackend.OpcodePacket, Start());
        modules.Add("deucalion-1.5.1.dll");
        var fallback = Start();
        Assert.Equal(ParserCaptureBackend.ClientHookAutoFallback, fallback);
        Assert.False(new ParserCaptureStatus(ParserCaptureMode.Auto, fallback, "test", true, [], [], "").IsRankingSafe);
        modules.RemoveAt(1);
        Assert.Equal(ParserCaptureBackend.OpcodePacket, Start());
    }

    [Fact]
    public void CurrentProcessProbeFindsWindowsRuntime()
        => Assert.Contains(PacketCaptureGuard.CurrentModules(),
            name => string.Equals(Path.GetFileName(name), "kernel32.dll", StringComparison.OrdinalIgnoreCase));
}
