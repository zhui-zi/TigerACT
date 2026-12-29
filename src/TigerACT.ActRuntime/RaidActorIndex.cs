using System.Globalization;

namespace TigerACT.ActRuntime;

// A missing ID can use an unambiguous name. The default key never receives credit.
internal readonly record struct RaidActor(uint Id, string? Name = null)
{
    public static uint ParseId(string value)
        => uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) &&
           id != 0xE0000000 ? id : 0;

    public static RaidActor FromPacket(string id, string name)
        => ParseId(id) is > 0 and var parsed ? new(parsed) : FromName(name);

    public static RaidActor FromName(string name)
        => string.IsNullOrWhiteSpace(name) ? default : new(0, name.Trim().ToUpperInvariant());

    public static RaidActor FromPlayer(ActPlayerIdentity player)
        => player.EntityId is not (0 or 0xE0000000) ? new(player.EntityId) : FromName(player.DisplayName);
}

// Accessed under the estimator lock. Keep pre-pull job and pet metadata across pulls.
internal sealed class RaidActorIndex(Action<RaidActor, RaidActor> bindIdentity)
{
    private readonly Dictionary<string, RaidActor> aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, uint> jobs = [];
    private readonly Dictionary<uint, uint> owners = [];
    private readonly Dictionary<uint, string> petNames = [];

    public void Reset()
    {
        aliases.Clear();
        jobs.Clear();
        owners.Clear();
        petNames.Clear();
    }

    public void StartEncounter(IReadOnlyList<ActPlayerIdentity>? roster)
    {
        aliases.Clear();
        if (roster is not null) ObserveRoster(roster);
    }

    public void ObserveRoster(IReadOnlyList<ActPlayerIdentity> roster)
    {
        for (var i = 0; i < roster.Count; i++)
        {
            var player = roster[i];
            var actor = RaidActor.FromPlayer(player);
            if (!string.IsNullOrWhiteSpace(player.World))
            {
                Register(player.DisplayName, actor);
                Register($"{player.Name} ({player.World})", actor);
            }
            Register(player.Name, actor, roster);
        }
    }

    public void ObserveCombatant(string[] fields)
    {
        var actor = RaidActor.FromPacket(fields[2], fields[3]);
        if (actor.Id == 0) return;
        RememberName(actor, fields[3]);
        if (uint.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var job) && job > 0)
            jobs[actor.Id] = job;
        else
            jobs.Remove(actor.Id);
        var owner = ParsedLogLine.FullActorIdOrZero(fields[6]);
        if (ActorOwnership.IsPlayer(owner) && !ActorOwnership.IsPlayer(actor.Id) &&
            !ActorOwnership.IsCompanionSpawn(actor.Id, owner, job))
        {
            owners[actor.Id] = owner;
            petNames[actor.Id] = fields[3].Trim();
        }
        else
        {
            owners.Remove(actor.Id);
            petNames.Remove(actor.Id);
        }
    }

    public uint JobId(string id)
    {
        var actor = RaidActor.ParseId(id);
        return jobs.TryGetValue(actor, out var job) ? job : jobs.GetValueOrDefault(owners.GetValueOrDefault(actor));
    }

    public RaidActor Observe(string id, string name)
    {
        var actor = RaidActor.FromPacket(id, name);
        if (actor.Id != 0)
        {
            RememberName(actor, name);
            return actor;
        }

        if (actor.Name is { } label) aliases.TryAdd(label, actor);
        return Resolve(actor);
    }

    public void RememberName(RaidActor actor, string name)
    {
        name = name.Trim();
        Register(name, actor);
        var at = name.IndexOf('@');
        if (at > 0) Register(name[..at].Trim(), actor);
    }

    private void Register(string name, RaidActor actor, IReadOnlyList<ActPlayerIdentity>? roster = null)
    {
        if (name.Length == 0 || actor == default) return;
        if (aliases.TryAdd(name, actor)) return;
        var existing = aliases[name];
        if (existing == actor || existing == default) return;

        // A later roster can add the ID to an already credited, qualified name.
        if (actor.Id != 0 && string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            // Do not bind a previously bare label to whichever namesake appears first.
            if (roster is not null && !IsUnique(roster, name, actor.Id))
            {
                aliases[name] = default;
                return;
            }
            aliases[name] = actor;
            bindIdentity(existing, actor);
            return;
        }

        var current = Resolve(existing);
        aliases[name] = current == Resolve(actor) ? current : default;
    }

    private static bool IsUnique(IReadOnlyList<ActPlayerIdentity> roster, string name, uint id)
    {
        for (var i = 0; i < roster.Count; i++)
            if (roster[i].EntityId != id && string.Equals(roster[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    public RaidActor Resolve(RaidActor actor)
        => actor.Name is { } name ? aliases.GetValueOrDefault(name, actor) : actor;

    public RaidActor Owner(RaidActor actor)
    {
        actor = Resolve(actor);
        return owners.TryGetValue(actor.Id, out var owner) ? new RaidActor(owner) : actor;
    }

    public ActPlayerIdentity? ResolvePetOwner(string petName, IReadOnlyList<ActPlayerIdentity> roster)
    {
        uint owner = 0;
        foreach (var (id, name) in petNames)
        {
            if (!name.Equals(petName, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = owners[id];
            if (owner != 0 && owner != candidate) return null;
            owner = candidate;
        }
        if (owner == 0) return null;
        for (var i = 0; i < roster.Count; i++)
            if (roster[i].EntityId == owner) return roster[i];
        return null;
    }
}
