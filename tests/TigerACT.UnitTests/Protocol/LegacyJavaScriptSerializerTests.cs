using TigerACT.Protocol;

namespace TigerACT.UnitTests.Protocol;

[Trait("Group", "runtime-compat")]
public sealed class LegacyJavaScriptSerializerTests
{
    private readonly LegacyJavaScriptSerializer serializer = new();

    [Fact]
    public void UntypedActorPreservesLargeIdsAndMixedArrays()
    {
        var value = serializer.Deserialize<object>("""{"actor":{"id":3758096384,"position":[1.25,true,null]}}""");
        var root = Assert.IsType<Dictionary<string, object?>>(value);
        var actor = Assert.IsType<Dictionary<string, object?>>(root["actor"]);
        Assert.Equal(3_758_096_384L, Assert.IsType<long>(actor["id"]));
        Assert.Equal([1.25m, true, null], Assert.IsType<object?[]>(actor["position"]));
    }

    [Fact]
    public void TypedPropertiesRoundTripAcrossCaseDifferences()
    {
        var value = serializer.Deserialize<Payload>("""{"name":"compat","count":17}""");
        Assert.Equal(new Payload("compat", 17), value);
        Assert.Equal(value, serializer.Deserialize<Payload>(serializer.Serialize(value)));
    }

    private sealed record Payload(string Name, int Count);
}
