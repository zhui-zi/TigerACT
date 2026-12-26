using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Plugin;

internal static class PackagedLoadTests
{
    internal static async Task RunAsync(string root, string? cache = null)
    {
        var context = new PackageContext();
        var lifetime = new WeakReference(context);
        await ExerciseAsync(context, root, cache);
        context = null!;
        for (var i = 0; i < 10 && lifetime.IsAlive; i++)
        {
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        if (lifetime.IsAlive) throw new InvalidOperationException("The isolated plugin context was retained after disposal.");
        Console.WriteLine("PASS  Packaged plugin and its DLLs unloaded");
    }

    private static async Task ExerciseAsync(PackageContext context, string root, string? cache)
    {
        try
        {
            var entry = context.LoadFromAssemblyPath(Path.Combine(TestPaths.Package, "TigerACT.dll"));
            var type = entry.GetTypes().Single(t => typeof(IDalamudPlugin).IsAssignableFrom(t));
            var services = new UiFixtureServices(new DirectoryInfo(root), new() { EnableParsing = false, AutoStartParser = false });
            var config = Activator.CreateInstance(type.Assembly.GetType("TigerACT.Plugin.PluginConfiguration", true)!)!;
            config.GetType().GetProperty("EnableParsing")!.SetValue(config, false);
            config.GetType().GetProperty("AutoStartParser")!.SetValue(config, false);
            services.PluginConfig = config;
            var constructor = type.GetConstructors().Single();
            var parameters = constructor.GetParameters().Select(p => services.Get(p.ParameterType)).ToArray();
            using var plugin = (IDalamudPlugin)constructor.Invoke(parameters);
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            await ((Task)type.GetField("startup", flags)!.GetValue(plugin)!).WaitAsync(TimeSpan.FromSeconds(10));
            if (context.Assemblies.Any(a => IsParser(a.GetName().Name!)))
                throw new InvalidOperationException("Disabled parser loaded its dependencies.");
            if (cache == null)
            {
                await new TestProcess(root, Path.Combine(root, "extensions")).RunAsync("McpTests", TestPaths.Package, root);
                Console.WriteLine("PASS  Isolated plugin load with parser disabled");
                return;
            }

            var parser = type.GetField("parserResources", flags)!.GetValue(plugin)!;
            var directory = (string)parser.GetType().GetProperty("DirectoryPath", flags)!.GetValue(parser)!;
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(cache, "*.dll"))
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            Task Prepare() => (Task)parser.GetType().GetMethod("EnsureAsync", flags)!
                .Invoke(parser, [CancellationToken.None])!;
            await Task.WhenAll(Prepare(), Prepare()).WaitAsync(TimeSpan.FromSeconds(20));
            var loaded = context.Assemblies.Where(a => IsParser(a.GetName().Name!)).ToArray();
            if (loaded.Length != 9 || loaded.Any(a => Path.GetDirectoryName(a.Location) != directory ||
                context.LoadFromAssemblyName(a.GetName()) != a))
                throw new Exception("The packaged parser must resolve in the plugin load context.");
            if (type.GetField("hostSupervisor", flags)!.GetValue(plugin) != null)
                throw new Exception("Preparing the parser started the extension host.");
            Console.WriteLine("PASS  Isolated runtime parser load and concurrent cache reuse");
        }
        finally { context.Unload(); }
    }

    private static bool IsParser(string name) => name.StartsWith("FFXIV_ACT_Plugin", StringComparison.OrdinalIgnoreCase)
        || name == "Unscrambler";

    private sealed class PackageContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (IsParser(name.Name!)) throw new FileLoadException("Parser not available: " + name.Name);
            var path = Path.Combine(TestPaths.Package, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}
