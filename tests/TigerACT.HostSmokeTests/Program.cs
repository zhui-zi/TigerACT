Environment.SetEnvironmentVariable("TIGERACT_DRAW_DIAG", "1");
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length == 3 && args[0] == "--manual-plugins")
{
    ManualPluginSmokeTests.Run(args[1], args[2]);
    return;
}

if (args.Length == 2 && args[0] == "--simulant-static")
{
    SimulantSmokeTests.RunStatic(args[1]);
    return;
}
if (args.Length == 3 && args[0] is "--simulant" or "--simulant-only")
{
    SimulantSmokeTests.RunOriginal(args[1], args[2], args[0] == "--simulant-only");
    return;
}

if (args.Length == 1 && args[0] == "--trigger-reliability")
{
    Environment.ExitCode = (await TriggerReliabilityTests.RunAsync()).Count == 0 ? 0 : 1;
    return;
}

var probe = args.Length == 4 ? args[0] : null;
var paths = probe is null ? args : args[1..];
if (paths.Length is < 1 or > 3 || paths[0].StartsWith("--", StringComparison.Ordinal))
    throw new ArgumentException("Expected Host.exe and optional plugin/config paths.");
await new HostScenarios(paths).RunAsync(probe);
