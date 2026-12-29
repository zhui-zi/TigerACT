using System.Globalization;

namespace TigerACT.ActRuntime;

internal readonly record struct NetworkActionEffect(
    long Amount, bool Critical, bool DirectHit, bool IsHealing, bool AppliesToSource, bool IsSecondary)
{
    internal bool IsCounter => !IsHealing && AppliesToSource && IsSecondary;
    internal bool IsOutgoingDamage => !IsHealing && (!AppliesToSource || IsCounter);
}

internal static class FfxivActionEffectDecoder
{
    internal static bool TryDecode(string flagsText, string valueText, out NetworkActionEffect effect)
    {
        effect = default;
        if (flagsText is not { Length: > 0 and <= 8 } || valueText is not { Length: <= 8 } ||
            !uint.TryParse(flagsText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var flags) ||
            (flags & 0xff) is not (1 or 3 or 4 or 5 or 6) ||
            !uint.TryParse(valueText.Length == 0 ? "0" : valueText,
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            return false;

        // The low byte extends the base amount only when the large-value flag is set.
        var amount = (value >> 16) + ((value & 0x4000) != 0 ? (value & 0xff) << 16 : 0);
        var healing = (flags & 0xff) == 4;
        effect = new(amount, (flags & (healing ? 0x200000u : 0x2000u)) != 0,
            !healing && (flags & 0x4000) != 0, healing, (value & 0x8000) != 0, (value & 0x2000) != 0);
        return true;
    }
}
