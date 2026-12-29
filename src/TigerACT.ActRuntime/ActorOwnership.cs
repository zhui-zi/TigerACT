using System.Globalization;
using static TigerACT.ActRuntime.ParsedLogLine;

namespace TigerACT.ActRuntime;

internal sealed class ActorOwnership
{
    private readonly Dictionary<string, string> pets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> companions = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsPlayer(uint id) => id is >= 0x10000000 and < 0x20000000;

    // Duty companions have their own job but can share a player's owner ID with real pets.
    internal static bool IsCompanionSpawn(uint id, uint owner, uint job)
        => id is >= 0x40000000 and < 0x50000000 && IsPlayer(owner) && job != 0;

    internal string? ObserveSpawn(string[] fields)
    {
        var id = fields.Length >= 7 ? FullActorIdOrZero(fields[2]) : 0;
        if (id == 0) return null;
        var actor = FormatActorId(id);
        var owner = FullActorIdOrZero(fields[6]);
        uint.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var job);
        if (IsCompanionSpawn(id, owner, job))
        {
            companions.Add(actor);
            pets.Remove(actor);
        }
        else
        {
            companions.Remove(actor);
            if (!IsPlayer(id) && IsPlayer(owner)) pets[actor] = FormatActorId(owner);
            else pets.Remove(actor);
        }
        return actor;
    }

    internal bool IsCompanion(string actor) => companions.Contains(actor);
    internal string OwnerOf(string actor) => pets.GetValueOrDefault(actor, string.Empty);
    internal string CreditTo(string actor) => pets.GetValueOrDefault(actor, actor);

    internal string ResolveActionOwner(string actor, string? inlineOwner)
        => inlineOwner is not null && !IsCompanion(actor) ? inlineOwner : OwnerOf(actor);

    internal void Clear()
    {
        pets.Clear();
        companions.Clear();
    }

    internal void CopyFrom(ActorOwnership source)
    {
        Clear();
        foreach (var (pet, owner) in source.pets) pets.Add(pet, owner);
        companions.UnionWith(source.companions);
    }
}
