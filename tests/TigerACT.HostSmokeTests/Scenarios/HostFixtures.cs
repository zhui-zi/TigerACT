using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using Advanced_Combat_Tracker;
using TigerACT.Host;

internal class BlockingPostNamazuModuleBase
{
    public static BlockingPostNamazuPlugin PostNamazu { get; } = new();
}

internal sealed class BlockingPostNamazuModule : BlockingPostNamazuModuleBase;

internal sealed class BlockingPostNamazuPlugin
{
    public static ManualResetEventSlim Started { get; } = new(initialState: false);

    public static ManualResetEventSlim Release { get; } = new(initialState: false);

    public static void Reset()
    {
        Started.Reset();
        Release.Reset();
    }

    public void DoAction(string command, string payload)
    {
        Started.Set();
        Release.Wait();
    }
}

public sealed class SilverDasherHostProbe : IActPluginV1
{
    internal const string WeaverRequest = "silverdasher-probe:weaver";
    internal const string WeaverResult = "SilverDasher Weaver probe: ";
    internal const string WeaverPassed = WeaverResult + "passed";

    public void InitPlugin(TabPage pluginScreenSpace, Label pluginStatusText)
    {
        pluginScreenSpace.Text = "Load order probe";
        pluginStatusText.Text = "probe ready";
        ActGlobals.oFormActMain.OnLogLineRead += OnLog;
    }

    private static void OnLog(bool imported, LogLineEventArgs args)
    {
        if (args.logLine != WeaverRequest) return;
        // The host isolates callback exceptions. Report failures before the runner times out.
        try
        {
            HostScenarios.ValidateSilverDasherWeaver();
            Console.WriteLine(WeaverPassed);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{WeaverResult}failed: {ex.GetBaseException()}");
        }
    }

    public void DeInitPlugin()
    {
        ActGlobals.oFormActMain.OnLogLineRead -= OnLog;
    }
}

public sealed class GenericActPluginHostFixture : IActPluginV1
{
    public void InitPlugin(TabPage pluginScreenSpace, Label pluginStatusText)
    {
        pluginScreenSpace.Text = "Generic Host fixture";
        pluginStatusText.Text = "generic ready";
        ActGlobals.oFormActMain.OnLogLineRead += OnLog;
    }

    private static void OnLog(bool imported, LogLineEventArgs args)
    {
        if (!args.logLine.StartsWith("generic-probe:", StringComparison.Ordinal)) return;
        var act = ActGlobals.oFormActMain;
        act.TTS($"{args.logLine}|{imported}|{act.CurrentZone}|{act.InCombat}|{HostPluginBridge.ResolveUploaderLogDirectory(null)}");
    }

    public void DeInitPlugin()
    {
        ActGlobals.oFormActMain.OnLogLineRead -= OnLog;
    }
}

internal sealed class ProcessLog
{
    private readonly object sync = new();
    private readonly StringBuilder output = new();
    private readonly StringBuilder error = new();

    public void AppendOutput(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (sync)
        {
            output.AppendLine(line);
        }
    }

    public void AppendError(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (sync)
        {
            error.AppendLine(line);
        }
    }

    public (string Output, string Error) Snapshot()
    {
        lock (sync)
        {
            return (output.ToString(), error.ToString());
        }
    }
}

internal class RecordingPostNamazuModuleBase
{
    public static RecordingPostNamazuPlugin PostNamazu { get; } = new();
}

internal sealed class RecordingPostNamazuModule : RecordingPostNamazuModuleBase;

internal sealed class RecordingPostNamazuPlugin
{
    public static ConcurrentQueue<(string Command, string Payload)> Invocations { get; } = new();

    public static void Reset() => Invocations.Clear();

    public void DoAction(string command, string payload)
        => Invocations.Enqueue((command, payload));
}

internal sealed class HostTestPipe : IAsyncDisposable
{
    public HostTestPipe(
        NamedPipeClientStream reader,
        NamedPipeClientStream writer)
    {
        Reader = reader;
        Writer = writer;
    }

    public NamedPipeClientStream Reader { get; }

    public NamedPipeClientStream Writer { get; }

    public async ValueTask DisposeAsync()
    {
        await Reader.DisposeAsync();
        await Writer.DisposeAsync();
    }
}
