using System.Text.Json;
using TigerACT.UI;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "profile")]
public sealed class McpSetupTests
{
    private const string Executable = @"C:\游戏工具\Alice's Plugins\mcp\TigerACT.Mcp.exe";
    private const string Profile = @"C:\玩家资料\O'Brien\TigerACT";
    private const string Command = @"codex mcp add tigeract -- 'C:\游戏工具\Alice''s Plugins\mcp\TigerACT.Mcp.exe' '--profile' 'C:\玩家资料\O''Brien\TigerACT'";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public void DefaultLogDirectoryUsesOnlyTheProfile(string? directory)
    {
        var setup = new McpSetup(Executable, Profile, directory);

        Assert.Equal(Command, setup.CodexCommand());
        AssertAntigravity(setup, "--profile", Profile);
    }

    [Fact]
    public void CustomLogDirectoryIsQuotedForPowerShellAndPreservedInJson()
    {
        const string directory = @"D:\战斗日志\Alice's $Logs\";
        var setup = new McpSetup(Executable, Profile, directory);

        Assert.Equal(Command + @" '--log-directory' 'D:\战斗日志\Alice''s $Logs\'", setup.CodexCommand());
        AssertAntigravity(setup, "--profile", Profile, "--log-directory", directory);
    }

    private static void AssertAntigravity(McpSetup setup, params string[] args)
    {
        using var document = JsonDocument.Parse(setup.AntigravityJson());
        var expected = JsonSerializer.SerializeToElement(new
        {
            mcpServers = new { tigeract = new { command = Executable, args } },
        });
        Assert.True(JsonElement.DeepEquals(expected, document.RootElement));
    }
}
