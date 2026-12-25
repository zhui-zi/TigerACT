namespace IINACT.Network;

internal static class ZoneDownSignatureResolver
{
    // Global 7.57h (2026.10.16) keeps the 7.57 receive call sites; upstream IINACT 2.10.3.11
    // hooks it with the same pattern. Without it the hotfix fell to the pre-7.57 signature
    // and the parser never started.
    // 7.58 (2026.11.03, shared by CN and Global) still uses these call sites: upstream
    // IINACT 2.10.3.12 keeps the same pattern, and the CN 7.58 ffxiv_dx11.exe has exactly
    // three hits for each variant with the same third target (RVA 0x1D68850).
    // 7.58h (2026.11.25: Global 7.58 hotfix, CN 7.59, KR) is again one build for all regions.
    // Upstream IINACT 2.10.4.0 targets it with the unchanged first pattern, and a Global
    // client's log shows the old pre-7.57 pattern no longer matches there.
    private static readonly HashSet<string> Patch757CallSiteVersions =
    [
        "2026.10.06.0000.0000",
        "2026.10.16.0000.0000",
        "2026.11.03.0000.0000",
        "2026.11.25.0000.0000",
    ];

    internal static nint Resolve(string version, Func<string, int, nint[]> scan)
    {
        // IINACT 2.10.3.10 and Unscrambler's 7.57 capture hook publish different
        // compiler variants of the same receive call sites. Keep both exact patterns;
        // older clients must retain their old signature instead of matching a broad wildcard.
        string[] signatures = Patch757CallSiteVersions.Contains(version)
            ? ["E8 ?? ?? ?? ?? 4C 8B 4E 10 8B 46 1C 45",
               "E8 ?? ?? ?? ?? 4C 8B 47 10 44 8B 4F 1C 45"]
            : ["E8 ?? ?? ?? ?? 4C 8B 4F 10 8B 47 1C 45"];

        foreach (var signature in signatures)
        {
            try
            {
                // Both upstream hooks select the third receive call. Never accept a
                // partial match: the first two calls belong to other network channels.
                return scan(signature, 3)[2];
            }
            catch (KeyNotFoundException)
            {
                // Try only the other published variant; unrelated scanner errors propagate.
            }
        }

        throw new KeyNotFoundException($"No supported zone receive signature for game {version}.");
    }
}
