using TigerACT.Infrastructure.Resources;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using TigerACT.Infrastructure.Logging;

namespace TigerACT.Infrastructure.Processes;

public sealed class CompatibilityHostAssets
{
    internal const string ExecutableName = "AdvancedCombatTracker.exe";
    private static readonly object ExtractionLock = new();
    internal static readonly string[] SharedPluginAssemblies =
    [
        "Advanced Combat Tracker.dll",
        "TigerACT.Protocol.dll",
        "FFXIV_ACT_Plugin.dll",
        "FFXIV_ACT_Plugin.Common.dll",
        "FFXIV_ACT_Plugin.Config.dll",
        "FFXIV_ACT_Plugin.Logfile.dll",
        "FFXIV_ACT_Plugin.Memory.dll",
        "FFXIV_ACT_Plugin.Network.dll",
        "FFXIV_ACT_Plugin.Parse.dll",
        "FFXIV_ACT_Plugin.Resource.dll",
    ];

    private readonly string targetDirectory;
    private readonly PluginLogger logger;
    private readonly Assembly assembly;
    private readonly string? parserAssemblyDirectory;
    private readonly string? sharedAssemblyDirectory;
    private string? packagedHostDirectory;

    public CompatibilityHostAssets(
        string targetRootDirectory,
        PluginLogger logger,
        string? packagedHostDirectory = null,
        string? sharedAssemblyDirectory = null,
        string? parserAssemblyDirectory = null)
    {
        this.logger = logger;
        this.parserAssemblyDirectory = parserAssemblyDirectory;
        this.packagedHostDirectory = string.IsNullOrWhiteSpace(packagedHostDirectory)
            ? null
            : Path.GetFullPath(packagedHostDirectory);
        // The directory DACT is installed in, as Dalamud reports it. Dalamud loads plugins from
        // memory, so Assembly.Location is only what Dalamud patches in; without the shared
        // assemblies the Host cannot load a single ACT type, so the caller says where they are.
        this.sharedAssemblyDirectory = string.IsNullOrWhiteSpace(sharedAssemblyDirectory)
            ? null
            : Path.GetFullPath(sharedAssemblyDirectory);
        assembly = typeof(CompatibilityHostAssets).Assembly;
        targetDirectory = Path.Combine(
            Path.GetFullPath(targetRootDirectory),
            GetAssetSetDirectoryName(assembly));
    }

    public string TargetDirectory => targetDirectory;

    public void EnsureExtracted()
    {
        // All Host roles use the same packaged files. Serializing extraction prevents
        // their startup paths from racing over the same temporary files.
        lock (ExtractionLock)
        {
            EnsureExtractedLocked();
        }
    }

    private void EnsureExtractedLocked()
    {
        var packagedDirectory = packagedHostDirectory;
        if (packagedDirectory is not null && Directory.Exists(packagedDirectory))
        {
            EnsurePackagedFilesCopied(packagedDirectory);
            return;
        }

        logger.Warning("Compatibility host packaged assets directory was not found.");
    }

    private void EnsurePackagedFilesCopied(string packagedDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var copiedFromPack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Directory.GetFiles(packagedDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(source);
            copiedFromPack.Add(fileName);
            CopyFileAtomicallyIfChanged(source, Path.Combine(targetDirectory, fileName));
        }

        var pluginDirectory = sharedAssemblyDirectory ?? Path.GetDirectoryName(assembly.Location);
        if (!string.IsNullOrWhiteSpace(pluginDirectory) && Directory.Exists(pluginDirectory))
        {
            foreach (var fileName in SharedPluginAssemblies)
            {
                if (copiedFromPack.Contains(fileName))
                {
                    continue;
                }

                var parserFile = fileName.StartsWith("FFXIV_ACT_Plugin", StringComparison.OrdinalIgnoreCase);
                var sharedSource = Path.Combine(parserFile ? parserAssemblyDirectory ?? pluginDirectory : pluginDirectory, fileName);
                if (parserFile) ParserResources.VerifyHostFile(sharedSource);
                if (File.Exists(sharedSource))
                {
                    CopyFileAtomicallyIfChanged(sharedSource, Path.Combine(targetDirectory, fileName));
                }
            }
        }

        var missing = SharedPluginAssemblies
            .Where(fileName => !File.Exists(Path.Combine(targetDirectory, fileName)))
            .ToArray();
        if (missing.Length > 0)
        {
            // The Host would still start and then fail on its first ACT type with nothing
            // pointing back here, so name the files while the cause is known.
            logger.Error(
                new FileNotFoundException("Shared Host assemblies are missing.", missing[0]),
                $"Compatibility host is missing {string.Join(", ", missing)}: not in the resource pack and not under {pluginDirectory ?? "<unknown plugin directory>"}.");
            return;
        }

        logger.Information($"Compatibility host resource pack is available under {targetDirectory}.");
    }

    private static void CopyFileAtomicallyIfChanged(string source, string destination)
    {
        if (File.Exists(destination) && FilesMatch(source, destination))
        {
            return;
        }

        var temporary = destination + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(source, temporary, overwrite: false);
            using (var output = new FileStream(temporary, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static bool FilesMatch(string left, string right)
    {
        var leftInfo = new FileInfo(left);
        var rightInfo = new FileInfo(right);
        if (leftInfo.Length != rightInfo.Length)
        {
            return false;
        }
        using var leftStream = leftInfo.OpenRead();
        using var rightStream = rightInfo.OpenRead();
        return SHA256.HashData(leftStream).AsSpan().SequenceEqual(SHA256.HashData(rightStream));
    }

    private static string GetAssetSetDirectoryName(Assembly sourceAssembly)
    {
        var identity = sourceAssembly
                           .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                           ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(identity))
        {
            identity = sourceAssembly.GetName().Version?.ToString() ?? "unknown";
        }

        var safeIdentity = new string(identity.Select(character =>
                char.IsLetterOrDigit(character) || character is '.' or '-' or '_' or '+'
                    ? character
                    : '_')
            .ToArray());
        if (safeIdentity.Length <= 96)
        {
            return safeIdentity;
        }

        // A bounded hash keeps an unusual informational version from exceeding
        // Windows path limits while retaining a stable directory per build.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
}
