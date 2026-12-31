using TigerACT.ActRuntime;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Protocol;

namespace TigerACT.Plugin;

internal sealed record ExtensionPlan(
    HostPermissionSnapshot Shared,
    IReadOnlyDictionary<string, InstalledActPlugin> Installed,
    IReadOnlyDictionary<string, string> Blocked,
    IReadOnlyList<InstalledActPlugin> Manual)
{
    internal static readonly ExtensionPlan Empty = new(
        new(new Dictionary<string, IReadOnlyList<string>>(), []),
        new Dictionary<string, InstalledActPlugin>(),
        new Dictionary<string, string>(),
        []);

    internal bool Enabled(string id) => Shared.AllowedPluginIds.Contains(id);
}

internal static class ExtensionPolicy
{
    public static readonly string[] Order = Infrastructure.Resources.ResourcePackManager.HasSilverDasherChannel
        ? ["postnamazu", "triggernometry", "simulant", "silverdasher"]
        : ["postnamazu", "triggernometry", "simulant"];

    public static readonly ActCapability[] ManualOptionalCapabilities =
    [
        ActCapability.GameCommand,
        ActCapability.NativeSystemAccess,
        ActCapability.LaunchExternalProcess,
        ActCapability.HighRiskScript,
        ActCapability.NativeGameMemory,
    ];

    internal static bool IsBundled(string id)
        => Order.Contains(id, StringComparer.OrdinalIgnoreCase);

    internal static bool ManualStandard(ActCapability capability)
        => capability is ActCapability.ReadCombatLogs
            or ActCapability.ReadLocalConfiguration
            or ActCapability.TextToSpeech
            or ActCapability.NetworkRequest;

    internal static string CapabilityLabel(ActCapability capability) => capability switch
    {
        ActCapability.ReadCombatLogs => "读取战斗日志",
        ActCapability.ReadLocalConfiguration => "读写本地配置",
        ActCapability.TextToSpeech => "语音播报 (TTS)",
        ActCapability.NetworkRequest => "网络请求",
        ActCapability.GameCommand => "游戏命令",
        ActCapability.NativeSystemAccess => "系统窗口与按键",
        ActCapability.LaunchExternalProcess => "启动外部程序",
        ActCapability.HighRiskScript => "执行脚本 / 高风险操作",
        ActCapability.NativeGameMemory => "游戏内存访问",
        _ => capability.ToString(),
    };

    public static string Label(string id) => id switch
    {
        "postnamazu" => "鲶鱼精邮差",
        "triggernometry" => "Triggernometry",
        "silverdasher" => "银山雀儿",
        "simulant" => "仿生石 · Simulant",
        "cactbot" => "Cactbot",
        _ => id,
    };

    public static IReadOnlyList<ActCapability> Requested(string id) => id switch
    {
        "postnamazu" => BundledActPluginCapabilities.PostNamazu,
        "triggernometry" => BundledActPluginCapabilities.Triggernometry,
        "silverdasher" => BundledActPluginCapabilities.SilverDasher,
        "simulant" => BundledActPluginCapabilities.Simulant,
        _ => [],
    };

    internal static bool IsOptional(ActCapability capability)
        => capability is ActCapability.LaunchExternalProcess or ActCapability.HighRiskScript;

    internal static bool Standard(string id, ActCapability capability)
        => !IsOptional(capability) && (capability is ActCapability.ReadCombatLogs or ActCapability.ReadLocalConfiguration ||
            Requested(id).Contains(capability));

    internal static async Task<ExtensionBackup?> SetEnabledAsync(PluginConfiguration config, BundledActPluginManager bundles,
        string id, bool enabled, CancellationToken token, Func<Task>? beforeChange = null,
        ExtensionOperation? operation = null)
    {
        if (!Order.Contains(id)) throw new ArgumentOutOfRangeException(nameof(id));
        ExtensionBackup? backup = null;
        if (enabled)
        {
            var bundle = bundles.Plugins.SingleOrDefault(p => p.Id == id)
                ?? throw new InvalidDataException("找不到扩展版本信息。");
            backup = await bundles.InstallAsync(bundle, token, beforeChange, operation).ConfigureAwait(false);
            if (id is "simulant" or "silverdasher")
                config.SetActCapability(id, ActCapability.NativeGameMemory, true);
        }
        else if (beforeChange is not null) await beforeChange().ConfigureAwait(false);

        // Parallel downloads may finish after another extension has committed its change.
        lock (config.SyncRoot)
        {
            var disabled = new HashSet<string>(config.DisabledActPluginIds, StringComparer.OrdinalIgnoreCase);
            if (enabled) disabled.Remove(id);
            else disabled.Add(id);
            config.DisabledActPluginIds = disabled;
        }
        return backup;
    }

    internal static async Task<InstalledActPlugin> ImportManualAsync(
        PluginConfiguration config,
        ActPluginPackageInstaller installer,
        string packagePath,
        CancellationToken token,
        Func<Task>? beforeChange = null)
    {
        if (beforeChange is not null) await beforeChange().ConfigureAwait(false);
        var installed = await installer.InstallAsync(
            packagePath,
            token,
            userInitiated: true,
            validateStaging: static staged =>
            {
                if (ActPluginPackageInstaller.IsSpecializedPluginId(staged.Manifest.Id) || IsBundled(staged.Manifest.Id))
                    throw new InvalidDataException("该插件属于内置托管扩展，请直接在上方「内置扩展」列表中启用，无需手动导入。");
            }).ConfigureAwait(false);
        var id = installed.Manifest.Id;
        lock (config.SyncRoot)
        {
            var manualIds = new HashSet<string>(config.ManualActPluginIds, StringComparer.OrdinalIgnoreCase) { id };
            config.ManualActPluginIds = manualIds;
            var disabled = new HashSet<string>(config.DisabledActPluginIds, StringComparer.OrdinalIgnoreCase);
            disabled.Remove(id);
            config.DisabledActPluginIds = disabled;
        }
        return installed;
    }

    internal static async Task SetManualEnabledAsync(
        PluginConfiguration config,
        string id,
        bool enabled,
        Func<Task>? beforeChange = null)
    {
        if (IsBundled(id) || ActPluginPackageInstaller.IsSpecializedPluginId(id))
            throw new ArgumentOutOfRangeException(nameof(id));
        if (beforeChange is not null) await beforeChange().ConfigureAwait(false);
        lock (config.SyncRoot)
        {
            if (enabled)
            {
                var manualIds = new HashSet<string>(config.ManualActPluginIds, StringComparer.OrdinalIgnoreCase) { id };
                config.ManualActPluginIds = manualIds;
            }
            var disabled = new HashSet<string>(config.DisabledActPluginIds, StringComparer.OrdinalIgnoreCase);
            if (enabled) disabled.Remove(id);
            else disabled.Add(id);
            config.DisabledActPluginIds = disabled;
        }
    }

    internal static async Task UninstallManualAsync(
        PluginConfiguration config,
        ActPluginPackageInstaller installer,
        string id,
        CancellationToken token,
        Func<Task>? beforeChange = null)
    {
        if (IsBundled(id))
            throw new ArgumentOutOfRangeException(nameof(id));
        if (beforeChange is not null) await beforeChange().ConfigureAwait(false);
        await installer.UninstallAsync(id, token).ConfigureAwait(false);
        lock (config.SyncRoot)
        {
            var manualIds = new HashSet<string>(config.ManualActPluginIds, StringComparer.OrdinalIgnoreCase);
            manualIds.Remove(id);
            config.ManualActPluginIds = manualIds;
            var disabled = new HashSet<string>(config.DisabledActPluginIds, StringComparer.OrdinalIgnoreCase);
            disabled.Remove(id);
            config.DisabledActPluginIds = disabled;
            if (config.ActPluginPermissions.ContainsKey(id))
            {
                var permissions = new Dictionary<string, Dictionary<ActCapability, bool>>(
                    config.ActPluginPermissions, StringComparer.OrdinalIgnoreCase);
                permissions.Remove(id);
                config.ActPluginPermissions = permissions;
            }
        }
    }

    internal static ExtensionPlan Resolve(
        PluginConfiguration config,
        ActPluginPackageInstaller installer,
        BundledActPluginManager bundles)
    {
        var discovered = installer.Discover(config.DisabledActPluginIds);
        var installed = new Dictionary<string, InstalledActPlugin>(StringComparer.OrdinalIgnoreCase);
        var manual = new List<InstalledActPlugin>();
        foreach (var plugin in discovered)
        {
            var id = plugin.Manifest.Id;
            if (IsBundled(id))
            {
                installed[id] = plugin;
            }
            else if (plugin.Manifest.UserInstalled)
            {
                installed[id] = plugin;
                manual.Add(plugin);
            }
        }

        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shared = new List<string>();
        foreach (var id in Order)
        {
            if (!installed.TryGetValue(id, out var item) || !item.Enabled) continue;
            if (!bundles.IsAllowedToLoad(item))
            {
                blocked[id] = id == "silverdasher" && item.Manifest.UserInstalled
                    ? "点击修复，安装作者授权的银山雀儿版本。"
                    : "扩展文件已变化，请重新启用。";
                continue;
            }

            if (id is "simulant" or "silverdasher" &&
                !config.IsActCapabilityAllowed(id, ActCapability.NativeGameMemory))
            {
                blocked[id] = "请重新启用以连接游戏。";
                continue;
            }
            shared.Add(id);
        }

        foreach (var item in manual)
        {
            var id = item.Manifest.Id;
            if (!item.Enabled || !config.ManualActPluginIds.Contains(id)) continue;
            shared.Add(id);
        }

        var permissions = new HostPermissionSnapshot(
            shared.ToDictionary(id => id,
                id => (IReadOnlyList<string>)Enum.GetValues<ActCapability>()
                    .Where(capability => config.IsActCapabilityAllowed(id, capability))
                    .Select(capability => capability.ToString()).ToArray(),
                StringComparer.OrdinalIgnoreCase), shared.ToArray());
        return new(permissions, installed, blocked, manual);
    }
}
