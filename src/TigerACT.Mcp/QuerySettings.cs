using System.Diagnostics.CodeAnalysis;
using TigerACT.Protocol;

namespace TigerACT.Mcp;

internal static class DataPrivacy
{
    internal static bool PrivateLabel(string name) => name.IndexOfAny(['@', '(', '（']) >= 0;
    internal static string Alias(string name) => McpLiveProtocol.Alias(name);
}

internal sealed record QuerySettings(string Profile, string LogDirectory, bool Anonymize)
{
    public static bool TryParse(string[] args, [NotNullWhen(true)] out QuerySettings? settings)
    {
        settings = null;
        string? profile = null, logs = null;
        var anonymize = true;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--profile" when profile is null && i + 1 < args.Length: profile = args[++i]; break;
                case "--log-directory" when logs is null && i + 1 < args.Length: logs = args[++i]; break;
                case "--show-names" when anonymize: anonymize = false; break;
                default: return false;
            }
        }

        if (profile is null)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var cn = Path.Combine(appData, "XIVLauncherCN", "pluginConfigs", "TigerACT");
            var global = Path.Combine(appData, "XIVLauncher", "pluginConfigs", "TigerACT");
            profile = !Directory.Exists(cn) && Directory.Exists(global) ? global : cn;
        }
        logs ??= Path.Combine(profile, "logs", "ffxiv");
        if (!Local(profile) || !Local(logs)) return false;
        settings = new(Path.GetFullPath(profile), Path.GetFullPath(logs), anonymize);
        return true;
    }

    private static bool Local(string path) =>
        Path.IsPathFullyQualified(path) && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
        path.IndexOfAny(Path.GetInvalidPathChars()) < 0 && !path.AsSpan(2).Contains(':') &&
        new DriveInfo(path[..2]).DriveType is DriveType.Fixed or DriveType.Removable;

    // Dalamud profiles can live under a local junction. Keep the logical path for IPC.
    internal static void CheckDirectory(DirectoryInfo directory, int links = 0)
    {
        if (directory.Parent is not { } parent) return;
        CheckDirectory(parent, links);
        if (directory.LinkTarget is not { } target) return;
        var path = Path.GetFullPath(target, parent.FullName);
        if (links >= 8 || !Local(path)) throw new UnauthorizedAccessException();
        CheckDirectory(new DirectoryInfo(path), links + 1);
    }

    public string HistoryPath(bool progression)
    {
        CheckDirectory(new DirectoryInfo(Profile));
        var file = Path.Combine(Profile, progression ? "progression.json" : "encounters.json");
        if (File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException();
        return file;
    }
}
