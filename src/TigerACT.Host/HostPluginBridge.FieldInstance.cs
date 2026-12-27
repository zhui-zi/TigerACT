using System.Xml;
using System.Xml.Linq;
using TigerACT.Protocol;

namespace TigerACT.Host;

public static partial class HostPluginBridge
{
    internal static void PublishTriggernometryFieldInstance(HostFieldInstance field, string zoneName)
    {
        if (TriggernometryZoneListener() is not { } plugin) return;
        try
        {
            var line = FormattableString.Invariant(
                $"[{field.Timestamp.LocalDateTime:HH:mm:ss.fff}] TigerACT.Field:{field.TerritoryId}:{field.ServerId}:{field.Instance}");
            ProcessTriggernometryLog(plugin, false, line, zoneName);
        }
        catch (Exception ex)
        {
            ReportException("triggernometry", "Field instance event", ex);
        }
    }

    private static string PatchFieldInstanceTrigger(string segment)
    {
        if (!segment.Contains("ContentReplyManagerPtr", StringComparison.Ordinal)) return segment;
        XElement trigger;
        try { trigger = XElement.Parse(segment, LoadOptions.PreserveWhitespace); }
        catch (XmlException) { return segment; }

        // Preserve the pack's field mapping, dictionary, zone filters and downstream actions.
        var actions = trigger.Element("Actions")?.Elements("Action").ToArray();
        if ((string?)trigger.Attribute("RegularExpression") != @"^.{15}\S+ 1001:" ||
            actions is not { Length: 6 } ||
            (string?)actions[0].Attribute("ActionType") != "ExecuteScript" ||
            (string?)actions[0].Attribute("ExecScriptExpression") is not { } script ||
            !script.Contains("ContentReplyManagerPtr", StringComparison.Ordinal) ||
            !script.Contains("GetServerId", StringComparison.Ordinal) ||
            !script.Contains("GetInstanceId", StringComparison.Ordinal) ||
            !IsFieldValue(actions[1], "field", out var field) ||
            !field.Value.Contains("${_ffxivzoneid}", StringComparison.Ordinal) ||
            !IsFieldValue(actions[2], "server", out var server) || server.Value != "${sfunc:GetServerId()}" ||
            !IsFieldValue(actions[3], "instance", out var instance) || instance.Value != "${sfunc:GetInstanceId()}" ||
            (string?)actions[4].Attribute("DictVariableKey") != "key" ||
            (string?)actions[5].Attribute("LogMessageText") != "Field_ID:${!d:Field_ID[key]}")
            return segment;

        trigger.SetAttributeValue("RegularExpression",
            @"^(?:\[\d{2}:\d{2}:\d{2}\.\d{3}\] )?TigerACT\.Field:(?<fieldZone>\d+):(?<fieldServer>[1-9]\d*):(?<fieldInstance>\d+)$");
        actions[0].Remove();
        field.Value = field.Value.Replace("${_ffxivzoneid}", "${fieldZone}", StringComparison.Ordinal);
        server.Value = "${fieldServer}";
        instance.Value = "${fieldInstance}";
        return trigger.ToString(SaveOptions.DisableFormatting);

        static bool IsFieldValue(XElement action, string key, out XAttribute value)
        {
            value = action.Attribute("DictVariableValue")!;
            return value is not null && (string?)action.Attribute("ActionType") == "DictVariable" &&
                   (string?)action.Attribute("DictVariableName") == "Field_ID" &&
                   (string?)action.Attribute("DictVariableKey") == key;
        }
    }
}
