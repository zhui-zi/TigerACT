using TigerACT.Protocol;

namespace TigerACT.Host;

// ACT can deliver the zone notification and the corresponding InitZone in either order.
internal sealed class FieldInstanceTracker
{
    private HostZoneEvent? waiting;
    private HostFieldInstance? pending;

    public HostFieldInstance? Enter(HostZoneEvent zone)
    {
        var previous = pending;
        pending = null;
        waiting = HostFieldInstance.IsField(zone.TerritoryId) ? zone : null;
        return previous is not null && Match(previous) is not null ? previous : null;
    }

    public HostZoneEvent? Observe(HostFieldInstance field)
    {
        if (field.ServerId == 0 || !HostFieldInstance.IsField(field.TerritoryId)) return null;
        var matched = Match(field);
        pending = matched is null ? field : null;
        return matched;
    }

    private HostZoneEvent? Match(HostFieldInstance field)
    {
        if (waiting is not { } zone || zone.TerritoryId != field.TerritoryId ||
            (zone.Timestamp - field.Timestamp).Duration() > TimeSpan.FromSeconds(15)) return null;
        waiting = null;
        return zone;
    }
}
