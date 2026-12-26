using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using TigerACT.Protocol;

namespace TigerACT.Mcp;

internal sealed class QueryService(QuerySettings settings)
{
    private static readonly JsonSerializerOptions Output = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SemaphoreSlim readers = new(2);
    private readonly HistoryQueries history = new(settings.Profile);
    private readonly LogQuery logs = new(settings.LogDirectory);

    public async ValueTask<CallToolResult> CallAsync(CallToolRequestParams? request, CancellationToken token)
    {
        if (request?.Name is not { } tool) return Error("缺少查询名称。");
        var args = request.Arguments is null ? JsonSerializer.SerializeToElement(new { }) :
            JsonSerializer.SerializeToElement(request.Arguments);
        if (!ToolCatalog.Validate(tool, args)) return Error("未知查询或参数无效，请检查工具定义。");

        await readers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            object result;
            if (tool is "get_status" or "get_current_encounter")
                result = await LiveAsync(tool, token).ConfigureAwait(false);
            else if (tool == "query_log")
                result = await Task.Run(() => logs.Query(args, settings.Anonymize, token), token).ConfigureAwait(false);
            else
            {
                settings.HistoryPath(tool == "get_progression");
                result = await history.QueryAsync(tool, args, settings.Anonymize, token).ConfigureAwait(false);
            }
            var body = JsonSerializer.SerializeToUtf8Bytes(result, Output);
            if (body.Length > 256 * 1024) return Error("结果过大，请减小 limit 或缩小筛选范围。");
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = System.Text.Encoding.UTF8.GetString(body) }],
                StructuredContent = JsonSerializer.Deserialize<JsonElement>(body),
                IsError = false,
            };
        }
        catch (ArgumentException)
        {
            return Error(tool == "query_log" ? "请使用带时区的起止时间，范围不超过一小时。" :
                "未找到匹配记录或筛选条件无效，请重新查询战斗列表。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Filesystem and parser exceptions may contain paths or raw player data.
            return Error("无法读取本机战斗数据，请检查文件权限与数据格式。");
        }
        finally { readers.Release(); }
    }

    private async Task<JsonObject> LiveAsync(string tool, CancellationToken token)
    {
        var result = await McpLiveProtocol.QueryAsync(settings.Profile, tool, settings.Anonymize, token).ConfigureAwait(false);
        var data = result?.Deserialize<JsonObject>() ?? new JsonObject { ["source"] = "offline" };
        data["live_connected"] = result.HasValue;
        data["anonymized"] = settings.Anonymize;
        if (tool == "get_status")
        {
            QuerySettings.CheckDirectory(new DirectoryInfo(settings.LogDirectory));
            data["history_available"] = File.Exists(settings.HistoryPath(false));
            data["progression_available"] = File.Exists(settings.HistoryPath(true));
            data["log_directory_available"] = Directory.Exists(settings.LogDirectory);
        }
        return data;
    }

    private static CallToolResult Error(string message) => new()
    {
        Content = [new TextContentBlock { Text = message }],
        IsError = true,
    };
}
