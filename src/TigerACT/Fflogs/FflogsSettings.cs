using System.Security.Cryptography;
using System.Text;
namespace TigerACT.Fflogs;

public sealed class FflogsSettings
{
    public string RankingMetric { get; set; } = "dps";

    public bool Enabled { get; set; }

    public string ClientId { get; set; } = string.Empty;

    private string secret = string.Empty;
    private string? unreadableBlob;
    internal bool RequiresMigration { get; private set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ClientSecret
    {
        get => secret;
        set
        {
            unreadableBlob = null;
            secret = value ?? string.Empty;
            RequiresMigration = secret.Length != 0;
        }
    }

    // Newtonsoft reads legacy plaintext but writes only the protected value.
    public bool ShouldSerializeClientSecret() => false;

    public string ProtectedClientSecret
    {
        get
        {
            if (unreadableBlob != null) return unreadableBlob;
            var value = secret;
            if (value.Length == 0) return string.Empty;
            var bytes = Encoding.UTF8.GetBytes(value);
            try { return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        set
        {
            if (string.IsNullOrEmpty(value)) return;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
                try { secret = Encoding.UTF8.GetString(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                unreadableBlob = null;
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                secret = string.Empty;
                unreadableBlob = value;
            }
            RequiresMigration = false;
        }
    }

    // The FFLogs website account used for log upload. The password is not part of the
    // configuration: it is kept DPAPI-protected in its own file (FflogsUploadCredentialStore).
    public string UploadEmail { get; set; } = string.Empty;

    // Whether a password the site accepted is kept (DPAPI file). Switching it off deletes the file.
    public bool UploadRememberPassword { get; set; }

    public bool UploadAutoLogin { get; set; }

    public bool UploadAutoStartLive { get; set; }

    public bool UploadPreviousFights { get; set; }

    // FF Logs' own numbering: 0 public, 1 private, 2 unlisted. Private is the default so a
    // first upload never publishes a report by surprise.
    public int UploadVisibility
    {
        get;
        set => field = TigerACT.Protocol.FflogsUploadOptions.NormalizeVisibility(value);
    } = 1;

    // FF Logs' server region of the report: 1 NA, 2 EU, 3 JP, 6 OC on the global site.
    public int UploadRegion { get; set; } = 1;

    public string UploadGuildId { get; set; } = string.Empty;

    public string UploadDescription { get; set; } = string.Empty;

    public int CacheHours { get; set; } = 24;

    // Retained for backward-compatible deserialization of older configurations.
    // Current encounters are resolved from stable territory IDs instead.
    public Dictionary<string, int> EncounterMappings { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    // The Chinese site has a single region; a region chosen for the global site must not be
    // sent to it after the player switches game regions.
    public TigerACT.Protocol.FflogsUploadOptions CreateUploadOptions(bool chineseSite)
        => new(
            UploadVisibility,
            chineseSite ? 1 : UploadRegion,
            UploadGuildId ?? string.Empty,
            UploadDescription ?? string.Empty,
            UploadPreviousFights);

    public FflogsSettings Snapshot()
        => new()
        {
            Enabled = Enabled,
            RankingMetric = RankingMetric,
            ClientId = ClientId,
            ClientSecret = ClientSecret,
            UploadEmail = UploadEmail,
            UploadRememberPassword = UploadRememberPassword,
            UploadAutoLogin = UploadAutoLogin,
            UploadAutoStartLive = UploadAutoStartLive,
            UploadPreviousFights = UploadPreviousFights,
            UploadVisibility = UploadVisibility,
            UploadRegion = UploadRegion,
            UploadGuildId = UploadGuildId,
            UploadDescription = UploadDescription,
            CacheHours = CacheHours,
            EncounterMappings = new Dictionary<string, int>(
                EncounterMappings ?? [],
                StringComparer.OrdinalIgnoreCase),
        };
}
