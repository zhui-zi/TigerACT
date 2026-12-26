using TigerACT.ActRuntime;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private string ResolveActiveCombatLogDirectory()
        => parserEngine.ActiveLogDirectory ?? ResolveCombatLogDirectory();

    private string ResolveCombatLogDirectory()
        => string.IsNullOrWhiteSpace(configuration.LogDirectory)
            ? paths.CombatLogDirectory
            : configuration.LogDirectory;

    private async Task StartFflogsUploadStartupAsync(CancellationToken token)
    {
        var settings = configuration.Fflogs;
        if (!IsSessionActive() || !settings.UploadAutoLogin || string.IsNullOrWhiteSpace(settings.UploadEmail))
            return;
        var password = Uploads.LoadSavedPassword();
        if (string.IsNullOrEmpty(password)) return;

        var chinese = configuration.UseChineseUploadSite;
        await Uploads.LoginAsync(settings.UploadEmail, password, chinese, token).ConfigureAwait(false);
        if (!settings.UploadAutoStartLive || !IsSessionActive() || !actRuntime.CaptureStatus.IsRankingSafe)
            return;

        await Uploads.StartLiveAsync(
            ResolveActiveCombatLogDirectory(), settings.CreateUploadOptions(chinese), token).ConfigureAwait(false);
        if (!IsSessionActive() || !actRuntime.CaptureStatus.IsRankingSafe)
            await Uploads.StopLiveAsync().ConfigureAwait(false);
    }

    private void OnParserCaptureStatusChanged(ParserCaptureStatus status)
    {
        if (status is { ActiveBackend: not ParserCaptureBackend.Inactive, IsRankingSafe: false })
        {
            if (LiveUpload)
            {
                logger.Warning(
                    $"Stopping active FFLogs live upload because parser switched to non-opcode capture backend '{status.ActiveBackend}'.");
                StartBackgroundOperation(StopLiveUploadForNonOpcodeCaptureAsync);
            }

            if (status.DeucalionLoaded)
                ShowMessage("检测到外部 ACT 的 Deucalion，已使用备用采集，日志不可上传 FF Logs。", true);
            else if (!string.Equals(status.GameVersion, configuration.LastDay0HookNoticeGameVersion, StringComparison.Ordinal))
            {
                configuration.LastDay0HookNoticeGameVersion = status.GameVersion;
                ShowMessage("当前使用备用解析，日志不可上传 FF Logs。", true);
            }
        }
    }

    private async Task StopLiveUploadForNonOpcodeCaptureAsync()
    {
        try
        {
            await Uploads.StopLiveAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Warning($"Failed to stop FFLogs live upload after switching to non-opcode capture: {ex.Message}");
        }
    }

}
