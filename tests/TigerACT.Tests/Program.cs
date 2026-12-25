using System.Reflection;

var root = Directory.CreateTempSubdirectory("TigerACT.Tests-").FullName;
try
{
    Console.WriteLine("Package: " + TestPaths.Package);
    if (args.Contains("load"))
    {
        ProfileTests.Run(root);
        await PackagedLoadTests.RunAsync(root);
    }
    if (args.Contains("stats"))
    {
        IncrementalSnapshotTests.Run();
        MeterPresentationTests.Run();
    }
    if (args.Length == 0 || args.Contains("audio")) NativeAudioSmokeTests.Run();
    if (args.Length == 0 || args.Contains("stats")) CombatDrilldownSmokeTests.Run();
    if (args.Length == 0 || args.Contains("replay")) await LogReplayAndExportSmokeTests.RunAsync(root);
    foreach (var file in args.Where(arg => Path.GetExtension(arg).ToLowerInvariant() is ".log" or ".zip"))
        await LocalLogTest.RunAsync(file, root);
    if (args.Contains("runtime"))
    {
        NotActStatisticsSmokeTests.Run();
        CactbotSubscriptionTests.Run();
        AllianceRosterSmokeTests.Run();
        CombatFrameWorkerTests.Run();
        CrowdedEncounterSmokeTests.Run();
        EncounterTargetReentrySmokeTests.Run();
        FallbackCombatEventSmokeTests.Run();
        MissingStatusManagerSmokeTests.Run();
        EncounterResetSmokeTests.Run();
        await EncounterResetSmokeTests.AdapterAsync(root);
        await EncounterHistorySmokeTests.RunAsync(root);
        await ProgressionPhaseSmokeTests.RunAsync(root);
        var failures = await TriggerEventOrderingSmokeTests.RunAsync(root);
        if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
    }
    if (args.Contains("raidboss")) await RaidbossTests.Run(root);
    if (args.Contains("ui")) NativeUiTests.Run(root);
    if (args.Length == 0 || args.Contains("package") || args.Contains("host"))
    {
        await PackageTests.Run(root, args.Contains("host"));
        await ManualExtensionTests.RunAsync(root, args.Contains("host"));
    }
    else if (args.Contains("manual"))
    {
        await ManualExtensionTests.RunAsync(root, testHost: true);
    }
    if (args.Length == 0 || args.Contains("upload")) await FflogsUploadSmokeTests.RunAsync(root);
}
finally
{
    for (var i = 0; Directory.Exists(root); i++)
    {
        try { Directory.Delete(root, recursive: true); break; }
        catch (IOException) when (i < 40) { await Task.Delay(150); }
        catch (UnauthorizedAccessException) when (i < 40) { await Task.Delay(150); }
    }
}

internal static class TestPaths
{
    internal static readonly string Package = ResolvePackage();
    internal static readonly string Cache = Environment.GetEnvironmentVariable("TIGERACT_TEST_CACHE")
        ?? Path.Combine(Path.GetTempPath(), "TigerACT-Tests", "downloads");

    private static string ResolvePackage()
    {
        if (Environment.GetEnvironmentVariable("TIGERACT_PACKAGE") is { Length: > 0 } path)
            return Path.GetFullPath(path);
        var parent = new DirectoryInfo(AppContext.BaseDirectory);
        while (parent != null && !File.Exists(Path.Combine(parent.FullName, "TigerACT.slnx")))
            parent = parent.Parent;
        return Path.Combine(parent!.FullName, "src", "TigerACT", "bin", "Release");
    }
}

public class NoOpPluginLogProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var returnType = targetMethod?.ReturnType;
        return returnType is null || returnType == typeof(void)
            ? null
            : returnType.IsValueType
                ? Activator.CreateInstance(returnType)
                : null;
    }
}

public class MeterRuntimeLogProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "Error") throw new InvalidOperationException("Runtime publication logged an error.", args?.OfType<Exception>().FirstOrDefault());
        return null;
    }
}
