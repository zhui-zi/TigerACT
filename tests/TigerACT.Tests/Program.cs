using System.Reflection;

if (args is ["--list"])
{
    TestPlan.List();
    return 0;
}

var root = Directory.CreateTempSubdirectory("TigerACT.Tests-").FullName;
try
{
    TestPlan plan;
    try { plan = TestPlan.Create(args, root); }
    catch (ArgumentException error)
    {
        Console.Error.WriteLine(error.Message);
        Console.Error.WriteLine("Use --list for valid test groups.");
        return 2;
    }

    Console.WriteLine("Package: " + TestPaths.Package);
    return await plan.RunAsync();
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
