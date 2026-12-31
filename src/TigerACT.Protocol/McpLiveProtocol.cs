using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace TigerACT.Protocol;

// One request byte per connection. The response is a length-prefixed UTF-8 JSON object.
public static class McpLiveProtocol
{
    public const int ServerInstances = 4;
    public const byte Status = 1;
    public const byte AnonymousEncounter = 2;
    public const byte NamedEncounter = 3;
    public const int MaximumResponseBytes = 128 * 1024;

    public static string PipeName(string profileDirectory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileDirectory)).ToUpperInvariant();
        return "TigerACT.Mcp.v1." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 16));
    }

    private static string BareName(string name)
    {
        var separator = name.IndexOf('@');
        return (separator > 0 ? name[..separator] : name).Trim();
    }

    private static string HashName(string name)
        => "Player-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 5));

    public static string Alias(string name) => HashName(BareName(name));

    // Network events use bare names. Keep namesakes distinct when the roster supplies worlds.
    public static Dictionary<string, string> RosterAliases(IEnumerable<string> names)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in names.Distinct(StringComparer.OrdinalIgnoreCase).GroupBy(BareName, StringComparer.OrdinalIgnoreCase))
        {
            var ambiguous = group.Count() > 1;
            foreach (var name in group) aliases.Add(name, HashName(ambiguous ? name : group.Key));
        }
        return aliases;
    }

    public static async Task<JsonElement?> QueryAsync(
        string profileDirectory, string tool, bool anonymize = true, CancellationToken cancellationToken = default)
    {
        var request = tool switch
        {
            "get_status" => Status,
            "get_current_encounter" => anonymize ? AnonymousEncounter : NamedEncounter,
            _ => throw new ArgumentException("Unknown live query.", nameof(tool)),
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(profileDirectory), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(400, token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[] { request }, token).ConfigureAwait(false);
            var header = new byte[sizeof(int)];
            await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > MaximumResponseBytes) return null;
            var response = new byte[length];
            await pipe.ReadExactlyAsync(response, token).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<JsonElement>(response);
            return result.ValueKind == JsonValueKind.Object ? result : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}
