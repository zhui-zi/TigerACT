using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using TigerACT.Core.Models;
using TigerACT.Protocol;

namespace TigerACT.Infrastructure.Ipc;

internal static class McpLiveServer
{
    private const int MaximumPlayers = 120;

    internal static async Task RunAsync(
        string profileDirectory, Func<JsonObject> status, Func<bool, JsonObject> encounter, CancellationToken shutdown)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new UnauthorizedAccessException("Missing Windows user.");
        var security = new PipeSecurity();
        security.SetOwner(owner);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        var name = McpLiveProtocol.PipeName(profileDirectory);
        await Task.WhenAll(Enumerable.Range(0, McpLiveProtocol.ServerInstances).Select(_ => ListenAsync()))
            .ConfigureAwait(false);

        async Task ListenAsync()
        {
            while (!shutdown.IsCancellationRequested)
            {
                try
                {
                    using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut,
                        McpLiveProtocol.ServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                        1024, 4096, security);
                    await pipe.WaitForConnectionAsync(shutdown).ConfigureAwait(false);
                    await ServeAsync(pipe).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(50, shutdown).ConfigureAwait(false);
                }
            }
        }

        async Task ServeAsync(NamedPipeServerStream pipe)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var token = deadline.Token;
                var request = new byte[1];
                await pipe.ReadExactlyAsync(request, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var result = request[0] switch
                {
                    McpLiveProtocol.Status => status(),
                    McpLiveProtocol.AnonymousEncounter => encounter(true),
                    McpLiveProtocol.NamedEncounter => encounter(false),
                    _ => null,
                };
                if (result is null) return;
                // Avoid caching collectible plugin types in the process-wide JSON serializer.
                var response = JsonSerializer.SerializeToUtf8Bytes(result);
                if (response.Length > McpLiveProtocol.MaximumResponseBytes)
                    response = """{"source":"live","truncated":true,"error":"response_too_large"}"""u8.ToArray();
                var header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, response.Length);
                await pipe.WriteAsync(header, token).ConfigureAwait(false);
                await pipe.WriteAsync(response, token).ConfigureAwait(false);
                // Disconnect discards buffered replies. Give the reader time to consume the frame and close.
                await pipe.ReadAsync(request, token).ConfigureAwait(false);
            }
            // A client disconnect or a failed snapshot must not retire a listener.
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }

    internal static JsonObject Current(bool running, Encounter? current, bool anonymize)
    {
        var fight = running && current is { IsActive: true, IsImported: false } ? current : null;
        var players = fight?.Combatants ?? [];
        static bool PublicNpc(Combatant actor) => !actor.IsLocalPlayer && actor.Id.Length == 8 &&
            actor.Id.StartsWith("40", StringComparison.Ordinal) && actor.Id.All(Uri.IsHexDigit) &&
            actor.Name.IndexOfAny(['@', '(', '（']) < 0;
        var aliases = anonymize
            ? McpLiveProtocol.RosterAliases(players.Where(row => !PublicNpc(row)).Select(row => row.Name))
            : null;
        var rows = new JsonArray();
        foreach (var row in players.Take(MaximumPlayers))
            rows.Add(new JsonObject
            {
                ["player"] = aliases?.GetValueOrDefault(row.Name) ?? row.Name,
                ["is_local_player"] = row.IsLocalPlayer,
                ["job"] = row.Job,
                ["damage"] = row.TotalDamage,
                ["healing"] = row.TotalHealing,
                ["overheal"] = row.TotalOverheal,
                ["damage_taken"] = row.TotalDamageTaken,
                ["deaths"] = row.Deaths,
                ["dps"] = row.Dps,
                ["enc_dps"] = row.EncDps,
                ["rdps"] = row.Rdps,
                ["adps"] = row.Adps,
                ["ndps"] = row.Ndps,
                ["ext_dps"] = row.ExtDps,
                ["effective_healing"] = row.EffectiveHealing,
                ["effective_hps"] = row.EHps,
                ["active_uptime_percent"] = row.ActiveUptimePercent,
                ["raid_buff_given"] = row.RaidBuffGivenDamage,
                ["raid_buff_received"] = row.RaidBuffReceivedDamage,
                ["damage_hits"] = row.DamageHits,
                ["critical_hits"] = row.CriticalHits,
                ["direct_hits"] = row.DirectHits,
                ["critical_direct_hits"] = row.CriticalDirectHits,
                ["highest_damage_action"] = row.HighestDamageAction,
                ["highest_damage"] = row.HighestDamage,
                ["party_group"] = row.PartyGroup,
                ["fflogs_percentile"] = row.FflogsPercentile,
                ["fflogs_metric"] = row.FflogsMetric,
            });
        return new JsonObject
        {
            ["source"] = "live",
            ["parser_running"] = running,
            ["active"] = fight is not null,
            ["encounter"] = fight is null ? null : new JsonObject
            {
                ["encounter_id"] = fight.Id,
                ["territory_id"] = fight.TerritoryId,
                ["zone"] = fight.ZoneName,
                ["start_time"] = fight.StartTime,
                ["duration_seconds"] = fight.EffectiveDuration.TotalSeconds,
                ["total_damage"] = fight.TotalDamage,
                ["total_healing"] = fight.TotalHealing,
                ["total_deaths"] = fight.TotalDeaths,
            },
            ["combatants"] = rows,
            ["truncated"] = players.Count > MaximumPlayers,
        };
    }
}
