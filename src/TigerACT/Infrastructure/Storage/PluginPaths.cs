using Dalamud.Plugin;

namespace TigerACT.Infrastructure.Storage;

public sealed class PluginPaths
{
    public string ConfigDirectory { get; }
    public string HistoryFile { get; }
    public string ProgressionFile { get; }
    public string FflogsCacheFile { get; }
    public string FflogsUploadCredentialFile { get; }
    public string FflogsParserCacheDirectory { get; }

    public string LogDirectory { get; }
    public string CombatLogDirectory { get; }
    public string EncounterLogDirectory { get; }

    public string ActPluginDirectory { get; private set; }
    public string HostDirectory { get; }
    public string CactbotDirectory { get; }
    public string PluginStagingDirectory { get; }
    public string PluginBackupDirectory { get; }
    public string ResourcePackCacheDirectory { get; }

    public PluginPaths(IDalamudPluginInterface pluginInterface, string? actPluginDirectory = null)
        : this(pluginInterface.ConfigDirectory.FullName, actPluginDirectory) { }

    public PluginPaths(string configDirectory, string? actPluginDirectory = null)
    {
        ConfigDirectory = Path.GetFullPath(configDirectory);
        string InProfile(string name) => Path.Join(ConfigDirectory, name);

        HistoryFile = InProfile("encounters.json");
        ProgressionFile = InProfile("progression.json");
        FflogsCacheFile = InProfile("fflogs-estimates.json");
        FflogsUploadCredentialFile = Path.Combine(ConfigDirectory, "fflogs-upload.dat");
        FflogsParserCacheDirectory = InProfile("fflogs-parser");

        LogDirectory = InProfile("logs");
        CombatLogDirectory = Path.Join(LogDirectory, "ffxiv");
        EncounterLogDirectory = Path.Join(LogDirectory, "encounters");

        ActPluginDirectory = string.IsNullOrWhiteSpace(actPluginDirectory)
            ? InProfile("act-plugins")
            : Path.GetFullPath(actPluginDirectory);
        HostDirectory = InProfile("host");
        CactbotDirectory = InProfile("cactbot");
        PluginStagingDirectory = InProfile(".plugin-staging");
        PluginBackupDirectory = InProfile("plugin-backups");
        ResourcePackCacheDirectory = InProfile("resource-packs");
    }

    public void SetActPluginDirectory(string directory) => ActPluginDirectory = Path.GetFullPath(directory);

    public void EnsureCreated()
    {
        string[] directories =
        [
            CombatLogDirectory, EncounterLogDirectory, HostDirectory, ActPluginDirectory,
            CactbotDirectory, PluginStagingDirectory, PluginBackupDirectory, ResourcePackCacheDirectory,
        ];
        foreach (var directory in directories)
            Directory.CreateDirectory(directory);
    }
}
