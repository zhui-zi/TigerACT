using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace TigerACT.Mcp;

internal static class ToolCatalog
{
    private static readonly object Territory = new { type = "integer", minimum = 1, maximum = uint.MaxValue };
    private static readonly object Offset = new { type = "integer", minimum = 0, maximum = int.MaxValue, @default = 0 };
    private static readonly object Encounter = new { type = "string", format = "uuid", description = "list_encounters 返回的单次战斗 ID" };
    private static readonly object Time = new { type = "string", format = "date-time", maxLength = 40, description = "带时区的 ISO 8601 时间" };
    private static object Filter(string description) => new { type = "string", minLength = 1, maxLength = 128, description };
    private static object Limit(int count, int maximum = 100) => new { type = "integer", minimum = 1, maximum, @default = count };
    private static readonly object ListPage = new { territory_id = Territory, offset = Offset, limit = Limit(10) };
    private static readonly object DetailPage = new
    {
        encounter_id = Encounter, player = Filter("self 或 get_encounter 返回的 player，精确匹配"),
        offset = Offset, limit = Limit(20),
    };

    internal static readonly Tool[] Tools =
    [
        Create("get_status", "查询本机插件连接、解析、记录、扩展状态及离线数据可用性。", new { }),
        Create("get_current_encounter", "查询当前实时战斗和队员统计。离线时请改用 list_encounters。", new { }),
        Create("list_encounters", "按开始时间倒序查询已保存的战斗。副本中每次尝试单独列出。", new
        {
            territory_id = Territory, offset = Offset, limit = Limit(10), query = Filter("区域名或首领名片段"),
            filter = new { type = "string", @enum = new[] { "all", "duty", "open_world" }, @default = "all" },
        }),
        Create("get_encounter", "查询一次战斗的概况、职业、输出、治疗、承伤和死亡统计。", new { encounter_id = Encounter }, "encounter_id"),
        Create("get_death_recap", "查询死亡记录及倒地前的伤害与治疗。较早的战斗可能只保留汇总。", DetailPage, "encounter_id"),
        Create("get_action_summary", "按角色查询技能次数、伤害和治疗统计。较早的战斗可能只保留汇总。", DetailPage, "encounter_id"),
        Create("get_progression", "按时间倒序查询副本开荒进度、阶段、首人倒地时间和附近读条。读条仅供参考。", ListPage),
        Create("get_fight_timeline", "按开战后秒数列出首领读条、机制和倒地。缺少日志时仅列出已保存的倒地。", new
        {
            encounter_id = Encounter, include_statuses = new { type = "boolean", @default = false },
            offset = Offset, limit = Limit(100, 200),
        }, "encounter_id"),
        Create("get_mitigation_coverage", "按首领技能汇总一秒内的承伤和减伤覆盖。缺少日志时仅分析死亡回顾。", new
        {
            encounter_id = Encounter, action = Filter("技能名片段"), limit = Limit(50),
            min_damage = new { type = "integer", minimum = 0, maximum = int.MaxValue },
        }, "encounter_id"),
        Create("get_raid_buff_alignment", "按分钟分组比较团辅起始时间、相对首次施放的周期偏移和覆盖人数。", new
        {
            encounter_id = Encounter, limit = Limit(50),
        }, "encounter_id"),
        Create("query_log", "查询至多一小时内的战斗事件，按时间倒序。可按角色和技能筛选，原始效果量不等于有效伤害。", new
        {
            start_time = Time, end_time = Time, player = Filter("来源或目标的 player，精确匹配，可用 self（需有 02 记录）"),
            action = Filter("技能名片段"), limit = Limit(50, 200),
            kinds = new { type = "string", minLength = 1, maxLength = 256,
                description = "事件类型，英文逗号分隔 " + string.Join(",", LogQuery.Kinds) },
        }, "start_time", "end_time"),
    ];

    private static Tool Create(string name, string description, object properties, params string[] required) => new()
    {
        Name = name,
        Description = description,
        Annotations = new ToolAnnotations { ReadOnlyHint = true, DestructiveHint = false, OpenWorldHint = false },
        InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false }),
    };

    internal static bool Validate(string name, JsonElement args)
    {
        var tool = Array.Find(Tools, item => item.Name == name);
        if (tool is null || args.ValueKind != JsonValueKind.Object) return false;
        var schema = tool.InputSchema;
        foreach (var field in schema.GetProperty("required").EnumerateArray())
            if (!args.TryGetProperty(field.GetString()!, out _)) return false;
        var properties = schema.GetProperty("properties");
        foreach (var property in args.EnumerateObject())
        {
            var key = property.Name;
            var value = property.Value;
            if (!properties.TryGetProperty(key, out var field)) return false;
            if (field.GetProperty("type").GetString() == "boolean")
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            }
            else if (field.GetProperty("type").GetString() == "integer")
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) ||
                    number < field.GetProperty("minimum").GetInt64() || number > field.GetProperty("maximum").GetInt64())
                    return false;
            }
            else if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) ||
                     (field.TryGetProperty("maxLength", out var max) && value.GetString()!.Length > max.GetInt32()) ||
                     (key == "kinds" && LogQuery.ParseKinds(value).Any(kind => !LogQuery.Kinds.Contains(kind))) ||
                     (field.TryGetProperty("enum", out var choices) &&
                         !choices.EnumerateArray().Any(choice => choice.ValueEquals(value.GetString()))) ||
                     (key == "encounter_id" && (!value.TryGetGuid(out var id) || id == Guid.Empty)))
                return false;
        }
        return true;
    }
}
