using Dalamud.Plugin.Services;

namespace TigerACT.Infrastructure.Logging;

public sealed class PluginLogger(IPluginLog log)
{
    public void Debug(string message, bool enabled)
    {
        if (enabled) log.Debug(message);
    }

    public void Information(string message) => log.Information(message);
    public void Warning(string message) => log.Warning(message);
    public void Error(Exception exception, string message) => log.Error(exception, message);
}
