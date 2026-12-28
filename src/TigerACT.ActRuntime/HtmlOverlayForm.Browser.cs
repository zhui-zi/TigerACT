using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TigerACT.ActRuntime;

internal sealed partial class HtmlOverlayForm
{
    private WebView2 CreateWebViewControl()
    {
        var control = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent,
        };
        control.NavigationCompleted += OnNavigationCompleted;
        return control;
    }

    private void ReplaceWebViewControl()
    {
        if (browserLifetime.IsClosing || form is null)
        {
            throw new OperationCanceledException(lifecycleCancellation.Token);
        }

        var previous = webView;
        DetachWebViewEvents(previous);
        if (previous is not null)
        {
            form.Controls.Remove(previous);
            previous.Dispose();
        }

        browserInputRegion = null;
        navigationStarted = false;
        webView = CreateWebViewControl();
        form.Controls.Add(webView);
        webView.BringToFront();
        ApplyInputProxySettings();
    }

    private void DetachWebViewEvents(WebView2? control)
    {
        // The page a pending question belongs to is going away; closing the window answers
        // "cancel" while the browser can still take the answer.
        scriptDialog?.Close();
        if (control is not null)
        {
            control.NavigationCompleted -= OnNavigationCompleted;
        }

        if (eventSource is { } core)
        {
            eventSource = null;
            core.ProcessFailed -= OnProcessFailed;
            core.WebMessageReceived -= OnBrowserWebMessage;
            core.ScriptDialogOpening -= OnScriptDialogOpening;
        }

        if (consoleEventReceiver is not null)
        {
            consoleEventReceiver.DevToolsProtocolEventReceived -= OnBrowserConsoleMessage;
            consoleEventReceiver = null;
        }
        if (exceptionEventReceiver is not null)
        {
            exceptionEventReceiver.DevToolsProtocolEventReceived -= OnBrowserException;
            exceptionEventReceiver = null;
        }
    }

    private void AcquireLoader()
    {
        if (loaderAcquired)
        {
            return;
        }

        lock (LoaderSync)
        {
            var fullPath = Path.GetFullPath(loaderPath);
            if (loaderHandle == nint.Zero)
            {
                loaderHandle = NativeLibrary.Load(fullPath);
                loadedLoaderPath = fullPath;
            }
            else if (!string.Equals(
                         loadedLoaderPath,
                         fullPath,
                         StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"WebView2Loader.dll is already loaded from '{loadedLoaderPath}'.");
            }

            loaderUserCount++;
            loaderAcquired = true;
        }
    }

    private void ReleaseLoader()
    {
        if (!loaderAcquired)
        {
            return;
        }

        lock (LoaderSync)
        {
            loaderAcquired = false;
            loaderUserCount = Math.Max(0, loaderUserCount - 1);
            if (loaderUserCount != 0 || loaderHandle == nint.Zero)
            {
                return;
            }

            NativeLibrary.Free(loaderHandle);
            loaderHandle = nint.Zero;
            loadedLoaderPath = null;
        }
    }

    private void SetBrowserState(BrowserState state, string detail)
    {
        if (browserLifetime.IsClosing)
            return;

        browserState = state;
        browserStateDetail = detail;
        ApplyInputProxySettings();
        ApplyEditChromeSettings();
    }

    private Task TrackInitializationAsync()
        => browserLifetime.TrackInitialization(InitializeWebViewAsync());

    private async Task RetryFailedWebViewAsync()
    {
        if (browserState != BrowserState.Failed || !browserLifetime.TryManualRetry())
        {
            return;
        }

        try
        {
            var core = webView?.CoreWebView2;
            if (core is not null && navigationStarted)
            {
                try
                {
                    core.Reload();
                    SetBrowserState(BrowserState.Navigating, "正在重新加载页面");
                    return;
                }
                catch (Exception ex)
                {
                    log.Warning(ex, $"Could not reload the failed page for {title}; rebuilding WebView2.");
                }
            }

            ReplaceWebViewControl();
            await TrackInitializationAsync();
        }
        catch (OperationCanceledException) when (browserLifetime.IsClosing)
        {
        }
        catch (Exception ex)
        {
            var message = DescribeWebViewInitializationFailure(ex);
            SetBrowserState(BrowserState.Failed, message);
            log.Error(ex, $"HTML overlay WebView2 retry failed for {title}: {message}");
            failureNotification?.Invoke($"{title}：{message}");
        }
    }

    private async Task InitializeWebViewAsync()
    {
        if (browserLifetime.IsClosing)
        {
            return;
        }

        var cancellationToken = lifecycleCancellation.Token;
        var gateAcquired = false;
        try
        {
            await initializationGate.WaitAsync(cancellationToken);
            gateAcquired = true;
            if (browserLifetime.IsClosing || webView?.CoreWebView2 is not null)
            {
                return;
            }

            SetBrowserState(BrowserState.Initializing, "正在初始化浏览器");
            if (!File.Exists(loaderPath))
            {
                throw new FileNotFoundException(
                    "The packaged WebView2Loader.dll was not found.",
                    loaderPath);
            }

            AcquireLoader();
            Directory.CreateDirectory(userDataDirectory);
            for (var attempt = 1; attempt <= MaximumWebViewInitializationAttempts; attempt++)
            {
                Exception? retryFailure = null;
                await WebViewInitializationGate.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentWebView = webView
                        ?? throw new OperationCanceledException(cancellationToken);
                    var options = new CoreWebView2EnvironmentOptions(
                        "--autoplay-policy=no-user-gesture-required");
                    var environment = await CoreWebView2Environment.CreateAsync(
                        userDataFolder: userDataDirectory,
                        options: options);
                    cancellationToken.ThrowIfCancellationRequested();
                    await currentWebView.EnsureCoreWebView2Async(environment);
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }
                catch (Exception ex) when (
                    attempt < MaximumWebViewInitializationAttempts &&
                    IsTransientWebViewInitializationFailure(ex))
                {
                    retryFailure = ex;
                }
                finally
                {
                    WebViewInitializationGate.Release();
                }

                if (retryFailure is not null)
                {
                    log.Warning(
                        retryFailure,
                        $"HTML overlay WebView2 initialization was interrupted for {title}; " +
                        $"recreating the control and retrying " +
                        $"({attempt}/{MaximumWebViewInitializationAttempts - 1}).");
                    ReplaceWebViewControl();
                    var delayMilliseconds = 250 * (1 << Math.Min(attempt - 1, 4));
                    await Task.Delay(delayMilliseconds, cancellationToken);
                }
            }

            var core = webView?.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 initialized without a CoreWebView2 instance.");
            browserProcessIds.TryAdd(checked((int)core.BrowserProcessId), 0);
            eventSource = core;
            core.ProcessFailed += OnProcessFailed;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = debugMode;
            core.Settings.IsStatusBarEnabled = false;
            // The browser's own alert / confirm / prompt windows cannot be used on an overlay;
            // OverlayScriptDialog says why.
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.ScriptDialogOpening += OnScriptDialogOpening;
            if (debugMode)
            {
                try
                {
                    await EnableBrowserDiagnosticsAsync(core);
                }
                catch (Exception ex)
                {
                    log.Warning(ex, $"Could not enable browser diagnostics for {title}.");
                }
            }
            if (overlayMode && settings is not null)
            {
                webView.ZoomFactor = HtmlOverlayWindowSettings.ClampZoom(settings.ZoomFactor);
            }
            if (overlayMode)
            {
                core.WebMessageReceived += OnBrowserWebMessage;
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    WebSocketProbeScript);
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    $"window.__tigerActInputRegionDiagnostics = " +
                    $"{(debugMode ? "true" : "false")};");
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    OverlayInputRegionScript);
            }
            if (IsCactbotRaidbossPage(pageUri))
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    CactbotResponsiveAlertLayoutScript);
                if (overlayMode)
                {
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(CactbotFrameHealthScript);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            SetBrowserState(BrowserState.Ready, "浏览器已就绪");
            webView!.Source = pageUri;
            navigationStarted = true;
            SetBrowserState(BrowserState.Navigating, "页面加载中");
            ApplyInputProxySettings();
            log.Information($"Opened {title}: {webView.Source}");
        }
        catch (OperationCanceledException) when (browserLifetime.IsClosing || cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var message = DescribeWebViewInitializationFailure(ex);
            SetBrowserState(BrowserState.Failed, message);
            log.Error(ex, $"HTML overlay WebView2 initialization failed for {title}: {message}");
            failureNotification?.Invoke($"{title}：{message}");
        }
        finally
        {
            if (gateAcquired)
            {
                initializationGate.Release();
            }
        }
    }

    internal static bool IsTransientWebViewInitializationFailure(Exception exception)
        => ExceptionChainAny(
            exception,
            static candidate => candidate is COMException
            {
                HResult: unchecked((int)0x80004004) or
                         unchecked((int)0x80070020) or
                         unchecked((int)0x800700AA) or
                         unchecked((int)0x8007139F),
            });

    private const string LoaderFileName = "WebView2Loader.dll";

    internal static string DescribeWebViewInitializationFailure(Exception exception)
    {
        // WebView2 reports a missing Runtime as WebView2RuntimeNotFoundException wrapping the
        // FileNotFoundException that COM interop builds from ERROR_FILE_NOT_FOUND. Matching any
        // FileNotFoundException in the chain therefore told players without a Runtime that the
        // packaged loader was missing, and reinstalling the plugin could never fix that.
        if (ExceptionChainAny(
                exception,
                static candidate => candidate is WebView2RuntimeNotFoundException))
        {
            return "未检测到 Microsoft Edge WebView2 Runtime，" +
                   "请安装微软官方的 WebView2 Runtime 后重新打开窗口";
        }

        // Only this form's own pre-check names the loader file. A FileNotFoundException without
        // that file name comes from WebView2 itself and says nothing about the plugin package.
        if (ExceptionChainAny(
                exception,
                static candidate => candidate is FileNotFoundException { FileName: { } fileName } &&
                    fileName.EndsWith(LoaderFileName, StringComparison.OrdinalIgnoreCase)))
        {
            return "插件随包的 WebView2Loader.dll 缺失，请重新安装插件";
        }

        if (ExceptionChainAny(
                exception,
                static candidate => candidate is UnauthorizedAccessException or
                    COMException { HResult: unchecked((int)0x80070005) }))
        {
            return "无法访问浏览器配置目录，请检查目录权限或安全软件拦截";
        }

        if (IsTransientWebViewInitializationFailure(exception))
        {
            return "旧浏览器进程仍在退出或配置暂时占用，自动恢复已达到上限；请稍后重开窗口";
        }

        return "浏览器初始化失败，详情已写入 Dalamud 日志";
    }

    private static bool ExceptionChainAny(
        Exception exception,
        Func<Exception, bool> predicate)
    {
        if (predicate(exception))
        {
            return true;
        }

        if (exception is AggregateException aggregate &&
            aggregate.InnerExceptions.Any(inner => ExceptionChainAny(inner, predicate)))
        {
            return true;
        }

        return exception.InnerException is not null &&
               !ReferenceEquals(exception.InnerException, exception) &&
               ExceptionChainAny(exception.InnerException, predicate);
    }

    private async void OnNavigationCompleted(
        object? sender,
        CoreWebView2NavigationCompletedEventArgs args)
    {
        if (browserLifetime.IsClosing)
            return;

        if (args.IsSuccess)
        {
            browserLifetime.NavigationSucceeded();
            SetBrowserState(BrowserState.Loaded, "页面已加载");
            log.Information($"HTML overlay navigation completed: {webView?.Source}");
            await NotifyOverlayStateAsync();
            return;
        }

        SetBrowserState(BrowserState.Failed, $"页面加载失败：{args.WebErrorStatus}");
        log.Error(
            $"HTML overlay navigation failed: {args.WebErrorStatus}; URI: {webView?.Source}");
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        log.Error($"HTML overlay browser process failed: {args.ProcessFailedKind}; {args.Reason}; " +
                  $"window={title}; exitCode={args.ExitCode}");
        HandleBrowserFailure(args.ProcessFailedKind);
    }

    private void HandleBrowserFailure(CoreWebView2ProcessFailedKind kind)
    {
        // WebView2 restarts GPU processes itself. Reloading would discard the active encounter.
        if (browserLifetime.IsClosing || kind is not (
                CoreWebView2ProcessFailedKind.BrowserProcessExited or
                CoreWebView2ProcessFailedKind.RenderProcessExited or
                CoreWebView2ProcessFailedKind.FrameRenderProcessExited))
            return;

        SetBrowserState(BrowserState.Failed, $"浏览器进程异常：{kind}");
        if (kind != CoreWebView2ProcessFailedKind.BrowserProcessExited && eventSource is { } core)
        {
            try
            {
                core.Reload();
                SetBrowserState(BrowserState.Navigating, "渲染进程已重启，正在重新加载");
                return;
            }
            catch (Exception ex)
            {
                log.Warning(ex, $"Could not reload {title} after a renderer failure.");
            }
        }

        ScheduleBrowserRecovery();
    }

    private void ScheduleBrowserRecovery()
    {
        if (form is not { } owner)
            return;

        switch (browserLifetime.RequestRecovery())
        {
            case BrowserRecoveryDecision.Ignore:
                return;
            case BrowserRecoveryDecision.LimitReached:
                const string message = "浏览器进程连续异常，自动恢复已达到上限；请重新打开悬浮窗";
                SetBrowserState(BrowserState.Failed, message);
                failureNotification?.Invoke($"{title}：{message}");
                return;
        }

        try
        {
            owner.BeginInvoke(RecoverBrowser);
        }
        catch (InvalidOperationException)
        {
            browserLifetime.FinishRecovery();
        }
    }

    private async void RecoverBrowser()
    {
        try
        {
            if (browserLifetime.IsClosing)
                return;

            ReplaceWebViewControl();
            await TrackInitializationAsync();
        }
        catch (Exception ex)
        {
            if (!browserLifetime.IsClosing)
                log.Error(ex, $"HTML overlay browser recovery failed for {title}.");
        }
        finally
        {
            browserLifetime.FinishRecovery();
        }
    }

    private async Task EnableBrowserDiagnosticsAsync(CoreWebView2 core)
    {
        await core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
        consoleEventReceiver = core.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled");
        consoleEventReceiver.DevToolsProtocolEventReceived += OnBrowserConsoleMessage;
        exceptionEventReceiver = core.GetDevToolsProtocolEventReceiver("Runtime.exceptionThrown");
        exceptionEventReceiver.DevToolsProtocolEventReceived += OnBrowserException;
        log.Information($"HTML overlay browser diagnostics enabled: {title}.");
    }

    private void OnBrowserConsoleMessage(
        object? sender,
        CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
        => log.Debug($"{title} browser console: {args.ParameterObjectAsJson}");

    private void OnBrowserException(
        object? sender,
        CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
        => log.Error($"{title} browser exception: {args.ParameterObjectAsJson}");

    private enum BrowserState
    {
        NotStarted,
        Initializing,
        Ready,
        Navigating,
        Loaded,
        Failed,
        Disposing,
    }
}
