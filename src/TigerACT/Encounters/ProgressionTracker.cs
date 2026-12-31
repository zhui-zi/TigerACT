using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.DutyState;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace TigerACT.Encounters;

internal sealed class ProgressionTracker : IDisposable
{
    private readonly IFramework framework;
    private readonly IDutyState dutyState;
    private readonly ICondition condition;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IPartyList partyList;
    private readonly IDataManager data;
    private readonly ProgressionStore store;
    private readonly Func<uint?, string, string> localizeZone;
    private readonly IPluginLog log;
    private readonly Func<bool> isRecording;
    private ProgressionAttempt? attempt;

    public ProgressionTracker(
        IFramework framework,
        IDutyState dutyState,
        ICondition condition,
        IClientState clientState,
        IObjectTable objectTable,
        IPartyList partyList,
        IDataManager data,
        ProgressionStore store,
        Func<uint?, string, string> localizeZone,
        IPluginLog log,
        Func<bool> isRecording)
    {
        this.framework = framework;
        this.dutyState = dutyState;
        this.condition = condition;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.partyList = partyList;
        this.data = data;
        this.store = store;
        this.localizeZone = localizeZone;
        this.log = log;
        this.isRecording = isRecording;

        dutyState.DutyCompleted += OnCompleted;
        dutyState.DutyWiped += OnWiped;
        framework.Update += OnFrame;
    }

    public void Dispose()
    {
        framework.Update -= OnFrame;
        dutyState.DutyWiped -= OnWiped;
        dutyState.DutyCompleted -= OnCompleted;
        attempt = null;
    }

    private void OnFrame(IFramework _)
    {
        try
        {
            if (!isRecording() || !condition[ConditionFlag.BoundByDuty])
            {
                attempt = null;
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var fighting = condition[ConditionFlag.InCombat];
            if (attempt is { } active)
            {
                switch (active.Advance(now, fighting))
                {
                    case ProgressionAttempt.Step.Sample:
                        Capture(active, now);
                        break;
                    case ProgressionAttempt.Step.Discard:
                        attempt = null;
                        break;
                }
            }
            else if (fighting)
            {
                var territory = clientState.TerritoryType;
                attempt = new ProgressionAttempt(territory, DutyName(territory), now);
            }
        }
        catch (Exception error)
        {
            attempt = null;
            log.Debug(error, "Progression sampling stopped for this pull.");
        }
    }

    private unsafe string DutyName(uint territory)
    {
        var game = GameMain.Instance();
        var conditionId = game == null ? 0u : game->CurrentContentFinderConditionId;
        if (conditionId > 0)
        {
            var duty = data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(conditionId);
            if (duty?.Name.ToString() is { Length: > 0 } name) return name;
        }

        return localizeZone(territory, string.Empty);
    }

    private void Capture(ProgressionAttempt active, DateTimeOffset now)
    {
        IBattleNpc? largest = null;
        uint largestMaxHp = 0;
        double bossHp = 0;
        foreach (var actor in objectTable)
        {
            if (actor is not IBattleNpc { BattleNpcKind: BattleNpcSubKind.Combatant } enemy ||
                (enemy.StatusFlags & StatusFlags.Hostile) == 0)
                continue;

            if (!enemy.IsTargetable)
            {
                if (enemy.IsCasting && enemy.CastActionId != 0 &&
                    data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(enemy.CastActionId)?.Name.ToString() is { Length: > 0 } action)
                    active.ObserveCast(now, action);
                continue;
            }
            var maxHp = enemy.MaxHp;
            var hp = enemy.CurrentHp;
            if (maxHp == 0 || hp == 0) continue;

            var fraction = (double)hp / maxHp;
            active.ObserveEnemy(enemy.NameId, fraction, enemy.EntityId);
            if (maxHp <= largestMaxHp) continue;
            largest = enemy;
            largestMaxHp = maxHp;
            bossHp = fraction;
        }

        if (largest is not null)
        {
            var castId = largest.IsCasting ? largest.CastActionId : 0;
            var cast = castId != 0
                ? data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(castId)?.Name.ToString()
                : null;
            active.ObserveBoss(now, largest.NameId, largest.Name.TextValue, bossHp, cast);
        }

        if (active.AwaitingDeath && HasFallenMember(active.Territory)) active.RecordDeath(now);
    }

    private bool HasFallenMember(uint territory)
    {
        if (partyList.Length == 0) return objectTable.LocalPlayer is { CurrentHp: 0 };

        foreach (var player in partyList)
            if (player.Territory.RowId == territory && player.CurrentHP == 0) return true;
        return false;
    }

    private void OnCompleted(IDutyStateEventArgs _) => Finish(true);
    private void OnWiped(IDutyStateEventArgs _) => Finish(false);

    private void Finish(bool cleared)
    {
        var completed = attempt;
        attempt = null;
        if (completed?.Finish(DateTimeOffset.UtcNow, cleared) is { } pull) store.Add(pull);
    }
}
