using TigerACT.ActRuntime;
using TigerACT.Plugin;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "policy")]
public sealed class ExtensionCapabilityTests
{
    private const string Id = "triggernometry";

    [Theory]
    [InlineData(ActCapability.TextToSpeech, true)]
    [InlineData(ActCapability.HighRiskScript, false)]
    [InlineData(ActCapability.LaunchExternalProcess, false)]
    public void OnlyNonDefaultPreferencesAreStored(ActCapability capability, bool enabled)
    {
        var config = new PluginConfiguration();
        config.BundledPluginDisclosureKeys[Id] = "fixture";
        Assert.Equal(enabled, config.IsActCapabilityAllowed(Id, capability));

        config.SetActCapability(Id, capability, !enabled);
        config.Normalize();
        Assert.Equal(!enabled, config.IsActCapabilityAllowed(Id, capability));
        Assert.Equal(!enabled, config.ActPluginPermissions[Id][capability]);

        config.SetActCapability(Id, capability, enabled);
        Assert.Empty(config.ActPluginPermissions);
        Assert.Equal(enabled, config.IsActCapabilityAllowed(Id, capability));
    }

    [Fact]
    public void ActivationRequiresConsentAndAnEnabledPlugin()
    {
        var config = new PluginConfiguration();
        Assert.False(config.IsActCapabilityAllowed(Id, ActCapability.TextToSpeech));
        config.BundledPluginDisclosureKeys[Id] = "fixture";
        Assert.True(config.IsActCapabilityAllowed(Id, ActCapability.TextToSpeech));
        config.DisabledActPluginIds.Add(Id);
        Assert.False(config.IsActCapabilityAllowed(Id, ActCapability.TextToSpeech));
    }
}
