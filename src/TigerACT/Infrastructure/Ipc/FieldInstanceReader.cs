using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Network;
using TigerACT.Protocol;

namespace TigerACT.Infrastructure.Ipc;

internal static class FieldInstanceReader
{
    internal static HostFieldInstance? Read(ReadOnlySpan<byte> message)
    {
        // ACT prefixes the server IPC segment with its 16-byte message envelope.
        const int prefix = 16;
        var payload = prefix + Unsafe.SizeOf<ServerIpcSegmentHeader>();
        if (message.Length != payload + Unsafe.SizeOf<ZoneInitPacket>() ||
            MemoryMarshal.Read<ServerIpcSegmentHeader>(message[prefix..]).OpCode != HostFieldInstance.InitZoneOpcode)
            return null;

        var zone = MemoryMarshal.Read<ZoneInitPacket>(message[payload..]);
        return zone.ServerId != 0 && HostFieldInstance.IsField(zone.TerritoryTypeId)
            ? new(zone.TerritoryTypeId, zone.ServerId, zone.Instance, DateTimeOffset.UtcNow)
            : null;
    }
}
