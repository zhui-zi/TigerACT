using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.ActRuntime;
using TigerACT.Core.Models;
using TigerACT.Fflogs.Upload;
using TigerACT.Protocol;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private string password = "";
    private int uploading;
    private volatile string? transferError;
    private volatile FflogsUploadResult? report;
    private sealed record PreparedSelection(string Name, IReadOnlyList<FflogsUploadFight> Fights);
    private volatile PreparedSelection? preparedFights;
    private CancellationTokenSource? uploadCancellation;
    private readonly HashSet<int> selectedFights = [];
    private volatile Encounter? singleUpload;
    private static readonly string[] VisibilityNames = ["公开", "私人", "不公开"];

    private void RunUpload(Func<CancellationToken, Task> request)
    {
        if (Interlocked.Exchange(ref uploading, 1) != 0) return;
        transferError = null;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        Volatile.Write(ref uploadCancellation, cancel);
        void Complete()
        {
            Interlocked.Exchange(ref uploadCancellation, null)?.Dispose();
            Volatile.Write(ref uploading, 0);
        }
        var task = StartBackgroundOperation(async () =>
        {
            try { await request(cancel.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                if (!shutdown.IsCancellationRequested) ShowMessage("已取消本次请求");
            }
            catch (Exception ex) when (!shutdown.IsCancellationRequested)
            {
                transferError = ex is FflogsUploadException failure ? failure.Code switch
                {
                    FflogsUploadProtocol.LoginFailed => "登录失败，请核对站点、邮箱和密码。",
                    FflogsUploadProtocol.NoLog => "未找到可上传的 Network 日志。",
                    FflogsUploadProtocol.NoFights => "没有解析到可以上传的战斗。",
                    FflogsUploadProtocol.NoMatch => "原始日志里没有与该场记录匹配的战斗。",
                    FflogsUploadProtocol.UnsupportedCapture => "备用采集或未经验证的日志不能上传。",
                    FflogsUploadProtocol.NotLoggedIn => "请重新登录 FF Logs。",
                    _ => failure.Message,
                } : ex.GetBaseException().Message;
            }
        }, Complete);
        if (task is null) Complete();
    }

    private void SelectForUpload(Encounter encounter)
    {
        if (Volatile.Read(ref uploading) != 0)
        {
            ShowMessage("当前 FF Logs 请求尚未完成。", true);
            return;
        }
        singleUpload = encounter;
        if (preparedFights != null)
            RunUpload(Uploads.DiscardPreparedAsync);
        preparedFights = null;
        selectedFights.Clear();
        OpenPage(Page.Upload);
    }

    private void PrepareUpload(string file)
    {
        var service = Uploads;
        if (Volatile.Read(ref uploading) != 0 || !service.IsLoggedIn || service.IsLiveLogging) return;
        selectedFights.Clear();
        preparedFights = null;
        singleUpload = null;
        RunUpload(async token =>
        {
            var list = await service.PrepareFileAsync(file, token).ConfigureAwait(false);
            if (list.Count == 0) throw new InvalidOperationException("日志中没有可上传的战斗。");
            preparedFights = new(Path.GetFileName(file), list);
        });
    }

    private void DrawUpload()
    {
        var service = Uploads;
        var status = service.Status;
        var current = configuration.Fflogs;
        var working = Volatile.Read(ref uploading) != 0 || Busy;
        var live = status.LiveActive;
        var chinese = status.LoggedIn ? status.ChineseSite : configuration.UseChineseUploadSite;
        var capture = actRuntime.CaptureStatus;
        var allowed = capture.ActiveBackend == ParserCaptureBackend.Inactive || capture.IsRankingSafe;
        var canSelectFile = status.LoggedIn && !working && !live;
        var canSend = allowed && canSelectFile;
        var selected = singleUpload;

        if (!status.LoggedIn)
        {
            if (selected != null)
                Callout($"待上传战斗：{selected.StartTime:MM-dd HH:mm}  ·  {selected.EnemyName}  ({TimeLabel(selected.Duration)})，请先登录账号。", UiTheme.Accent);

            using (var loginCard = BeginCard("upload-login", "登录 FF Logs 账号", $"报告可见性：{VisibilityNames[current.UploadVisibility]}"))
            {
                if (loginCard.Open)
                {
                    ImGui.BeginDisabled(working);
                    Pick("站点", chinese, [(true, "国服 · cn.fflogs.com"), (false, "国际服 · www.fflogs.com")], v =>
                    {
                        if (configuration.UseChineseUploadSite == v) return;
                        configuration.UseChineseUploadSite = v;
                        password = "";
                        current.UploadGuildId = "";
                        ForgetPassword();
                        report = null;
                    }, 20f, labelEm: 4.4f);
                    var email = current.UploadEmail;
                    FieldLabel("邮箱", 20f, labelEm: 4.4f);
                    if (ImGui.InputText("##邮箱", ref email, 200))
                    {
                        current.UploadEmail = email;
                        if (service.HasSavedPassword) ForgetPassword();
                    }
                    FieldLabel("密码", 20f, labelEm: 4.4f);
                    ImGui.InputTextWithHint("##密码", service.HasSavedPassword ? "已保存，留空即可使用" : "输入账号密码",
                        ref password, 256, ImGuiInputTextFlags.Password);

                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Check("记住密码", current.UploadRememberPassword, v =>
                    {
                        current.UploadRememberPassword = v;
                        if (!v) ForgetPassword();
                    });
                    if (current.UploadRememberPassword)
                    {
                        ImGui.SameLine(0, 12f * UiScale);
                        Check("自动登录", current.UploadAutoLogin, v =>
                        {
                            current.UploadAutoLogin = v;
                            if (!v) current.UploadAutoStartLive = false;
                        });
                    }
                    ImGui.Dummy(new Vector2(0, 3f * UiScale));
                    if (PrimaryButton("登录 FF Logs", !string.IsNullOrWhiteSpace(email) &&
                        (!string.IsNullOrEmpty(password) || service.HasSavedPassword)))
                    {
                        var secret = password;
                        password = "";
                        var remember = current.UploadRememberPassword;
                        var account = current.UploadEmail.Trim();
                        RunUpload(async token =>
                        {
                            var credential = string.IsNullOrEmpty(secret) ? service.LoadSavedPassword() : secret;
                            if (string.IsNullOrEmpty(credential)) throw new InvalidOperationException("请输入密码。");
                            await service.LoginAsync(account, credential, chinese, token).ConfigureAwait(false);
                            if (remember) service.SavePassword(credential);
                            SaveConfiguration();
                        });
                    }
                    ImGui.EndDisabled();

                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    Note("勾选「记住密码」后，凭据仅使用当前 Windows 用户的 DPAPI 加密保存于本机。");
                }
            }

            DrawTransferStatus(service, status, chinese);
            return;
        }

        // Logged-in account bar
        using (var accountCard = BeginCard("upload-account", subCard: true))
        {
            if (accountCard.Open)
            {
                DrawBadge(chinese ? "国服" : "国际服", UiTheme.Success);
                ImGui.SameLine(0, 8f * UiScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(status.UserName);
                ImGui.SameLine(0, 12f * UiScale);
                if (ActionButton("退出账号", !live && !working))
                {
                    current.UploadAutoLogin = false;
                    current.UploadAutoStartLive = false;
                    preparedFights = null;
                    selectedFights.Clear();
                    SaveConfiguration();
                    RunUpload(_ => service.LogoutAsync());
                }
                if (service.HasSavedPassword)
                {
                    ImGui.SameLine(0, 6f * UiScale);
                    if (ActionButton("清除已存密码", !working)) { ForgetPassword(); SaveConfiguration(); }
                }
            }
        }

        // Report configuration card
        using (var reportCard = BeginCard("upload-report-opts", "报告设置"))
        {
            if (reportCard.Open)
            {
                ImGui.BeginDisabled(working || live);
                if (BeginGrid("##upload-meta"))
                {
                    ImGui.TableNextColumn();
                    Pick("可见性", current.UploadVisibility, [(1, "私人"), (2, "不公开 · 链接可见"), (0, "公开")],
                        v => current.UploadVisibility = v);
                    var guilds = status.Guilds;
                    if (!string.IsNullOrEmpty(current.UploadGuildId) && !guilds.Any(g => g.Id == current.UploadGuildId))
                        current.UploadGuildId = "";
                    ImGui.TableNextColumn();
                    Pick("上传到", current.UploadGuildId, [("", "个人日志"), .. guilds.Select(g => (g.Id, g.Name))],
                        v => current.UploadGuildId = v);
                    if (!chinese)
                    {
                        ImGui.TableNextColumn();
                        Pick("区域", current.UploadRegion, [(1, "北美"), (2, "欧洲"), (3, "日本"), (6, "大洋洲")],
                            v => current.UploadRegion = v);
                    }
                    ImGui.TableNextColumn();
                    var description = current.UploadDescription;
                    FieldLabel("报告描述", 18f);
                    if (ImGui.InputTextWithHint("##描述", "可选备注", ref description, 255))
                        current.UploadDescription = description;
                    if (ImGui.IsItemDeactivatedAfterEdit()) SaveConfiguration();
                    ImGui.EndTable();
                }
                ImGui.EndDisabled();
            }
        }

        var folder = ResolveActiveCombatLogDirectory();
        var latest = service.LatestLog(folder);
        var options = current.CreateUploadOptions(chinese);
        var prepared = preparedFights;

        // Manual log upload card
        var logSubtitle = prepared != null
            ? $"{prepared.Name} · {prepared.Fights.Count} 场"
            : latest is not null ? $"最新：{latest.Name} ({latest.WrittenAt:MM-dd HH:mm})" : "等待本机 Network 日志";
        using (var logCard = BeginCard("upload-log", "战斗日志上传", logSubtitle))
        {
            if (logCard.Open)
            {
                if (prepared is null && (!allowed || latest?.HasNonOpcodeCapture == true) || !allowed && selected != null)
                    Callout("备用采集或未经验证的记录不能上传至 FF Logs。", UiTheme.Warning);

                if (selected is { EndTime: { } end } && prepared is null)
                {
                    ImGui.AlignTextToFramePadding();
                    ColorLine(UiTheme.Accent, $"指定场次：{selected.StartTime:MM-dd HH:mm}  ·  {selected.EnemyName}  ({TimeLabel(selected.Duration)})");
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    if (PrimaryButton("核对场次", canSend))
                        RunUpload(async token =>
                        {
                            var matches = await service.PrepareEncounterAsync(folder, selected.StartTime, end, token).ConfigureAwait(false);
                            preparedFights = new("匹配结果", matches);
                        });
                    ImGui.SameLine(0, 6f * UiScale);
                    if (ActionButton("改用最新日志", !working)) singleUpload = null;
                }
                else if (prepared is null)
                {
                    var canUseLatest = canSend && latest is { HasNonOpcodeCapture: false };
                    if (PrimaryButton("上传最新日志", canUseLatest))
                        RunUpload(async token => report = await service.UploadLatestAsync(folder, options, token).ConfigureAwait(false));
                    ImGui.SameLine(0, 6f * UiScale);
                    if (ActionButton("挑选场次", canUseLatest)) PrepareUpload(Path.Combine(folder, latest!.Name));
                    ImGui.SameLine(0, 6f * UiScale);
                    if (ActionButton("打开日志文件", canSelectFile))
                        files.OpenFileDialog("选择 ACT 日志", "ACT{.log,.zip}", (bool ok, string file) =>
                        {
                            if (ok) PrepareUpload(file);
                        });
                }

                if (prepared is { Fights: var fights })
                {
                    ImGui.BeginDisabled(working || live);
                    if (selected is not null)
                    {
                        var chosenFight = fights.FirstOrDefault(f => selectedFights.Contains(f.Index));
                        var visibility = VisibilityNames[options.Visibility];
                        ImGui.TextUnformatted(chosenFight == null
                            ? $"历史记录  ·  {visibility}  ·  {selected.StartTime:MM-dd HH:mm:ss}  ·  {selected.EnemyName}"
                            : $"待上传  ·  {visibility}  ·  {DateTimeOffset.FromUnixTimeMilliseconds(chosenFight.StartUnixMs).ToLocalTime():MM-dd HH:mm:ss}  ·  {chosenFight.Name}");
                    }
                    else
                    {
                        var all = selectedFights.Count == fights.Count;
                        if (ImGui.Checkbox("全选", ref all))
                        {
                            selectedFights.Clear();
                            if (all) foreach (var item in fights) selectedFights.Add(item.Index);
                        }
                    }
                    ImGui.EndDisabled();
                    if (selected is null) ImGui.SameLine(0, 10f * UiScale);
                    var confirm = selected is null ? $"上传所选 ({selectedFights.Count} 场)" : "确认上传这一场";
                    if (PrimaryButton(confirm, (selected is null ? canSelectFile : canSend) && selectedFights.Count > 0))
                    {
                        var indices = selectedFights.Order().ToArray();
                        RunUpload(async token =>
                        {
                            report = await service.UploadPreparedAsync(indices, options, token).ConfigureAwait(false);
                            singleUpload = null;
                            preparedFights = null;
                        });
                    }
                    ImGui.SameLine(0, 6f * UiScale);
                    if (ActionButton("取消选择", !working))
                    {
                        preparedFights = null;
                        selectedFights.Clear();
                        RunUpload(service.DiscardPreparedAsync);
                    }

                    ImGui.Dummy(new Vector2(0, 3f * UiScale));
                    ImGui.BeginDisabled(working || live);
                    var rowHeight = ImGui.GetFrameHeightWithSpacing() + (selected == null ? 0 : ImGui.GetTextLineHeightWithSpacing());
                    var listHeight = Math.Clamp(rowHeight * fights.Count + 2 * ImGui.GetStyle().WindowPadding.Y, 4.2f * Em, 11f * Em);
                    var visible = ImGui.BeginChild("##fights", new Vector2(0, listHeight),
                        true, ImGuiWindowFlags.AlwaysUseWindowPadding);
                    try
                    {
                        if (visible)
                            foreach (var fight in fights)
                            {
                                var chosen = selectedFights.Contains(fight.Index);
                                var from = DateTimeOffset.FromUnixTimeMilliseconds(fight.StartUnixMs).ToLocalTime();
                                var to = DateTimeOffset.FromUnixTimeMilliseconds(fight.EndUnixMs).ToLocalTime();
                                var interval = fight.StartUnixMs > 0 && from <= to
                                    ? $"{from:MM-dd HH:mm:ss}–{to:HH:mm:ss}  ·  {TimeLabel(to - from)}"
                                    : $"结束于 {to:MM-dd HH:mm:ss}";
                                var label = $"{interval}  ·  {fight.Name}##{fight.Index}";
                                if (selected is not null)
                                {
                                    if (ImGui.RadioButton(label, chosen))
                                    {
                                        selectedFights.Clear();
                                        selectedFights.Add(fight.Index);
                                    }
                                    ColorLine(UiTheme.TextSecondary, fight.Source ?? "");
                                }
                                else if (ImGui.Checkbox(label, ref chosen))
                                {
                                    if (chosen) selectedFights.Add(fight.Index);
                                    else selectedFights.Remove(fight.Index);
                                }
                            }
                    }
                    finally
                    {
                        ImGui.EndChild();
                    }
                    ImGui.EndDisabled();
                }
            }
        }

        // Live logging card
        using (var liveCard = BeginCard("upload-live", "实时上传", live ? $"已上传 {status.LiveFightCount} 场" : "战斗结束后自动同步"))
        {
            if (liveCard.Open)
            {
                if (live)
                {
                    if (string.IsNullOrEmpty(status.LiveError)) DrawBadge("实时同步中", UiTheme.Success);
                    else DrawBadge("等待重试", UiTheme.Warning);
                    ImGui.SameLine(0, 8f * UiScale);
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"已同步 {status.LiveFightCount} 场战斗");
                    ImGui.SameLine(0, 10f * UiScale);
                    if (DangerButton("停止实时上传", !working)) RunUpload(_ => service.StopLiveAsync());
                }
                else
                {
                    if (PrimaryButton("开始实时上传", canSend && prepared is null && capture.IsRankingSafe && latest?.HasNonOpcodeCapture != true))
                        RunUpload(token => service.StartLiveAsync(folder, options, token));
                    ImGui.SameLine(0, 12f * UiScale);
                    Check("包含已有战斗", current.UploadPreviousFights, v => current.UploadPreviousFights = v);
                    if (current.UploadAutoLogin && current.UploadRememberPassword)
                    {
                        ImGui.SameLine(0, 12f * UiScale);
                        Check("自动登录后开始上传", current.UploadAutoStartLive, v => current.UploadAutoStartLive = v);
                    }
                }
            }
        }

        DrawTransferStatus(service, status, chinese);
    }

    private void DrawTransferStatus(FflogsUploadService service, FflogsUploadStatus status, bool chinese)
    {
        if (Volatile.Read(ref uploadCancellation) is { } cancel)
        {
            using var busyCard = BeginCard("upload-busy", subCard: true);
            if (busyCard.Open)
            {
                var progress = service.EngineDownloadPercent is { } pct ? $"正在准备解析组件  {pct}%" : "正在与 FF Logs 通信…";
                DrawBadge("处理中", UiTheme.Accent);
                ImGui.SameLine(0, 8f * UiScale);
                ImGui.AlignTextToFramePadding();
                ColorLine(UiTheme.TextSecondary, cancel.IsCancellationRequested ? "正在取消…" : progress);
                ImGui.SameLine(0, 10f * UiScale);
                if (!cancel.IsCancellationRequested && SmallSecondaryButton("取消请求"))
                {
                    try { _ = cancel.CancelAsync(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }
        if (transferError is { } error) Callout(error, UiTheme.Error);
        if (status.LiveError is { Length: > 0 } info) Callout(info, UiTheme.Warning);
        if (!string.IsNullOrWhiteSpace(status.LiveReportCode))
        {
            if (PrimaryButton("打开实时报告")) OpenLocation(FflogsUploadService.ReportUrl(chinese, status.LiveReportCode));
            ImGui.SameLine(0, 6f * UiScale);
            if (SecondaryButton("复制实时链接")) CopyReportLink(FflogsUploadService.ReportUrl(chinese, status.LiveReportCode));
            ImGui.Dummy(new Vector2(0, 4f * UiScale));
        }
        if (report is { } result)
        {
            using var resCard = BeginCard("upload-result", subCard: true);
            if (resCard.Open)
            {
                DrawBadge("上传完成", UiTheme.Success);
                ImGui.SameLine(0, 8f * UiScale);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted($"{result.FinishedAt:HH:mm}  ·  {result.FightCount} 场  ·  {VisibilityNames[result.Visibility]}");
                ImGui.SameLine(0, 10f * UiScale);
                if (PrimaryButton("查看报告")) OpenLocation(result.Url);
                ImGui.SameLine(0, 6f * UiScale);
                if (SecondaryButton("复制链接")) CopyReportLink(result.Url);
            }
        }
    }

    private void CopyReportLink(string url)
    {
        ImGui.SetClipboardText(url);
        ShowMessage("报告链接已复制");
    }

    private void ForgetPassword()
    {
        configuration.Fflogs.UploadRememberPassword = false;
        configuration.Fflogs.UploadAutoLogin = false;
        configuration.Fflogs.UploadAutoStartLive = false;
        Uploads.ClearSavedPassword();
    }
}
