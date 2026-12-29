using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Statistics;

[Trait("Group", "stats")]
public sealed class LimitBreakDamageTests
{
    [Theory]
    [InlineData(41498, "南天十字", false)]
    [InlineData(123, "", true)]
    [InlineData(0, "南天十字", true)]
    [InlineData(0, "", false)]
    public void LocalizedNamesOnlyIdentifyActionsWithoutIds(int id, string action, bool expected)
    {
        HashSet<uint> ids = [123];
        HashSet<string> names = ["南天十字"];
        Assert.Equal(expected, SelfHostedActRuntime.MatchesLimitBreak((uint)id, action, ids, names));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAnActiveLedgerWithActionMetadataCanOverrideAct(bool hasMetadata)
    {
        var player = new ActPlayerIdentity("Player", "", "SAM", true, false) { EntityId = 0x10000001 };
        var ledger = new EffectiveDamageLedger(isLimitBreakAction: hasMetadata ? (id, _) => id == 0xAB : null);
        Assert.False(ledger.TryResolveLimitBreakDamage(out _));
        ledger.StartEncounter([player]);
        Assert.Equal(hasMetadata, ledger.TryResolveLimitBreakDamage(out var before));
        Assert.Equal(0, before);

        var fields = Enumerable.Repeat(string.Empty, 46).ToArray();
        "21|time|10000001|Player|AB|Limit Break|40000010|Boss|03|00640000".Split('|').CopyTo(fields, 0);
        fields[24] = "1000";
        fields[44] = "1234";
        var timestamp = DateTimeOffset.UnixEpoch;
        ledger.Observe(new ParsedLogLine(timestamp, fields));
        Assert.True(ledger.ObserveRawLine(timestamp, "37|time|40000010|Boss|1234|900"));
        Assert.Equal(hasMetadata, ledger.TryResolveLimitBreakDamage(out var damage));
        Assert.Equal(hasMetadata ? 100 : 0, damage);
        Assert.True(ledger.TryResolveDamage(player, out var personal));
        Assert.Equal(hasMetadata ? 0 : 100, personal);

        ledger.FinishEncounter();
        Assert.False(ledger.TryResolveLimitBreakDamage(out _));
        ledger.StartEncounter([player]);
        Assert.Equal(hasMetadata, ledger.TryResolveLimitBreakDamage(out var next));
        Assert.Equal(0, next);
    }
}
