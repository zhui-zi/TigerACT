using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Network;
using TigerACT.Host;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class FieldInstanceTests
{
    [Fact]
    public void OnlyACompleteFieldEntryCanSupplyTheServerAndInstance()
    {
        var message = new byte[32 + 136];
        var header = new ServerIpcSegmentHeader { OpCode = 0xCA };
        var zone = new ZoneInitPacket { TerritoryTypeId = 1346, ServerId = 42, Instance = 0 };
        MemoryMarshal.Write(message.AsSpan(16), in header);
        MemoryMarshal.Write(message.AsSpan(32), in zone);
        Assert.True(FieldInstanceReader.Read(message) is { TerritoryId: 1346, ServerId: 42, Instance: 0 });
        Assert.Null(FieldInstanceReader.Read(message.AsSpan(0, message.Length - 1)));
        Assert.Null(FieldInstanceReader.Read([]));
        zone.TerritoryTypeId = 1;
        MemoryMarshal.Write(message.AsSpan(32), in zone);
        Assert.Null(FieldInstanceReader.Read(message));
        zone.TerritoryTypeId = 1252;
        zone.ServerId = 0;
        MemoryMarshal.Write(message.AsSpan(32), in zone);
        Assert.Null(FieldInstanceReader.Read(message));
        zone.ServerId = 35;
        zone.Instance = 2;
        MemoryMarshal.Write(message.AsSpan(32), in zone);
        Assert.True(FieldInstanceReader.Read(message) is { TerritoryId: 1252, ServerId: 35, Instance: 2 });
        header.OpCode++;
        MemoryMarshal.Write(message.AsSpan(16), in header);
        Assert.Null(FieldInstanceReader.Read(message));
    }

    [Fact]
    public void FieldAndZonePairOnceInEitherOrderAndCannotCrossTransitions()
    {
        var tracker = new FieldInstanceTracker();
        var at = DateTimeOffset.UnixEpoch;
        var zone = new HostZoneEvent(1346, "Field", at);
        var field = new HostFieldInstance(1346, 42, 1, at);
        Assert.Null(tracker.Observe(field));
        Assert.Equal(field, tracker.Enter(zone));
        Assert.Null(tracker.Enter(zone));
        Assert.Equal(zone, tracker.Observe(field));
        Assert.Null(tracker.Observe(field));
        Assert.Null(tracker.Enter(zone with { TerritoryId = 1 }));
        Assert.Null(tracker.Enter(zone));
        Assert.Null(tracker.Observe(field with { TerritoryId = 1252 }));
        Assert.Null(tracker.Enter(zone));
        Assert.Null(tracker.Observe(field with { ServerId = 0 }));
        Assert.Null(tracker.Observe(field with { Timestamp = at.AddMinutes(1) }));
        Assert.Null(tracker.Enter(zone));
    }
}
