using System.Text.Json;
using System.Reflection;
using System.Xml.Linq;
using TigerACT.Host;
using TigerACT.Protocol;
using Mono.Cecil;

internal sealed partial class HostScenarios
{
    void ValidateFfxivRegionContext()
    {
        var repository = new FfxivDataRepository();
        repository.SetGameContext(new HostGameContext(
            HostGameRegion.Global,
            HostClientLanguage.Japanese));
        Assert(
            repository.GetGameRegion() == (byte)HostGameRegion.Global &&
            repository.GetSelectedLanguageID() == FFXIV_ACT_Plugin.Common.Language.Japanese,
            "The independent ACT Host did not expose the selected Global region and client language.");

        repository.SetGameContext(new HostGameContext(
            HostGameRegion.Chinese,
            HostClientLanguage.Chinese));
        Assert(
            repository.GetGameRegion() == (byte)HostGameRegion.Chinese &&
            repository.GetSelectedLanguageID() == FFXIV_ACT_Plugin.Common.Language.Chinese,
            "The independent ACT Host did not switch back to the Chinese region and language.");
    }

    void ValidateForegroundNotificationRouting()
    {
        var detector = typeof(HostPluginBridge).Assembly.GetType(
                           "TigerACT.Host.GameForegroundDetector")
                       ?? throw new TypeLoadException("Game foreground detector was not found.");
        var isForegroundProcess = detector.GetMethod(
                                      "IsForegroundProcess",
                                      BindingFlags.Static | BindingFlags.NonPublic)
                                  ?? throw new MissingMethodException(
                                      detector.FullName,
                                      "IsForegroundProcess");
        bool Invoke(int gameProcessId, int foregroundProcessId)
            => isForegroundProcess.Invoke(null, [gameProcessId, foregroundProcessId]) as bool? == true;
        Assert(
            Invoke(4242, 4242) &&
            !Invoke(4242, 5252) &&
            !Invoke(0, 0),
            "Notification routing no longer selects the Dalamud channel only when the game process owns the foreground window.");
    }

    void ValidateTriggernometryConfigurationRecovery()
    {
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            $"TigerACT-Triggernometry-Recovery-{Guid.NewGuid():N}");
        try
        {
            var configurationDirectory = Path.Combine(temporaryRoot, "Config");
            Directory.CreateDirectory(configurationDirectory);
            var configurationPath = Path.Combine(
                configurationDirectory,
                "Triggernometry.config.xml");
            var previousPath = configurationPath + ".previous";
            File.WriteAllText(configurationPath, "<Configuration><Root>");
            File.WriteAllText(
                previousPath,
                "<?xml version=\"1.0\"?><Configuration><Root /></Configuration>");

            var recoveryType = typeof(HostPluginBridge).Assembly.GetType(
                                   "TigerACT.Host.TriggernometryConfigurationRecovery")
                               ?? throw new TypeLoadException(
                                   "Triggernometry configuration recovery was not found.");
            var recover = recoveryType.GetMethod(
                              "TryRecover",
                              BindingFlags.Static | BindingFlags.NonPublic)
                          ?? throw new MissingMethodException(recoveryType.FullName, "TryRecover");
            var result = recover.Invoke(null, [temporaryRoot]) as string;
            Assert(
                result?.Contains("Recovered", StringComparison.Ordinal) == true &&
                XDocument.Load(configurationPath).Root?.Name.LocalName == "Configuration" &&
                File.Exists(previousPath) &&
                Directory.EnumerateFiles(
                        configurationDirectory,
                        "Triggernometry.config.xml.corrupt-*.xml")
                    .Count() == 1,
                "Triggernometry did not atomically restore a valid previous configuration while preserving the damaged bytes.");

            Assert(
                recover.Invoke(null, [temporaryRoot]) is null,
                "Triggernometry recovery rewrote an already valid primary configuration.");
        }
        finally
        {
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, recursive: true);
            }
        }
    }

    void ValidatePictoActActorRemovalExtraction()
    {
        var extracted = HostPluginBridge.ExtractPictoActActorRemovalCommands(
            "Action: Remove\nType: Static\nTag: STATIC\n---\n" +
            "Action: Remove\nType: ActorVfx\nTag: ACTOR\n---\n" +
            "Omen: Circle\nTag: CREATE\n---\n" +
            "Action: Remove\nRegex: ^ALL$");
        Assert(
            !extracted.Contains("STATIC", StringComparison.Ordinal) &&
            !extracted.Contains("CREATE", StringComparison.Ordinal) &&
            extracted.Contains("ACTOR", StringComparison.Ordinal) &&
            extracted.Contains("^ALL$", StringComparison.Ordinal) &&
            System.Text.RegularExpressions.Regex.Matches(
                extracted,
                "Action: Remove",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant).Count == 2,
            "PictoACT ActorVfx/all removal routing did not preserve the upstream-owned subset.");
    }

    void ValidateOverlayPluginCompatibilityTypeName()
    {
        var facadeType = typeof(HostPluginBridge).Assembly.GetType("OverlayPlugin")
                         ?? throw new TypeLoadException(
                             "The ACT OverlayPlugin compatibility identity must be named exactly OverlayPlugin.");
        Assert(
            facadeType.FullName == "OverlayPlugin" &&
            typeof(Advanced_Combat_Tracker.IActPluginV1).IsAssignableFrom(facadeType),
            $"ACT OverlayPlugin compatibility identity was '{facadeType.FullName}'.");
    }

    async Task ValidateGenericPluginLoadsOnlyAfterConsentAsync()
    {
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            $"TigerACT-Generic-Host-{Guid.NewGuid():N}");
        var temporaryPluginRoot = Path.Combine(temporaryRoot, "plugins");
        var temporaryConfigRoot = Path.Combine(temporaryRoot, "config");
        Directory.CreateDirectory(temporaryPluginRoot);
        Directory.CreateDirectory(Path.Combine(temporaryConfigRoot, "Config"));
        try
        {
            foreach (var pluginId in new[] { "community.allowed", "community.denied" })
            {
                var installRoot = Path.Combine(temporaryPluginRoot, pluginId);
                Directory.CreateDirectory(installRoot);
                var entryAssembly = Path.Combine(
                    installRoot,
                    Path.GetFileName(Assembly.GetExecutingAssembly().Location));
                File.Copy(Assembly.GetExecutingAssembly().Location, entryAssembly);
                await File.WriteAllTextAsync(
                    Path.Combine(installRoot, "actcompat.plugin.json"),
                    JsonSerializer.Serialize(new
                    {
                        id = pluginId,
                        name = pluginId,
                        version = "1.0.0",
                        entryAssembly = Path.GetFileName(entryAssembly),
                        entryType = typeof(GenericActPluginHostFixture).FullName,
                        hostApiVersion = 1,
                    }));
            }

            var (host, pipe, session) = await StartConnectedHostAsync(
                loadPlugins: true,
                pluginRootOverride: temporaryPluginRoot,
                configRootOverride: temporaryConfigRoot);
            await using (pipe)
            using (host)
            {
                _ = await ReadWithTimeoutAsync(pipe);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        1,
                        HostMessageTypes.Hello,
                        HostMessagePriority.Control,
                        new HostHello(
                            "game-bridge",
                            "1",
                            Environment.ProcessId,
                            [HostProtocol.CurrentVersion], CombatLogDirectory: temporaryRoot)),
                    CancellationToken.None);
                await ReadUntilAsync(pipe, HostMessageTypes.HelloAck);
                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        2,
                        HostMessageTypes.Permissions,
                        HostMessagePriority.Control,
                        new HostPermissionSnapshot(
                            new Dictionary<string, IReadOnlyList<string>>
                            {
                                ["community.allowed"] =
                                [
                                    "ReadCombatLogs",
                                    "ReadLocalConfiguration",
                                    "TextToSpeech",
                                ],
                            },
                            ["community.allowed"])),
                    CancellationToken.None);
                var healthEnvelope = await ReadUntilAsync(pipe, HostMessageTypes.Health, 30);
                var health = healthEnvelope.Payload.Deserialize<HostHealth>()
                             ?? throw new InvalidDataException(
                                 "Generic Host returned no health state.");
                Assert(
                    health.State == "plugins.ready" &&
                    health.Detail.Contains("community.allowed", StringComparison.OrdinalIgnoreCase),
                    $"Authorized generic plugin did not initialize: {health.State}: {health.Detail}");

                var heartbeatEnvelope = await ReadUntilAsync(pipe, HostMessageTypes.Heartbeat, 30);
                var heartbeat = heartbeatEnvelope.Payload.Deserialize<HostHeartbeat>()
                                ?? throw new InvalidDataException(
                                    "Generic Host returned no heartbeat state.");
                Assert(
                    heartbeat.Stages.Any(stage =>
                        stage.PluginId == "community.allowed" &&
                        stage.Stage == "InitPlugin" &&
                        stage.State == "success"),
                    "Authorized generic plugin did not report a successful InitPlugin stage.");
                Assert(
                    !heartbeat.Stages.Any(stage =>
                        stage.PluginId == "community.denied" &&
                        stage.State == "success"),
                    "Untrusted generic plugin entered the shared Host's successful stage set.");

                var sequence = 2L;
                async Task Send(string type, object payload)
                    => await HostFrameCodec.WriteAsync(pipe.Writer,
                        HostEnvelope.Create(session, ++sequence, type, HostMessagePriority.Control, payload), CancellationToken.None);
                async Task ExpectLog(string text, bool imported, string path, bool combat)
                {
                    await Send(HostMessageTypes.LogBatch, new[] { new HostLogEvent(DateTimeOffset.UtcNow, "raw", imported, text) });
                    var reply = (await ReadUntilAsync(pipe, HostMessageTypes.GenericTtsRequest, 10)).Payload.Deserialize<HostTtsRequest>();
                    Assert(reply is { Source: "generic" } && reply.Text == $"{text}|{imported}|Generic Zone|{combat}|{path}",
                        "Generic Host lost ACT-formatted logs, import flag, zone/combat state, directory or TTS: " + reply);
                }
                // The fixture subscribes only to OnLogLineRead, reproducing the original
                // missing-before-subscriber failure in the real out-of-process Host.
                await Send(HostMessageTypes.CombatStarted, new HostCombatEvent(true, DateTimeOffset.UtcNow));
                await Send(HostMessageTypes.ZoneChanged, new HostZoneEvent(1, "Generic Zone", DateTimeOffset.UtcNow));
                await ExpectLog("generic-probe:first", false, temporaryRoot, true);
                await Send(HostMessageTypes.CombatLogDirectory, temporaryConfigRoot);
                await Send(HostMessageTypes.CombatEnded, new HostCombatEvent(false, DateTimeOffset.UtcNow));
                await ExpectLog("generic-probe:second", true, temporaryConfigRoot, false);

                await HostFrameCodec.WriteAsync(
                    pipe.Writer,
                    HostEnvelope.Create(
                        session,
                        ++sequence,
                        HostMessageTypes.Shutdown,
                        HostMessagePriority.Control,
                        new HostHealth(
                            "stopping",
                            "generic plugin consent smoke",
                            DateTimeOffset.UtcNow)),
                    CancellationToken.None);
                await ReadUntilAsync(pipe, HostMessageTypes.ShutdownAck, 30);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var (output, error) = ReadProcessLog(host);
                Assert(
                    host.ExitCode == 0 &&
                    output.Contains(
                        "Legacy plugin 'community.allowed' loaded out-of-process.",
                        StringComparison.Ordinal) &&
                    !output.Contains(
                        "Legacy plugin 'community.denied' loaded out-of-process.",
                        StringComparison.Ordinal),
                    $"Generic Host consent boundary failed.{Environment.NewLine}{output}{Environment.NewLine}{error}");
            }
        }
        finally
        {
            await DeleteTemporaryDirectoryWithRetryAsync(temporaryRoot);
        }
    }

    void ValidateFfxivEntityDeltaRepository()
    {
        var baselineAt = DateTimeOffset.UtcNow;
        var baseline = CreateTestFfxivSnapshot(timestamp: baselineAt);
        var repository = new FfxivDataRepository();
        repository.Apply(baseline);

        var target = CreateTestFfxivSnapshot(
            includeTarget: true,
            timestamp: baselineAt.AddMilliseconds(30)).Combatants.Single(combatant =>
                combatant.Id == 0x10005678);
        Assert(
            repository.ApplyDelta(new HostFfxivEntityDelta(
                baseline.TerritoryId,
                baseline.CurrentPlayerId,
                baseline.Timestamp,
                baselineAt.AddMilliseconds(30),
                [target],
                [])) &&
            repository.GetCombatantList().Any(combatant => combatant.ID == target.Id),
            "A newly observed entity did not reach the Host through the incremental path.");

        Assert(
            repository.ApplyDelta(new HostFfxivEntityDelta(
                baseline.TerritoryId,
                baseline.CurrentPlayerId,
                baseline.Timestamp,
                baselineAt.AddMilliseconds(60),
                [],
                [])) &&
            repository.GetCombatantList().All(combatant => combatant.ID != target.Id),
            "A coalesced latest delta retained an entity that was absent from its full baseline overlay.");

        var fallback = CreateTestFfxivSnapshot(
            includeTarget: true,
            timestamp: baselineAt.AddMilliseconds(500));
        repository.Apply(fallback);
        var latestTarget = target with { PosX = target.PosX + 10 };
        var invalidPlaceholder = target with
        {
            Id = 0xE0000000,
            Name = "Invalid Placeholder",
        };
        repository.Apply(fallback with
        {
            Timestamp = baselineAt.AddMilliseconds(510),
            Combatants =
            [
                .. fallback.Combatants,
                latestTarget,
                invalidPlaceholder,
                invalidPlaceholder,
            ],
        });
        var normalizedCombatants = repository.GetCombatantList();
        Assert(
            normalizedCombatants.Count(combatant => combatant.ID == target.Id) == 1 &&
            normalizedCombatants.Single(combatant => combatant.ID == target.Id).PosX == latestTarget.PosX &&
            normalizedCombatants.All(combatant => combatant.ID != invalidPlaceholder.Id) &&
            !repository.ApplyDelta(new HostFfxivEntityDelta(
                baseline.TerritoryId,
                baseline.CurrentPlayerId,
                baseline.Timestamp,
                baselineAt.AddMilliseconds(530),
                [],
                [])),
            "The full snapshot did not normalize duplicate/invalid actors or supersede an old delta.");

        var player = baseline.Combatants.Single(combatant => combatant.Id == baseline.CurrentPlayerId);
        var pet = target with { Id = 0x40001234, OwnerId = player.Id, Name = "Host Smoke Pet" };
        repository.Apply(baseline with
        {
            Timestamp = baselineAt.AddMilliseconds(600),
            Combatants = [player with { OwnerId = 0xE0000000 }, pet],
        });
        var owned = repository.GetCombatantList();
        Assert(
            owned.Single(combatant => combatant.ID == player.Id).OwnerID == 0 &&
            owned.Single(combatant => combatant.ID == pet.Id).OwnerID == player.Id,
            "Host combatants did not expose Dalamud's no-owner value as ACT's OwnerID 0.");

        // Deltas arrive every 30 ms. An actor that only moved is sent without its statuses and
        // named in KeepStatusIds; actors the delta does not mention are not rebuilt at all.
        var buffed = player with
        {
            Statuses = [new HostFfxivStatus(50, 1, 20, player.Id), new HostFfxivStatus(51, 0, 8, pet.Id)],
        };
        var bystander = pet with { Id = 0x40004321, OwnerId = 0xE0000000, Name = "Host Smoke Bystander" };
        var keptAt = baselineAt.AddMilliseconds(700);
        repository.Apply(baseline with { Timestamp = keptAt, Combatants = [bystander, buffed] });
        var beforeDelta = repository.GetCombatantList();
        var buffsBefore = beforeDelta.Single(combatant => combatant.ID == player.Id).NetworkBuffs;
        Assert(
            beforeDelta[0].ID == player.Id && buffsBefore.Length == 2,
            "The local player is no longer listed first, or its statuses were lost in a full snapshot.");
        Assert(
            repository.ApplyDelta(new HostFfxivEntityDelta(
                baseline.TerritoryId,
                baseline.CurrentPlayerId,
                keptAt,
                keptAt.AddMilliseconds(30),
                [buffed with { PosX = buffed.PosX + 3, Statuses = [] }],
                [],
                KeepStatusIds: [player.Id])),
            "A delta that keeps statuses was rejected.");
        var afterDelta = repository.GetCombatantList();
        var movedPlayer = afterDelta.Single(combatant => combatant.ID == player.Id);
        Assert(
            afterDelta[0].ID == player.Id &&
            movedPlayer.PosX == buffed.PosX + 3 &&
            ReferenceEquals(movedPlayer.NetworkBuffs, buffsBefore) &&
            movedPlayer.NetworkBuffs.Select(buff => (int)buff.BuffID).SequenceEqual([50, 51]) &&
            ReferenceEquals(
                afterDelta.Single(combatant => combatant.ID == bystander.Id),
                beforeDelta.Single(combatant => combatant.ID == bystander.Id)),
            "A moved actor lost the statuses its delta left out, or an untouched actor was rebuilt.");
        // Without the list an empty status list means what it says: the statuses are gone.
        Assert(
            repository.ApplyDelta(new HostFfxivEntityDelta(
                baseline.TerritoryId,
                baseline.CurrentPlayerId,
                keptAt,
                keptAt.AddMilliseconds(60),
                [buffed with { Statuses = [] }],
                [])) &&
            repository.GetCombatantList().Single(combatant => combatant.ID == player.Id).NetworkBuffs.Length == 0 &&
            repository.GetCombatantList().Count == 2,
            "An actor whose statuses ended kept them.");
        // A removed actor disappears and a new one is appended, with the player still first.
        Assert(
            repository.ApplyDelta(new HostFfxivEntityDelta(
                baseline.TerritoryId,
                baseline.CurrentPlayerId,
                keptAt,
                keptAt.AddMilliseconds(90),
                [pet],
                [bystander.Id])) &&
            repository.GetCombatantList().Select(combatant => combatant.ID).SequenceEqual([player.Id, pet.Id]),
            "Removal and insertion in one delta produced the wrong actor list.");
    }

    IEnumerable<TypeDefinition> EnumerateCecilTypes(TypeDefinition type)
    {
        yield return type;
        foreach (var nested in type.NestedTypes.SelectMany(EnumerateCecilTypes))
        {
            yield return nested;
        }
    }

    HostFfxivEntitySnapshot CreateTestFfxivSnapshot(
        bool includeTarget = false,
        DateTimeOffset? timestamp = null)
        => new(
            TerritoryId: 1,
            CurrentPlayerId: 0x10001234,
            Timestamp: timestamp ?? DateTimeOffset.UtcNow,
            Combatants: new[]
            {
                new HostFfxivCombatant(
                    Id: 0x10001234,
                    OwnerId: 0,
                    Type: 1,
                    Job: 19,
                    Level: 100,
                    Name: "Host Smoke Player",
                    CurrentHp: 100_000,
                    MaxHp: 100_000,
                    CurrentMp: 10_000,
                    MaxMp: 10_000,
                    CurrentCp: 0,
                    MaxCp: 0,
                    CurrentGp: 0,
                    MaxGp: 0,
                    IsCasting: false,
                    CastId: 0,
                    CastTargetId: 0,
                    CastTime: 0,
                    MaxCastTime: 0,
                    PosX: 1.25f,
                    PosY: 2.5f,
                    PosZ: -3.75f,
                    Heading: 0.5f,
                    CurrentWorldId: 21,
                    WorldId: 21,
                    WorldName: "Ravana",
                    BNpcNameId: 0,
                    BNpcId: 0,
                    TargetId: 0,
                    EffectiveDistance: 0,
                    PartyType: 1,
                    Address: 0x12345678,
                    Statuses: [new HostFfxivStatus(1191, 1, 20, 0x10001234)]),
            }.Concat(includeTarget
                ?
                [
                    new HostFfxivCombatant(
                        Id: 0x10005678,
                        OwnerId: 0,
                        Type: 2,
                        Job: 0,
                        Level: 100,
                        Name: "Host Smoke Target",
                        CurrentHp: 5_000_000,
                        MaxHp: 5_000_000,
                        CurrentMp: 0,
                        MaxMp: 0,
                        CurrentCp: 0,
                        MaxCp: 0,
                        CurrentGp: 0,
                        MaxGp: 0,
                        IsCasting: false,
                        CastId: 0,
                        CastTargetId: 0,
                        CastTime: 0,
                        MaxCastTime: 0,
                        PosX: 91.25f,
                        PosY: 2.5f,
                        PosZ: 108.75f,
                        Heading: 1.5f,
                        CurrentWorldId: 0,
                        WorldId: 0,
                        WorldName: string.Empty,
                        BNpcNameId: 12345,
                        BNpcId: 67890,
                        TargetId: 0,
                        EffectiveDistance: 5,
                        PartyType: 0,
                        Address: 0x23456789,
                        Statuses: []),
                ]
                : []).ToArray());
}
