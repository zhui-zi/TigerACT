using TigerACT.ActRuntime;
using TigerACT.Plugin;
using Newtonsoft.Json;

internal static class ProfileTests
{
    internal static void Run(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "profiles", "TigerACT"));
        var configFile = new FileInfo(directory.FullName + ".json");
        var first = PluginConfiguration.Load(configFile, null);
        if (first.EnableCactbot || first.CactbotVoiceOnly)
            throw new Exception("Unexpected fresh profile");

        var profile = new PluginConfiguration { Version = 2, EnableCactbot = true, CactbotVoiceOnly = true };
        profile.DisabledActPluginIds.Add("triggernometry");
        profile.BundledPluginDisclosureKeys["postnamazu"] = "sample";
        profile.DisabledActPluginIds.Add("retired");
        profile.BundledPluginDisclosureKeys["retired"] = "sample";
        profile.ActPluginPermissions["retired"] = new() { [ActCapability.LaunchExternalProcess] = true };
        profile.SetActCapability("triggernometry", ActCapability.LaunchExternalProcess, true);
        profile.Meter.Width = 347;
        var window = profile.RegisterOverlayWindow(SelfHostedActRuntime.CactbotOverlayName);
        window.ZoomFactor = 1.2f;
        window.Left = 327;
        var raw = JsonConvert.SerializeObject(profile, new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.Objects })
            .Replace("TigerACT.Plugin.PluginConfiguration", "OldNamespace.Plugin.PluginConfiguration");
        File.WriteAllText(configFile.FullName, raw);

        var settings = PluginConfiguration.Load(configFile, null);
        settings.Normalize();
        if (settings.DisabledActPluginIds.Contains("retired") ||
            settings.BundledPluginDisclosureKeys.ContainsKey("retired") ||
            settings.ActPluginPermissions.ContainsKey("retired") ||
            !settings.GetActPreference("triggernometry", ActCapability.LaunchExternalProcess))
            throw new Exception("Profile normalization did not retain exactly the supported extension settings");
        var overlay = settings.GetOverlayWindowSettings(SelfHostedActRuntime.CactbotOverlayName);
        if (!settings.EnableCactbot || !settings.CactbotVoiceOnly || settings.Meter.Width != 347 ||
            !settings.DisabledActPluginIds.Contains("triggernometry") || settings.OverlayWindows.Count != 1 ||
            settings.BundledPluginDisclosureKeys.GetValueOrDefault("postnamazu") != "sample" ||
            overlay.Left != 327 || overlay.ZoomFactor != 1.2f)
            throw new Exception("Existing profile settings lost during namespace-agnostic load");
        settings.Meter.Height = 282;
        var saved = JsonConvert.DeserializeObject<PluginConfiguration>(JsonConvert.SerializeObject(settings))!;
        var next = PluginConfiguration.Load(configFile, saved);
        if (next.Meter.Height != 282)
            throw new Exception("Existing profile was not returned directly");

        Console.WriteLine("PASS  TigerACT profile loading, migration, settings and overlay placement");
    }
}
