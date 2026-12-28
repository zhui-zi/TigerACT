using System.Text.Json.Nodes;

namespace TigerACT.UI;

internal sealed record McpSetup(string Executable, string Profile, string? LogDirectory)
{
    private string[] Arguments => string.IsNullOrWhiteSpace(LogDirectory)
        ? ["--profile", Profile]
        : ["--profile", Profile, "--log-directory", LogDirectory];

    public string CodexCommand()
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        return "codex mcp add tigeract -- " + string.Join(" ", Arguments.Prepend(Executable).Select(Quote));
    }

    public string AntigravityJson()
    {
        var args = new JsonArray();
        foreach (var value in Arguments) args.Add(value);
        var server = new JsonObject { ["command"] = Executable, ["args"] = args };
        return new JsonObject { ["mcpServers"] = new JsonObject { ["tigeract"] = server } }.ToJsonString();
    }
}
