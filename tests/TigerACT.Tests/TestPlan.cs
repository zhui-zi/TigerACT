using System.Diagnostics;
using System.Reflection;
using Dalamud.Plugin.Services;
using TigerACT.Infrastructure.Logging;

internal sealed class TestPlan
{
    private sealed record Check(string Name, Func<Task> Run, string? Requires);
    private readonly List<Check> checks = [];

    private static readonly string[] UnitGroups =
        ["profile", "stats", "replay", "policy", "runtime", "audio", "upload", "mcp", "runtime-compat", "plugins"];

    private static readonly Dictionary<string, string[]> Suites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["quick"] = ["runner", "unit", "mcp", "profile", "stats", "replay", "downloads", "policy"],
        ["integration"] = ["audio", "ui", "upload", "raidboss", "host", "recovery", "simulant", "compat"],
        ["package"] = ["load", "downloads", "assets", "policy", "scanner"],
        ["release"] = ["quick", "runtime", "package", "integration"],
        ["stress"] = ["sustained", "recovery"],
        ["all"] = ["release", "stress"],
        ["load"] = ["profile", "unload"],
        ["host"] = ["downloads", "assets", "plugins", "manual"],
        ["simulant"] = ["assets", "simulant-only", "simulant-shared"],
        ["compat"] = ["assets", "runtime-compat"],
    };

    internal static void List()
    {
        Console.WriteLine("TigerACT.Tests [suite | group | file.log | file.zip] ...  (default: quick)");
        foreach (var suite in Suites)
            Console.WriteLine($"  {suite.Key,-14} {string.Join(' ', suite.Value)}");
        Console.WriteLine("Groups: " + string.Join(' ', Catalog("").Select(c => c.Group).Distinct()));
    }

    private static IEnumerable<(string Group, Check Test)> Catalog(string root, IReadOnlySet<string>? groups = null)
    {
        var tests = new List<(string, Check)>();
        void Add(string group, string name, Func<Task> run, string? requires = null)
            => tests.Add((group, new Check(name, run, requires)));
        void Sync(string group, string name, Action run)
            => Add(group, name, () => { run(); return Task.CompletedTask; });

        var extensions = Environment.GetEnvironmentVariable("TIGERACT_TEST_EXTENSIONS") ?? Path.Combine(root, "extensions");
        var child = new TestProcess(root, extensions);
        Sync("runner", "runner.selection", VerifySelection);
        Add("mcp", "mcp.read-only", () => child.RunAsync("McpTests", TestPaths.Package));
        Add("unit", "unit.xunit", () => child.RunUnitAsync(UnitGroups, groups ?? new HashSet<string>()));
        Sync("profile", "profile.migration", () => ProfileTests.Run(root));
        Add("unload", "load.isolation", () => PackagedLoadTests.RunAsync(root));
        Sync("stats", "stats.incremental", () => IncrementalSnapshotTests.Run());
        Sync("stats", "stats.drilldown", CombatDrilldownSmokeTests.Run);
        Add("replay", "replay.roundtrip", () => LogReplayAndExportSmokeTests.RunAsync(root));
        Add("downloads", "downloads.integrity", () => RuntimeDownloadTests.RunAsync(root,
            new PluginLogger(DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>())));
        Add("policy", "extensions.policy", () => ManualExtensionTests.RunAsync(root, false));

        Sync("runtime", "runtime.statistics", NotActStatisticsSmokeTests.Run);
        Sync("runtime", "runtime.subscriptions", CactbotSubscriptionTests.Run);
        Sync("runtime", "runtime.alliance", AllianceRosterSmokeTests.Run);
        Sync("runtime", "runtime.worker", CombatFrameWorkerTests.Run);
        Sync("runtime", "runtime.crowded", () => CrowdedEncounterSmokeTests.Run());
        Sync("runtime", "runtime.fallback", FallbackCombatEventSmokeTests.Run);
        Sync("runtime", "runtime.missing-status", MissingStatusManagerSmokeTests.Run);
        Sync("runtime", "runtime.reset", EncounterResetSmokeTests.Run);
        Add("runtime", "runtime.adapter", () => EncounterResetSmokeTests.AdapterAsync(root));
        Add("runtime", "runtime.history", () => EncounterHistorySmokeTests.RunAsync(root));
        Add("runtime", "runtime.phases", () => ProgressionPhaseSmokeTests.RunAsync(root));
        Add("runtime", "runtime.ordering", async () =>
        {
            var failures = await TriggerEventOrderingSmokeTests.RunAsync(root);
            if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
        });
        Sync("sustained", "stress.30000-actions", () => CrowdedEncounterSmokeTests.Run(30000));

        Sync("audio", "audio.wasapi", NativeAudioSmokeTests.Run);
        Sync("ui", "ui.native", () => NativeUiTests.Run(root));
        Add("upload", "upload.local", () => FflogsUploadSmokeTests.RunAsync(root));
        Add("raidboss", "raidboss.webview", () => RaidbossTests.Run(root));
        Add("raidboss", "standalone.webview", () => StandaloneOverlayTests.Run(root));

        var simulant = Path.Combine(extensions, "simulant", "Simulant.dll");
        string[] hostArguments = [];
        Add("assets", "package.assets", async () => hostArguments = await PackageTests.Run(root, extensions));
        Add("plugins", "host.plugins", () => child.RunAsync("HostSmokeTests", hostArguments), "package.assets");
        Add("manual", "host.manual", () => ManualExtensionTests.RunAsync(root, true));
        Add("recovery", "host.recovery", () => ManualExtensionTests.RunAsync(root, true, recovery: true));
        Add("simulant-only", "host.simulant-only", () => child.RunAsync("HostSmokeTests",
            "--simulant-only", simulant, extensions), "package.assets");
        Add("simulant-shared", "host.simulant-shared", () => child.RunAsync("HostSmokeTests",
            "--simulant", simulant, extensions), "package.assets");
        Add("runtime-compat", "runtime.compatibility", () => child.RunAsync("RuntimeSmokeTests",
            Path.Combine(extensions, "triggernometry", "Triggernometry.dll"),
            Path.Combine(extensions, "postnamazu", "PostNamazu.dll")), "package.assets");
        Add("scanner", "scanner.handles", () => child.RunAsync("ScannerSmokeTests"));
        return tests;
    }

    internal static TestPlan Create(string[] args, string root)
    {
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var catalog = Catalog(root, groups).ToArray();
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Select(string group)
        {
            if (!groups.Add(group)) return;
            if (Suites.TryGetValue(group, out var members))
            {
                foreach (var member in members) Select(member);
                return;
            }
            var matches = catalog.Where(c => group.Equals(c.Group, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) throw new ArgumentException($"Unknown test group '{group}'.");
            foreach (var (_, test) in matches)
            {
                selected.Add(test.Name);
                if (test.Requires is not null) selected.Add(test.Requires);
            }
        }

        foreach (var arg in args.Length == 0 ? new[] { "quick" } : args)
        {
            if (Path.GetExtension(arg).ToLowerInvariant() is ".log" or ".zip")
            {
                if (!File.Exists(arg)) throw new ArgumentException($"Missing log file '{arg}'.");
                files.Add(Path.GetFullPath(arg));
            }
            else Select(arg);
        }

        if (groups.Overlaps(UnitGroups)) selected.Add("unit.xunit");
        var plan = new TestPlan();
        plan.checks.AddRange(catalog.Select(c => c.Test).Where(c => selected.Contains(c.Name)));
        foreach (var path in files)
            plan.checks.Add(new Check($"local.{plan.checks.Count + 1}", () => LocalLogTest.RunAsync(path, root), null));
        if (plan.checks.Count == 0) throw new ArgumentException("No checks selected.");
        return plan;
    }

    private static void VerifySelection()
    {
        foreach (var invalid in new[] { new[] { "statz" }, new[] { "stats", "statz" }, new[] { "" } })
        {
            try { Create(invalid, ""); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Invalid selection succeeded.");
        }
        var quick = Create([], "").checks;
        if (quick.Count != Create(["quick", "stats", "QUICK"], "").checks.Count ||
            quick.Any(c => c.Name.StartsWith("host.") || c.Name.StartsWith("package.")))
            throw new InvalidOperationException("Default selection or deduplication failed.");
        if (Create(["unit"], "").checks is not [{ Name: "unit.xunit" }] ||
            Create(["stats", "replay"], "").checks.Count(c => c.Name == "unit.xunit") != 1 ||
            Create(["ui"], "").checks.Any(c => c.Name == "unit.xunit"))
            throw new InvalidOperationException("Invalid xUnit selection.");
        var all = Create(["all"], "").checks;
        var release = Create(["release"], "").checks;
        if (all.Select(c => c.Name).Distinct().Count() != Catalog("").Count() ||
            !release.Select(c => c.Name).SequenceEqual(all.Select(c => c.Name).Where(name => !name.StartsWith("stress."))))
            throw new InvalidOperationException("Invalid suite coverage.");
        foreach (var (group, test) in Catalog(""))
        {
            if (test.Requires is null) continue;
            var isolated = Create([group], "").checks.Select(c => c.Name).ToList();
            if (!isolated.Contains(test.Requires) || isolated.IndexOf(test.Requires) >= isolated.IndexOf(test.Name))
                throw new InvalidOperationException($"Missing prerequisite for {test.Name}.");
        }
    }

    internal async Task<int> RunAsync()
    {
        var timer = Stopwatch.StartNew();
        var passed = new HashSet<string>();
        var failed = new List<string>();
        var skipped = new List<string>();
        Console.WriteLine($"Selected {checks.Count} checks");
        foreach (var check in checks)
        {
            if (check.Requires is { } prerequisite && !passed.Contains(prerequisite))
            {
                skipped.Add(check.Name);
                Console.Error.WriteLine($"[SKIP] {check.Name} requires {prerequisite}");
                continue;
            }
            Console.WriteLine($"[RUN] {check.Name}");
            var watch = Stopwatch.StartNew();
            try
            {
                await check.Run();
                passed.Add(check.Name);
                Console.WriteLine($"[PASS] {check.Name} ({watch.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                failed.Add(check.Name);
                Console.Error.WriteLine($"[FAIL] {check.Name} ({watch.ElapsedMilliseconds} ms)\n{ex}");
            }
        }

        Console.WriteLine($"Total {checks.Count}, passed {passed.Count}, failed {failed.Count}, skipped {skipped.Count} ({timer.Elapsed.TotalSeconds:F2} s)");
        if (failed.Count > 0) Console.Error.WriteLine("Failed: " + string.Join(", ", failed));
        if (skipped.Count > 0) Console.Error.WriteLine("Skipped: " + string.Join(", ", skipped));
        return passed.Count == checks.Count ? 0 : 1;
    }
}
