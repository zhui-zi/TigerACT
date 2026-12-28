using TigerACT.Host;

internal sealed partial class HostScenarios
{
    async Task AddFieldInstanceFixtureAsync()
    {
        const string triggers = """
            <Trigger Enabled="true" Id="c539ea4e-73b1-4121-843c-4c6772cdbf40" Name="Field" RegularExpression="^.{15}\S+ 1001:" Sequential="True"><Actions>
              <Action OrderNumber="1" ActionType="ExecuteScript" ExecScriptExpression="ContentReplyManagerPtr GetServerId GetInstanceId" />
              <Action OrderNumber="2" ActionType="DictVariable" Asynchronous="False" DictVariableOp="Set" DictVariableName="Field_ID" DictVariableKey="field" DictVariableValue="${?d:1252=7a,1346=7b[${_ffxivzoneid}]}" />
              <Action OrderNumber="3" ActionType="DictVariable" Asynchronous="False" DictVariableOp="Set" DictVariableName="Field_ID" DictVariableKey="server" DictVariableValue="${sfunc:GetServerId()}" />
              <Action OrderNumber="4" ActionType="DictVariable" Asynchronous="False" DictVariableOp="Set" DictVariableName="Field_ID" DictVariableKey="instance" DictVariableValue="${sfunc:GetInstanceId()}" />
              <Action OrderNumber="5" ActionType="DictVariable" Asynchronous="False" DictVariableOp="Set" DictVariableName="Field_ID" DictVariableKey="key" DictVariableValue="${!d:Field_ID.joinvalues(:, field, server, instance)}" />
              <Action OrderNumber="6" ActionType="LogMessage" Asynchronous="False" LogMessageText="Field_ID:${!d:Field_ID[key]}" LogProcess="True" LogProcessACT="True" />
            </Actions></Trigger>
            <Trigger Enabled="true" Id="c38601e1-a2a9-4b91-89de-75b9548bc560" Name="Observe field" RegularExpression="^Field_ID:(?&lt;key&gt;.+)$"><Actions>
              <Action OrderNumber="1" ActionType="UseTTS" UseTTSTextExpression="ACTCOMPAT_FIELD_${key}" />
            </Actions></Trigger>
            """;
        var adapted = HostPluginBridge.PatchTriggernometryExportXml(triggers);
        Assert(!adapted.Contains("ExecuteScript") && HostPluginBridge.PatchTriggernometryExportXml(adapted) == adapted,
            "The field trigger was not converted exactly once.");
        var custom = triggers.Replace("${sfunc:GetServerId()}", "15", StringComparison.Ordinal);
        Assert(HostPluginBridge.PatchTriggernometryExportXml(custom) == custom, "A customized field rule changed.");
        var path = Path.Combine(configRoot!, "Config", "Triggernometry.config.xml");
        var configuration = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, configuration.Insert(
            configuration.IndexOf("</Triggers>", StringComparison.Ordinal), adapted));
    }
}
