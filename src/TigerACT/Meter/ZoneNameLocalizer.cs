using Dalamud.Game;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace TigerACT.Meter;

internal sealed class ZoneNameLocalizer(
    IDataManager dataManager,
    IPluginLog log)
{
    private sealed record Names(IReadOnlyDictionary<uint, string> Territories, IReadOnlyDictionary<string, string> English);
    private readonly object gate = new();
    private volatile Names? localized;
    private volatile IReadOnlyDictionary<uint, string>? actTerritories;

    // The name ACT itself shows for this client: a duty's own name where the territory is a
    // duty, the place name everywhere else. The parser names zones the
    // same way but always in English, and overlays written for the Chinese ACT print the zone
    // as it arrives (feedback a50f567d). Localize below keeps the place name for every
    // territory; the meter, history and the trigger zone already rely on that, so it stays.
    public string LocalizeAsAct(uint? territoryId, string zoneName)
    {
        var snapshot = actTerritories;
        if (snapshot == null)
        {
            lock (gate)
            {
                try { snapshot = actTerritories ??= BuildActNames(); }
                catch (Exception ex)
                {
                    log.Warning($"Overlay zone-name localization was unavailable: {ex.Message}");
                    snapshot = actTerritories = new Dictionary<uint, string>();
                }
            }
        }
        return ResolveActName(territoryId, zoneName, snapshot);
    }

    // Only the territory can be trusted here: the Chinese client carries no English names to
    // look the parser's name up by, so an unknown territory keeps the name it came with.
    internal static string ResolveActName(
        uint? territoryId,
        string zoneName,
        IReadOnlyDictionary<uint, string> actTerritories)
        => territoryId is > 0 &&
           actTerritories.TryGetValue(territoryId.Value, out var localized) &&
           !string.IsNullOrWhiteSpace(localized)
            ? localized
            : zoneName;

    internal static string ChooseActName(string? dutyName, string? placeName)
        => !string.IsNullOrWhiteSpace(dutyName) ? dutyName : placeName ?? string.Empty;

    private IReadOnlyDictionary<uint, string> BuildActNames()
    {
        var territories = new Dictionary<uint, string>();
        foreach (var territory in dataManager.GetExcelSheet<TerritoryType>())
        {
            var name = ChooseActName(
                territory.ContentFinderCondition.ValueNullable?.Name.ToString(),
                territory.PlaceName.ValueNullable?.Name.ToString());
            if (!string.IsNullOrWhiteSpace(name))
            {
                territories.TryAdd(territory.RowId, name);
            }
        }

        return territories;
    }

    internal bool IsDuty(uint territoryId)
    {
        if (territoryId == 0) return false;
        try
        {
            return dataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territoryId) is { } territory &&
                (territory.ContentFinderCondition.RowId != 0 ||
                 Parser.EncounterModeStateProvider.IsExplorationIntendedUse(territory.TerritoryIntendedUse.RowId));
        }
        catch (Exception ex)
        {
            log.Warning($"Duty classification was unavailable: {ex.Message}");
            return false;
        }
    }

    public string Localize(uint? territoryId, string zoneName)
    {
        var snapshot = localized;
        if (snapshot == null)
        {
            lock (gate)
            {
                try { snapshot = localized ??= BuildLocalizedNames(); }
                catch (Exception ex)
                {
                    log.Warning($"Meter zone-name localization was unavailable: {ex.Message}");
                    snapshot = localized = new(new Dictionary<uint, string>(), new Dictionary<string, string>());
                }
            }
        }
        return ResolveByTerritory(territoryId, zoneName, snapshot.Territories, snapshot.English);
    }

    internal static string Resolve(
        string zoneName,
        IReadOnlyDictionary<string, string> localizedNames)
        => localizedNames.TryGetValue(zoneName, out var localized) &&
           !string.IsNullOrWhiteSpace(localized)
            ? localized
            : zoneName;

    internal static string ResolveByTerritory(
        uint? territoryId,
        string zoneName,
        IReadOnlyDictionary<uint, string> localizedTerritories,
        IReadOnlyDictionary<string, string> localizedNames)
    {
        if (territoryId is > 0 &&
            localizedTerritories.TryGetValue(territoryId.Value, out var localized) &&
            !string.IsNullOrWhiteSpace(localized))
        {
            return localized;
        }

        return Resolve(zoneName, localizedNames);
    }

    private Names BuildLocalizedNames()
    {
        var territories = new Dictionary<uint, string>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var localizedSheet = dataManager.GetExcelSheet<TerritoryType>();
        foreach (var localizedTerritory in localizedSheet)
        {
            var localized = localizedTerritory.PlaceName.ValueNullable?.Name.ToString();
            if (string.IsNullOrWhiteSpace(localized))
            {
                continue;
            }

            territories.TryAdd(localizedTerritory.RowId, localized);
        }
        try
        {
            var englishSheet = dataManager.GetExcelSheet<TerritoryType>(ClientLanguage.English);
            foreach (var (id, localizedName) in territories)
            {
                var english = englishSheet.GetRowOrDefault(id)?.PlaceName.ValueNullable?.Name.ToString();
                if (!string.IsNullOrWhiteSpace(english)) names.TryAdd(english, localizedName);
            }
        }
        catch (Exception ex) { log.Warning($"English territory names unavailable: {ex.Message}"); }
        return new(territories, names);
    }
}
