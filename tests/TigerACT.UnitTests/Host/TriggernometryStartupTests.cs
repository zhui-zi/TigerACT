using System.Diagnostics;
using System.Windows.Forms;
using TigerACT.Host;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "plugins")]
public sealed class TriggernometryStartupTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("TigerACT-tn-startup-");
    private string PathName => Path.Combine(root.FullName, "Config", "Triggernometry.config.xml");

    public TriggernometryStartupTests()
    {
        root.CreateSubdirectory("Config");
        File.WriteAllText(PathName, "<Configuration />");
    }

    public void Dispose() => root.Delete(true);

    [Fact]
    public void OnlyStartupReadsShareFiles()
    {
        using var other = File.OpenRead(PathName);
        HostPluginBridge.DuringTriggernometryStartup(() =>
        {
            using var input = HostPluginBridge.OpenTriggernometryInput(PathName, FileMode.Open, FileAccess.Read);
            using var text = HostPluginBridge.ReadTriggernometryInput(PathName);
            Assert.Equal("<Configuration />", text.ReadToEnd());
            Assert.Throws<IOException>(() => HostPluginBridge.OpenTriggernometryInput(PathName, FileMode.Open, FileAccess.Write));
        });
        Assert.Throws<IOException>(() => HostPluginBridge.OpenTriggernometryInput(PathName, FileMode.Open, FileAccess.Read));
    }

    [Fact]
    public async Task ShortLockReleasesBeforeStartupFails()
    {
        using var other = File.Open(PathName, FileMode.Open, FileAccess.Write, FileShare.None);
        var cancellation = TestContext.Current.CancellationToken;
        var release = Task.Run(async () =>
        {
            await Task.Delay(100, cancellation);
            other.Dispose();
        }, cancellation);
        HostPluginBridge.DuringTriggernometryStartup(() =>
        {
            using var text = HostPluginBridge.ReadTriggernometryInput(PathName);
            Assert.Equal("<Configuration />", text.ReadToEnd());
        });
        await release;
    }

    [Fact]
    public void PersistentLockOnlyRedirectsItsOwnStartupNotice()
    {
        using var other = File.Open(PathName, FileMode.Open, FileAccess.Write, FileShare.None);
        IOException? failure = null;
        HostPluginBridge.DuringTriggernometryStartup(() =>
        {
            var elapsed = Stopwatch.StartNew();
            failure = Assert.Throws<IOException>(() => HostPluginBridge.ReadTriggernometryInput(PathName));
            Assert.InRange(elapsed.ElapsedMilliseconds, 1800L, 5000L);
            Assert.True(HostPluginBridge.IsTriggernometryStartupLock(failure, MessageBoxButtons.OK));
            Assert.False(HostPluginBridge.IsTriggernometryStartupLock(failure, MessageBoxButtons.YesNo));
            Assert.False(HostPluginBridge.IsTriggernometryStartupLock(new IOException(), MessageBoxButtons.OK));
            var missing = Assert.Throws<FileNotFoundException>(() => HostPluginBridge.ReadTriggernometryInput(PathName + ".missing"));
            Assert.False(HostPluginBridge.IsTriggernometryStartupLock(missing, MessageBoxButtons.OK));
        });
        Assert.False(HostPluginBridge.IsTriggernometryStartupLock(failure!, MessageBoxButtons.OK));
    }

    [Fact]
    public void RecoveryDoesNotReplaceAnInProgressWrite()
    {
        File.WriteAllText(PathName + ".previous", "<Configuration />");
        using (var writing = File.Open(PathName, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            TriggernometryConfigurationRecovery.TryRecover(root.FullName);
            Assert.Empty(Directory.EnumerateFiles(root.FullName, "*.corrupt-*.xml", SearchOption.AllDirectories));
        }
        Assert.Empty(File.ReadAllBytes(PathName));
    }
}
