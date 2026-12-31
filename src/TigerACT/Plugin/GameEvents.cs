using System.Diagnostics;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.Core.Models;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Processes;
using TigerACT.Meter;
using TigerACT.Overlay;
using TigerACT.Protocol;
using NativeFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private void OnReplayLogLineForHost(
        DateTimeOffset timestamp,
        string rawLine,
        string actLine)
    {
        if (!IsSessionActive())
        {
            return;
        }

        hostSupervisor?.PublishReplayLog(timestamp, rawLine, actLine);
    }

    private void OnHostReplayEnded()
    {
        var host = hostSupervisor;
        if (!IsSessionActive() || host?.ReplaySession is not { } session) return;
        StartBackgroundOperation(async () =>
        {
            await changes.WaitAsync(shutdown.Token).ConfigureAwait(false);
            try
            {
                if (!IsSessionActive() || !ReferenceEquals(host, hostSupervisor) ||
                    host.ReplaySession != session || logReplayController.IsDispatchingToHosts) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                if (await host.RestartAsync(timeout.Token, session).ConfigureAwait(false))
                    await host.WaitForPluginStartupAsync(timeout.Token).ConfigureAwait(false);
            }
            finally { changes.Release(); }
        });
    }

    // Only local speech and drawings may survive a replayed trigger.
    internal static bool IsReplayBlockedHostCommand(string command)
        => command is not ("tts" or "postnamazu.pictoact" or "postnamazu.hint" or
            "postnamazu.warn" or "postnamazu.lockon");

    private void SendEncounterSummaryToChat(
        Encounter encounter,
        GameChatChannel channel,
        EncounterExportPreset preset)
    {
        var commands = EncounterTextExporter.BuildChatCommands(
            encounter,
            configuration.Meter,
            text,
            channel,
            zoneNameLocalizer.Localize,
            preset,
            configuration.Meter.ExportCustomTemplate,
            configuration.Meter.ExportCustomRowTemplate);
        if (commands.Count > 0)
        {
            _ = chatExportSender.SendCommandsAsync(commands, channel);
        }
    }
    private void OnRawLogLineForHost(
        DateTimeOffset timestamp,
        string rawLine,
        string actLine,
        bool isImport)
    {
        if (!IsSessionActive())
        {
            return;
        }
        hostSupervisor?.PublishLog(timestamp, rawLine, actLine, isImport);
    }

    private void StartFflogsEstimates()
    {
        actRuntime.PhaseActionObserved += OnPhaseAction;
        // Enabling inside a duty does not produce a parser zone change.
        _ = services.Framework.RunOnFrameworkThread(() =>
        {
            if (!IsSessionActive() || !configuration.Fflogs.Enabled) return;
            var territory = services.ClientState.TerritoryType;
            estimates.Value.NotifyTerritoryChanged(territory, zoneNameLocalizer.Localize(territory, ""));
        });
    }

    private void SetFflogsEstimatesEnabled(bool enabled)
    {
        if (configuration.Fflogs.Enabled == enabled) return;
        configuration.Fflogs.Enabled = enabled;
        if (enabled)
            StartFflogsEstimates();
        else
        {
            actRuntime.PhaseActionObserved -= OnPhaseAction;
            if (estimates.IsValueCreated) estimates.Value.NotifyCredentialsChanged();
        }
        meterService.Invalidate();
    }

    private void OnPhaseAction(uint action)
    {
        if (IsSessionActive() && configuration.Fflogs.Enabled) estimates.Value.ObserveAction(action);
    }

    private void OnZoneChangedForHost(uint territoryId, string zoneName)
    {
        if (!IsSessionActive())
        {
            return;
        }
        // Trigger repositories are territory-scoped; delayed or indefinite PictoACT VFX from
        // the old territory can never be valid after a zone transition.
        triggernometryNativeBridge?.Clear();
        pictoActOverlay?.Clear();
        var localizedZoneName = zoneNameLocalizer.Localize(territoryId, zoneName);
        if (configuration.Fflogs.Enabled) estimates.Value.NotifyTerritoryChanged(
            territoryId,
            localizedZoneName);
        // ACT exposes the client-language zone name. Trigger packs commonly compare _zone
        // with that localized value, even when the network parser reports an English name.
        lock (hostStateLock)
        {
            hostZone = new HostZoneEvent(territoryId, localizedZoneName, DateTimeOffset.UtcNow);
            hostSupervisor?.PublishZone(territoryId, localizedZoneName);
        }
    }

    private void OnNetworkReceivedForHost(string connection, long epoch, byte[] message)
    {
        if (!IsSessionActive())
        {
            return;
        }
        _ = hostSupervisor?.PublishSilverDasherNetwork(connection, epoch, message);
        if (hostSupervisor is { } host && FieldInstanceReader.Read(message) is { } field)
            host.PublishFieldInstance(field);
    }

    private void OnEncounterChangedForHost(bool finished)
    {
        if (finished)
        {
            if (audioOutput.IsValueCreated) AudioOutput.StopTts();
        }
        else
        {
            logReplayController.NotifyLiveCombatStarted();
        }
        if (!IsSessionActive())
        {
            return;
        }
        lock (hostStateLock)
        {
            hostCombatFinished = finished;
            hostSupervisor?.PublishEncounter(finished);
        }
    }

    private long nextUploadStatusPoll;
    private long nextSlowFrameReport;
    private string? hostEntitySession;

    private void OnFrameworkUpdateForHost(IFramework _)
    {
        if (Volatile.Read(ref pluginInitialized) == 0)
        {
            // The subscription order is intentional, but a construction-time frame must
            // not touch windows that have not yet been assigned.
            return;
        }

        var timing = new HostFrameTiming(Stopwatch.GetTimestamp());
        try { UpdateHostFrame(ref timing); }
        finally
        {
            if (timing.Finish(Stopwatch.GetTimestamp(), ref nextSlowFrameReport) is { } message)
                ReportSlowHostFrame(message);
        }
    }

    private void ReportSlowHostFrame(string message)
        => StartBackgroundOperation(() =>
        {
            logger.Warning(message);
            return Task.CompletedTask;
        });

    private DateTimeOffset entityRetryAt;
    private void UpdateHostFrame(ref HostFrameTiming timing)
    {
        CheckActiveParsers();
        if (uploads.IsValueCreated && Environment.TickCount64 >= nextUploadStatusPoll)
        {
            nextUploadStatusPoll = Environment.TickCount64 + 750;
            Uploads.Tick();
        }
        if (!IsSessionActive())
        {
            return;
        }
        var host = hostSupervisor;
        var hostsActive = host?.IsRunning == true;
        if (!actRuntime.IsParserRunning && !hostsActive)
        {
            if (nextHostEntitySnapshotAt != default || localPlayerPoseSnapshot != null)
            {
                hostEntitySnapshotBaseline = null;
                hostEntityBaselineById = null;
                nextHostEntitySnapshotAt = default;
                Volatile.Write(ref localPlayerPoseSnapshot, null);
                Volatile.Write(ref playerIdentitySnapshot, []);
                Volatile.Write(ref observedPlayerIdentitySnapshot, []);
            }
            return;
        }
        timing.Enter("combat state", Stopwatch.GetTimestamp());
        encounterModeStateProvider.Update();
        timing.Enter("overlay and pose", Stopwatch.GetTimestamp());
        var now = DateTimeOffset.UtcNow;
        if (actRuntime.IsOverlayRunning) UpdateHtmlOverlaySuppression(now);
        if (hostsActive)
        {
            ApplyPendingPostNamazuHeading(now);
            hostSupervisor?.SetMemoryProtectionCombatState(encounterModeStateProvider.Read().InCombat);
        }
        if (actRuntime.IsOverlayRunning)
            UpdatePlayerPose(now);
        else if (localPlayerPoseSnapshot != null)
            Volatile.Write(ref localPlayerPoseSnapshot, null);

        if (hostsActive && now < entityRetryAt) return;
        var session = host?.EntitySession;
        var fullSnapshotDue = now >= nextHostEntitySnapshotAt ||
            (hostsActive && (hostEntitySnapshotBaseline is null || session != hostEntitySession));
        if (!hostsActive)
        {
            if (!fullSnapshotDue) return;
            timing.Enter("player roster", Stopwatch.GetTimestamp());
            nextHostEntitySnapshotAt = now.AddMilliseconds(500);
            hostEntitySnapshotBaseline = null;
            hostEntityBaselineById = null;
            try
            {
                RefreshRoster();
                PublishRoster(ref observedPlayerIdentitySnapshot,
                    ShouldScanNearby() ? BuildObservedPlayerIdentities(objectTable) : []);
            }
            catch (Exception ex)
            {
                if (now >= nextHostEntitySnapshotFailureLogAt)
                {
                    nextHostEntitySnapshotFailureLogAt = now.AddSeconds(10);
                    logger.Error(ex, "Player snapshot failed.");
                }
            }
            return;
        }
        if (!fullSnapshotDue && now < nextHostEntityDeltaAt)
        {
            return;
        }
        nextHostEntityDeltaAt = now.AddMilliseconds(30);
        if (fullSnapshotDue)
        {
            nextHostEntitySnapshotAt = now.AddMilliseconds(500);
        }

        try
        {
            // Reserved before the object table is read; see HostEntityEpochClock.
            var epoch = hostEntityEpochClock.BeginCapture();
            var baseline = hostEntitySnapshotBaseline;
            var baselineById = hostEntityBaselineById;
            if (!fullSnapshotDue && baseline is not null && baselineById is not null)
            {
                timing.Enter("entity delta", Stopwatch.GetTimestamp());
                var directDelta = FfxivEntitySnapshotBuilder.TryBuildDeltaDirect(
                    objectTable,
                    partyList,
                    services.ClientState,
                    playerState,
                    now,
                    baseline,
                    baselineById,
                    epoch,
                    hostEntityPartyTypesBuffer,
                    hostEntitySeenIdsBuffer);
                if (directDelta is not null)
                {
                    // An unchanged table is normally not worth a message, but a forwarded log line may
                    // be waiting in the Host for exactly this capture.
                    if (directDelta.Upserts.Count == 0 && directDelta.RemovedIds.Count == 0 &&
                        !hostEntityEpochClock.IsCaptureAwaited)
                    {
                        return;
                    }

                    timing.Enter("enqueue delta", Stopwatch.GetTimestamp());
                    if (host?.PublishFfxivEntityDelta(directDelta) == true)
                        hostEntityEpochClock.MarkPublished(epoch);
                    return;
                }

                // Territory or local player changed; promote to a full snapshot immediately.
                nextHostEntitySnapshotAt = now.AddMilliseconds(500);
            }

            timing.Enter("player roster", Stopwatch.GetTimestamp());
            RefreshRoster();
            timing.Enter("entity snapshot", Stopwatch.GetTimestamp());
            List<ActPlayerIdentity>? nearby = ShouldScanNearby() ? new() : null;
            var snapshot = FfxivEntitySnapshotBuilder.Build(
                objectTable,
                partyList,
                services.ClientState,
                playerState,
                now,
                out var nextBaselineById, nearby, hostEntityPartyTypesBuffer) with { Epoch = epoch };
            PublishRoster(ref observedPlayerIdentitySnapshot, nearby?.ToArray() ?? []);
            timing.Enter("enqueue snapshot", Stopwatch.GetTimestamp());
            if (host?.PublishFfxivEntities(snapshot) != true)
            {
                entityRetryAt = now.AddMilliseconds(250);
                hostEntitySnapshotBaseline = null;
                hostEntityBaselineById = null;
                return;
            }
            hostEntitySession = session;
            hostEntitySnapshotBaseline = snapshot;
            hostEntityBaselineById = nextBaselineById;
            hostEntityEpochClock.MarkPublished(epoch);
        }
        catch (Exception ex)
        {
            if (now >= nextHostEntitySnapshotFailureLogAt)
            {
                nextHostEntitySnapshotFailureLogAt = now.AddSeconds(10);
                logger.Error(ex, "Game-side FFXIV entity snapshot failed.");
            }
        }
    }

    private void UpdatePlayerPose(DateTimeOffset now)
    {
        try
        {
            var localPlayer = objectTable.LocalPlayer;
            if (localPlayer is null || localPlayer.EntityId == 0)
            {
                if (Volatile.Read(ref localPlayerPoseSnapshot) is not null)
                {
                    Volatile.Write(ref localPlayerPoseSnapshot, null);
                }
            }
            else
            {
                var pos = localPlayer.Position;
                var rot = localPlayer.Rotation;
                var prev = Volatile.Read(ref localPlayerPoseSnapshot);
                if (prev is null ||
                    prev.EntityId != localPlayer.EntityId ||
                    prev.PositionX != pos.X ||
                    prev.PositionY != pos.Z ||
                    prev.PositionZ != pos.Y ||
                    prev.Rotation != rot)
                {
                    Volatile.Write(
                        ref localPlayerPoseSnapshot,
                        ActPlayerPose.FromDalamud(localPlayer.EntityId, pos.X, pos.Y, pos.Z, rot));
                }
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref localPlayerPoseSnapshot, null);
            if (now >= nextHostEntitySnapshotFailureLogAt)
            {
                nextHostEntitySnapshotFailureLogAt = now.AddSeconds(10);
                logger.Error(ex, "Game-side local player pose snapshot failed.");
            }
        }
    }

    private void RefreshRoster()
        => PublishRoster(ref playerIdentitySnapshot, BuildPlayerIdentities(playerState, partyList, objectTable,
            services.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Unconscious]));

    private bool ShouldScanNearby()
        => actRuntime.IsParserRunning && playerState.IsLoaded &&
           ParserScopePolicy.ResolveEffectiveScope(configuration.ParserScope, playerIdentitySnapshot) == ParserScope.All;

    private static void PublishRoster(ref IReadOnlyList<ActPlayerIdentity> target, IReadOnlyList<ActPlayerIdentity> next)
    {
        var previous = Volatile.Read(ref target);
        if (previous.Count == next.Count)
        {
            var i = 0;
            while (i < previous.Count && previous[i] == next[i]) i++;
            if (i == previous.Count) return;
        }
        Volatile.Write(ref target, next);
    }

    private static IReadOnlyList<ActPlayerIdentity> BuildPlayerIdentities(
        IPlayerState playerState,
        IPartyList partyList,
        IObjectTable objectTable,
        bool localPlayerDead)
    {
        var identities = new Dictionary<string, ActPlayerIdentity>(StringComparer.OrdinalIgnoreCase);
        ActPlayerIdentity? local = null;
        var localGameObject = objectTable.LocalPlayer;
        if (playerState.IsLoaded && !string.IsNullOrWhiteSpace(playerState.CharacterName))
        {
            var localPosition = ActCoordinateMapper.FromDalamud(
                localGameObject?.Position.X ?? 0,
                localGameObject?.Position.Y ?? 0,
                localGameObject?.Position.Z ?? 0);
            local = new ActPlayerIdentity(
                playerState.CharacterName,
                playerState.HomeWorld.ValueNullable?.Name.ToString() ?? string.Empty,
                playerState.ClassJob.ValueNullable?.Abbreviation.ToString() ?? string.Empty,
                true,
                localPlayerDead)
            {
                EntityId = playerState.EntityId,
                ContentId = playerState.ContentId,
                WorldId = playerState.HomeWorld.RowId,
                JobId = unchecked((byte)playerState.ClassJob.RowId),
                Level = unchecked((byte)playerState.EffectiveLevel),
                CurrentHp = localPlayerDead ? 0u : 1u,
                MaxHp = 1,
                PositionX = localPosition.X,
                PositionY = localPosition.Y,
                PositionZ = localPosition.Z,
                Rotation = localGameObject?.Rotation ?? 0,
            };
        }

        foreach (var (member, partyGroup) in PartyRosterReader.Read(partyList))
        {
            var name = member.Name.TextValue;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var position = ActCoordinateMapper.FromDalamud(
                member.Position.X,
                member.Position.Y,
                member.Position.Z);
            var identity = new ActPlayerIdentity(
                name,
                member.World.ValueNullable?.Name.ToString() ?? string.Empty,
                member.ClassJob.ValueNullable?.Abbreviation.ToString() ?? string.Empty,
                member.ContentId != 0 && playerState.ContentId != 0
                    ? member.ContentId == playerState.ContentId
                    : member.EntityId is not (0 or 0xE0000000) && member.EntityId == playerState.EntityId,
                member.MaxHP > 0 && member.CurrentHP == 0)
            {
                EntityId = member.EntityId,
                ContentId = member.ContentId,
                WorldId = member.World.RowId,
                JobId = unchecked((byte)member.ClassJob.RowId),
                Level = member.Level,
                CurrentHp = member.CurrentHP,
                MaxHp = member.MaxHP,
                CurrentMp = member.CurrentMP,
                MaxMp = member.MaxMP,
                TerritoryId = unchecked((ushort)member.Territory.RowId),
                PositionX = position.X,
                PositionY = position.Y,
                PositionZ = position.Z,
                Rotation = member.GameObject?.Rotation ?? 0,
                PartyGroup = partyGroup,
            };
            identities[identity.DisplayName] = identity;
        }

        return CompletePartyRoster(local, identities.Values.ToArray());
    }

    internal static ActPlayerIdentity[] CompletePartyRoster(ActPlayerIdentity? local, ActPlayerIdentity[] members)
    {
        if (local is null) return members;
        var index = Array.FindIndex(members, static member => member.IsLocalPlayer);
        if (index < 0)
        {
            // During a transition only the name may be loaded. Never guess between worlds.
            for (var i = 0; i < members.Length; i++)
            {
                var candidate = members[i];
                if (!local.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase) ||
                    (local.ContentId != 0 && candidate.ContentId != 0 && local.ContentId != candidate.ContentId) ||
                    (local.EntityId is not (0 or 0xE0000000) && candidate.EntityId is not (0 or 0xE0000000) &&
                     local.EntityId != candidate.EntityId) ||
                    (local.WorldId != 0 && candidate.WorldId != 0 && local.WorldId != candidate.WorldId) ||
                    (!string.IsNullOrWhiteSpace(local.World) && !string.IsNullOrWhiteSpace(candidate.World) &&
                     !local.World.Equals(candidate.World, StringComparison.OrdinalIgnoreCase))) continue;
                if (index >= 0) return members;
                index = i;
            }
        }
        if (index < 0) return [local, .. members];
        var member = members[index];
        if (index != 0) Array.Copy(members, 0, members, 1, index);
        members[0] = member.IsLocalPlayer && !string.IsNullOrWhiteSpace(member.World) &&
            !string.IsNullOrWhiteSpace(member.Job) && member.EntityId is not (0 or 0xE0000000) &&
            member.ContentId != 0 ? member : member with
        {
            IsLocalPlayer = true,
            World = string.IsNullOrWhiteSpace(member.World) ? local.World : member.World,
            WorldId = member.WorldId == 0 ? local.WorldId : member.WorldId,
            Job = string.IsNullOrWhiteSpace(member.Job) ? local.Job : member.Job,
            JobId = member.JobId == 0 ? local.JobId : member.JobId,
            EntityId = member.EntityId is 0 or 0xE0000000 ? local.EntityId : member.EntityId,
            ContentId = member.ContentId == 0 ? local.ContentId : member.ContentId,
        };
        return members;
    }

    internal static IReadOnlyList<ActPlayerIdentity> BuildObservedPlayerIdentities(IObjectTable objectTable)
    {
        var nearby = new List<ActPlayerIdentity>();
        var local = objectTable.LocalPlayer?.EntityId ?? 0;
        foreach (var obj in objectTable)
            if (obj is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter player)
                FfxivEntitySnapshotBuilder.AddPlayer(nearby, player, local);
        return nearby.ToArray();
    }

    private GameRegionSelection ResolveGameRegionSelection()
        => GameRegionResolver.Resolve(
            configuration.GameRegionMode,
            clientLanguageName,
            nativeClientLanguageCode);

    private HostGameContext GetHostGameContext()
        => ResolveGameRegionSelection().ToHostContext();

    private static unsafe byte? ReadNativeClientLanguageCode(IPluginLog log)
    {
        try
        {
            var framework = NativeFramework.Instance();
            return framework == null ? null : framework->ClientLanguage;
        }
        catch (Exception exception)
        {
            // A missing native address must not prevent startup; Auto visibly falls back
            // to Global and the manual selector remains available.
            log.Warning(exception, "The native FFXIV client region could not be read.");
            return null;
        }
    }

    private void UpdateHtmlOverlaySuppression(DateTimeOffset now, bool force = false)
    {
        if (!force && now < nextForegroundCheckAt)
        {
            return;
        }

        nextForegroundCheckAt = now.AddMilliseconds(100);
        var fusion = configuration.OverlayFusion ??= new GameUiFusionSettings();
        GameUiFusionPolicy.SyncDalamudUiHideFlags(services.PluginInterface.UiBuilder, fusion);
        // Evaluate GameUiFusionPolicy on Framework.Update as well as DrawCore so cutscene /
        // GPose / ScrollLock suppression still updates when Dalamud skips Draw().
        var fusionContext = GameUiFusionPolicy.Capture(
            services.Condition,
            services.ClientState,
            gameGui,
            services.PluginInterface.UiBuilder);
        var fusionDecision = GameUiFusionPolicy.Evaluate(fusion, fusionContext);

        // Native in-game overlays render inside the game framebuffer and never float over
        // other desktop apps, so OS foreground focus suppression only applies to legacy WinForms.
        var focusSuppressed = fusion.RenderMode == OverlayRenderMode.LegacyWinForms &&
                              configuration.HideHtmlOverlaysWhenGameUnfocused &&
                              !GameForegroundDetector.IsCurrentProcessForeground();
        var shouldSuppress = 
                             focusSuppressed ||
                             fusionDecision.SuppressOverlays;
        if (!force && shouldSuppress == htmlOverlaySuppressionApplied)
        {
            return;
        }

        htmlOverlaySuppressionApplied = shouldSuppress;
        actRuntime.SetHtmlOverlaysSuppressed(shouldSuppress);
    }

}
