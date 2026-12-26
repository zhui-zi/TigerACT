using System.Numerics;
using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Protocol;

[Trait("Group", "runtime-compat")]
public sealed class PostNamazuPayloadTests
{
    [Fact]
    public void HexadecimalActorIdSelectsLocalClearMarker()
    {
        var mark = PostNamazuSemanticActions.ParseMark("""{"ActorID":0xE0000000,"MarkType":"attack8","LocalOnly":true}""");
        Assert.Equal(new PostNamazuMarkAction(PostNamazuSemanticActions.ClearActorId, null, 16, true), mark);
    }

    [Fact]
    public void ActorNameUsesPublicCircleMarker()
    {
        var mark = PostNamazuSemanticActions.ParseMark("""{"Name":"Actor Name","MarkType":"circle"}""");
        Assert.Equal(new PostNamazuMarkAction(null, "Actor Name", 11, false), mark);
    }

    [Theory]
    [InlineData("clear", "ClearLocal", false, false)]
    [InlineData("reset", "Reset", false, false)]
    [InlineData("public", "Publicize", true, true)]
    [InlineData("save", "Save", true, false)]
    [InlineData("load", "Load", true, false)]
    [InlineData("restore", "Load", true, false)]
    public void CommandsRespectMemoryAndCombatGuards(string command, string operation, bool native, bool shared)
    {
        var request = PostNamazuSemanticActions.ParseWaymarks(command);
        Assert.Equal(operation, request.Operation.ToString());
        Assert.Equal(native, NativePostNamazuBridge.RequiresNativeGameMemory(request));
        Assert.Equal(shared, NativePostNamazuBridge.IsPublicWaymarkOperation(request));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyingPositionsPreservesActiveFlagsAndScope(bool local)
    {
        var request = PostNamazuSemanticActions.ParseWaymarks(
            $$$"""{"LocalOnly":{{{local.ToString().ToLowerInvariant()}}},"A":{"X":1.25,"Y":2.5,"Z":-3.75,"Active":true},"B":{}}""");
        Assert.Equal(PostNamazuWaymarkOperation.Apply, request.Operation);
        Assert.Equal(local, request.LocalOnly);
        Assert.Equal(!local, NativePostNamazuBridge.RequiresNativeGameMemory(request));
        Assert.Equal(!local, NativePostNamazuBridge.IsPublicWaymarkOperation(request));
        Assert.Collection(request.Updates,
            a => Assert.Equal(new PostNamazuWaymarkUpdate(0, true, new Vector3(1.25f, 2.5f, -3.75f)), a),
            b => Assert.Equal(new PostNamazuWaymarkUpdate(1, false, Vector3.Zero), b));
    }

    [Fact]
    public void PresetExpandsTheEightMarkerSlots()
    {
        var preset = PostNamazuSemanticActions.ParsePreset(
            """{"Name":"Slot 30","MapID":777,"A":{"X":1.25,"Y":2.5,"Z":-3.75,"Active":true}}""");
        Assert.Equal(30, preset.Slot);
        Assert.Equal((ushort)777, preset.MapId);
        Assert.Equal(8, preset.Markers.Count);
        Assert.True(preset.Markers[0].Active);
        Assert.Equal(-3.75f, preset.Markers[0].Position.Z);
        Assert.False(preset.Markers[1].Active);
    }

    [Fact]
    public void NumericKeyCodeIsDecimal() => Assert.Equal(65, PostNamazuSemanticActions.ParseKeyCode("65"));
}
