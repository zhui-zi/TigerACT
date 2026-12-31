using Dalamud.Bindings.ImGui;
using TigerACT.Fflogs;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private string? estimateClientId;
    private string? estimateClientSecret;

    private void DrawFflogsEstimateSettings()
    {
        using var card = BeginCard("meter-fflogs", "FF Logs 估算", "战斗满 15 秒后按同职业 DPS 估算");
        if (!card.Open) return;

        var settings = configuration.Fflogs;
        Check("启用估算", settings.Enabled, SetFflogsEstimatesEnabled);
        if (!settings.Enabled)
        {
            estimateClientId = estimateClientSecret = null;
            return;
        }

        Check("按 rDPS 估算（关闭时使用 DPS）", settings.RankingMetric == "rdps",
            enabled => { settings.RankingMetric = enabled ? "rdps" : "dps"; meterService.Invalidate(); });
        Note("使用 FF Logs API 客户端凭据，与日志上传账号独立。凭据保存在本机插件配置中。");
        estimateClientId ??= settings.ClientId ?? "";
        estimateClientSecret ??= settings.ClientSecret ?? "";
        if (BeginGrid("##estimate-credentials", 2, 20f))
        {
            const ImGuiInputTextFlags mask = ImGuiInputTextFlags.Password | ImGuiInputTextFlags.AutoSelectAll;
            ImGui.TableNextColumn();
            FieldLabel("Client ID", 20f);
            ImGui.InputText("##estimate-id", ref estimateClientId, 256, mask);
            ImGui.TableNextColumn();
            FieldLabel("Client Secret", 20f);
            ImGui.InputText("##estimate-secret", ref estimateClientSecret, 256, mask);
            ImGui.EndTable();
        }

        var id = estimateClientId.Trim();
        var secret = estimateClientSecret.Trim();
        var edited = id != settings.ClientId || secret != settings.ClientSecret;
        var clear = edited && id.Length == 0 && secret.Length == 0;
        var service = estimates.Value;
        var status = service.Status;
        var busy = service.IsRefreshing;
        var waiting = status.RetryAt > DateTimeOffset.UtcNow;
        var canTest = IsSessionActive() && id.Length != 0 && secret.Length != 0 && (edited || !busy && !waiting);
        var action = clear ? "清空凭据" : edited ? "保存并验证" : "验证并刷新";
        if (PrimaryButton(action, clear || canTest))
        {
            if (edited)
            {
                // Publish both fields together so workers never see a partially edited pair.
                var next = settings.Snapshot();
                next.ClientId = id;
                next.ClientSecret = secret;
                configuration.Fflogs = next;
                estimateClientId = estimateClientSecret = null;
                SaveConfiguration();
            }
            service.NotifyCredentialsChanged();
            if (!clear)
            {
                var current = stateStore.GetSnapshot().Current;
                var live = current is { IsActive: true, IsImported: false } && service.ActiveEncounter is { } active &&
                    (current.TerritoryId is null || current.TerritoryId == active.TerritoryId);
                service.RequestRefresh(live ? current : null);
            }
        }

        ImGui.SameLine(0, 8f * UiScale);
        if (busy) DrawBadge("正在刷新…", UiTheme.Accent);
        else if (edited) DrawBadge("尚未保存", UiTheme.Warning);
        else if (status.FailureKind is not null) DrawBadge("刷新失败", UiTheme.Warning);
        else if (id.Length == 0 || secret.Length == 0) DrawBadge("仅本地缓存", UiTheme.TextMuted);
        else if (service.IsAuthenticated) DrawBadge("验证成功", UiTheme.Success);
        else DrawBadge("待验证", UiTheme.TextMuted);

        if (status.FailureKind is { } failure)
        {
            var reason = failure switch
            {
                FflogsFailureKind.CredentialsRejected => "Client ID 或 Client Secret 有误",
                FflogsFailureKind.AccessDenied => "FF Logs 拒绝访问",
                FflogsFailureKind.RateLimited => "请求过于频繁",
                FflogsFailureKind.ServerError => "FF Logs 服务暂时不可用",
                FflogsFailureKind.Timeout => "请求超时",
                FflogsFailureKind.Network => "无法连接 FF Logs",
                _ => "未获取到有效的排名数据",
            };
            var retry = waiting ? $"可在 {status.RetryAt!.Value.ToLocalTime():MM-dd HH:mm:ss} 后重试" :
                status.State == FflogsEstimateState.RequestsPaused ? "自动请求已暂停，请检查凭据后重新验证" : "可重新验证";
            Note($"{reason}，{retry}。", UiTheme.Warning);
        }

        var reference = service.ReferenceSnapshot;
        var region = (reference.Region == "CN" ? "国服" : "国际服") +
            (reference.Partition is { } partition ? $" · 分区 {partition}" : " · 最新分区");
        var encounter = service.ActiveEncounter is { } fight ? fight.EncounterName : "当前区域不支持估算";
        Note($"{region} · {reference.Metric} · {encounter}");
        Note(reference.LatestDataUpdatedAt is { } updated
            ? $"已缓存 {reference.CurveCount} 份职业排名 · 最近更新 {updated.ToLocalTime():yyyy-MM-dd HH:mm}"
            : "当前区服暂无职业排名缓存。");
    }
}
