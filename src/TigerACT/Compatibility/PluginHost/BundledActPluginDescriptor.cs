namespace TigerACT.Compatibility.PluginHost;

public sealed class BundledActPluginLock
{
    public int SchemaVersion { get; set; }

    public List<BundledActPluginDescriptor> Plugins { get; set; } = [];
}

public sealed record BundledActPluginDescriptor
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    public string Maintainer { get; set; } = string.Empty;

    public string Copyright { get; set; } = string.Empty;

    public string ProjectUrl { get; set; } = string.Empty;

    public string DownloadUrl { get; set; } = string.Empty;

    public string SourceUrl { get; set; } = string.Empty;

    public string License { get; set; } = string.Empty;

    public string RelativeAssembly { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public string RelativePackage { get; set; } = string.Empty;

    public string PackageSha256 { get; set; } = string.Empty;

    public long Size { get; set; }

    public string TranslationUrl { get; set; } = string.Empty;

    public long TranslationSize { get; set; }

    public string TranslationSha256 { get; set; } = string.Empty;

    public Dictionary<string, string> Companions { get; set; } = [];
}
