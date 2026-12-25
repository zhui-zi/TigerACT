using Dalamud.Plugin;

namespace TigerACT.Infrastructure.Storage;

public sealed class PluginPaths
{
    public PluginPaths(IDalamudPluginInterface pluginInterface, string? actPluginDirectory = null)
        : this(pluginInterface.ConfigDirectory.FullName, actPluginDirectory)
    {
    }

    public PluginPaths(string configDirectory, string? actPluginDirectory = null)
    {
        ConfigDirectory = Path.GetFullPath(configDirectory);
        HistoryFile = Path.Combine(ConfigDirectory, "encounters.json");
        ProgressionFile = Path.Combine(ConfigDirectory, "progression.json");
        LogDirectory = Path.Combine(ConfigDirectory, "logs");
        CombatLogDirectory = Path.Combine(LogDirectory, "ffxiv");
        EncounterLogDirectory = Path.Combine(LogDirectory, "encounters");
        FflogsCacheFile = Path.Combine(ConfigDirectory, "fflogs-estimates.json");
        HostDirectory = Path.Combine(ConfigDirectory, "host");
        ActPluginDirectory = string.IsNullOrWhiteSpace(actPluginDirectory)
            ? Path.Combine(ConfigDirectory, "act-plugins")
            : Path.GetFullPath(actPluginDirectory);
        CactbotDirectory = Path.Combine(ConfigDirectory, "cactbot");
        PluginStagingDirectory = Path.Combine(ConfigDirectory, ".plugin-staging");
        PluginBackupDirectory = Path.Combine(ConfigDirectory, "plugin-backups");
        ResourcePackCacheDirectory = Path.Combine(ConfigDirectory, "resource-packs");
        FflogsUploadCredentialFile = Path.Combine(ConfigDirectory, "fflogs-upload.dat");
        FflogsParserCacheDirectory = Path.Combine(ConfigDirectory, "fflogs-parser");

    }

    public string ConfigDirectory { get; }

    public string HistoryFile { get; }

    public string ProgressionFile { get; }

    public string LogDirectory { get; }

    public string CombatLogDirectory { get; }

    public string EncounterLogDirectory { get; }

    public string FflogsCacheFile { get; }

    public string HostDirectory { get; }

    public string ActPluginDirectory { get; private set; }

    public string CactbotDirectory { get; }

    public string PluginStagingDirectory { get; }

    public string PluginBackupDirectory { get; }

    public string ResourcePackCacheDirectory { get; }

    public string FflogsUploadCredentialFile { get; }

    // The FF Logs parser script the upload helper downloads; refreshed daily by the helper.
    public string FflogsParserCacheDirectory { get; }

    public void SetActPluginDirectory(string directory)
        => ActPluginDirectory = Path.GetFullPath(directory);

    public void EnsureCreated()
    {
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(CombatLogDirectory);
        Directory.CreateDirectory(EncounterLogDirectory);
        Directory.CreateDirectory(HostDirectory);
        Directory.CreateDirectory(ActPluginDirectory);
        Directory.CreateDirectory(CactbotDirectory);
        Directory.CreateDirectory(PluginStagingDirectory);
        Directory.CreateDirectory(PluginBackupDirectory);
        Directory.CreateDirectory(ResourcePackCacheDirectory);
    }
}
