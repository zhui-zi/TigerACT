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
        using var pipe = NamedPipeServerStreamAcl.Create(McpLiveProtocol.PipeName(profileDirectory),
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 4096, security);

        while (!shutdown.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(shutdown).ConfigureAwait(false);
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
                if (result is null) continue;
                // Avoid caching collectible plugin types in the process-wide JSON serializer.
                var response = JsonSerializer.SerializeToUtf8Bytes(result);
                if (response.Length > McpLiveProtocol.MaximumResponseBytes) continue;
                var header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, response.Length);
                await pipe.WriteAsync(header, token).ConfigureAwait(false);
                await pipe.WriteAsync(response, token).ConfigureAwait(false);
                // Disconnect discards buffered replies. Give the reader time to consume the frame and close.
                await pipe.ReadAsync(request, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!shutdown.IsCancellationRequested) { }
            catch (IOException) { }
            finally { pipe.Disconnect(); }
        }
    }

    internal static JsonObject Current(bool running, Encounter? current, bool anonymize)
    {
        var fight = running && current is { IsActive: true, IsImported: false } ? current : null;
        var players = fight?.Combatants ?? [];
        var aliases = anonymize ? McpLiveProtocol.RosterAliases(players.Select(row => row.Name)) : null;
        var rows = new JsonArray();
        foreach (var row in players.Take(MaximumPlayers))
            rows.Add(new JsonObject
            {
                ["player"] = aliases?[row.Name] ?? row.Name,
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
