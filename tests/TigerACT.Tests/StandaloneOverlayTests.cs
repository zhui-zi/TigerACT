using System.Collections.Concurrent;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;

internal static class StandaloneOverlayTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(string root)
    {
        var log = DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>();
        var page = Path.Combine(root, "standalone-overlay.html");
        await File.WriteAllTextAsync(page, "<!doctype html><html><body><button>Test</button></body></html>");
        var failures = new ConcurrentQueue<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var settings = new HtmlOverlayWindowSettings { IsUserHidden = true };
        using var host = new HtmlOverlayForm(new Uri(page), Path.Combine(root, "standalone-webview"),
            Path.Combine(TestPaths.Package, "WebView2Loader.dll"), "Standalone WebView2",
            true, settings, new Size(320, 240), true, log, failures.Enqueue);
        object? Field(string name) => typeof(HtmlOverlayForm).GetField(name, Private)!.GetValue(host);
        var failure = typeof(HtmlOverlayForm).GetMethod("HandleBrowserFailure", Private)!;
        void Report(string kind) =>
            failure.Invoke(host, [Enum.Parse(failure.GetParameters()[0].ParameterType, kind)]);

        host.Show();
        var owner = (Form)Field("form")!;
        async Task<Control> WaitForPage()
        {
            while (true)
            {
                if (failures.TryDequeue(out var error))
                    throw new InvalidOperationException(error);
                var control = await owner.InvokeAsync(() =>
                    Field("browserState")?.ToString() == "Loaded" ? (Control?)Field("webView") : null, token);
                if (control is not null)
                    return control;
                await Task.Delay(25, token);
            }
        }

        try
        {
            var first = await WaitForPage();
            await owner.InvokeAsync(() =>
            {
                if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA || owner.Visible)
                    throw new InvalidOperationException("Expected a hidden window on an STA thread.");
                var proxy = (Form)Field("inputProxy")!;
                var update = typeof(HtmlOverlayForm).GetMethod("UpdateBrowserInputRegion", Private)!;
                if (proxy.Region is null || proxy.Region.IsVisible(160, 120))
                    throw new InvalidOperationException("The input proxy covered the empty page background.");
                update.Invoke(host, ["""{"viewportWidth":320,"viewportHeight":240,"rectangles":[[10,10,60,30]]}"""]);
                if (proxy.Region?.IsVisible(20, 20) != true || proxy.Region.IsVisible(160, 120))
                    throw new InvalidOperationException("The input proxy missed the compact control.");
                update.Invoke(host, ["""{"viewportWidth":320,"viewportHeight":240,"rectangles":[]}"""]);
                if (proxy.Region?.IsVisible(20, 20) != false)
                    throw new InvalidOperationException("The hidden page retained an input proxy region.");
                var apply = typeof(HtmlOverlayForm).GetMethod("ApplyOverlaySettings", Private)!;
                foreach (var clickThrough in new[] { true, false })
                {
                    settings.SetClickThrough(clickThrough);
                    settings.SetEditing(true);
                    settings.IsUserHidden = true;
                    apply.Invoke(host, null);
                    if (!first.Enabled || proxy.Region != null || owner.Visible)
                        throw new InvalidOperationException("Layout editing did not enable mouse input.");
                    settings.SetEditing(false);
                    apply.Invoke(host, null);
                    if (first.Enabled == clickThrough || settings.IsClickThrough != clickThrough || owner.Visible)
                        throw new InvalidOperationException("Standalone editing changed the saved click-through preference.");
                }
                Report("GpuProcessExited");
                if (Field("browserState")?.ToString() != "Loaded")
                    throw new InvalidOperationException("A GPU restart interrupted the page.");
                Report("RenderProcessExited");
            }, token);
            if (!ReferenceEquals(first, await WaitForPage()))
                throw new InvalidOperationException("A renderer restart replaced the browser control.");

            // Simulate browser notifications on the real window thread without killing any processes.
            await owner.InvokeAsync(() =>
            {
                Report("BrowserProcessExited");
                Report("BrowserProcessExited");
            }, token);
            var next = await WaitForPage();
            await owner.InvokeAsync(() =>
            {
                if (ReferenceEquals(first, next) || !first.IsDisposed || next.IsDisposed ||
                    Field("eventSource") is null || Field("consoleEventReceiver") is null ||
                    Field("exceptionEventReceiver") is null)
                    throw new InvalidOperationException("Browser replacement left invalid controls or event bindings.");

                Report("BrowserProcessExited");
                host.Dispose();
            }, token);
            await host.ShutdownCompletion.WaitAsync(token);
            if (host.IsShown || settings.IsVisible || !next.IsDisposed || !owner.IsDisposed ||
                Field("eventSource") is not null || Field("consoleEventReceiver") is not null ||
                Field("exceptionEventReceiver") is not null || Field("webView") is not null ||
                !failures.IsEmpty)
                throw new InvalidOperationException("Standalone WebView2 failed to release all resources.");
            Console.WriteLine("PASS  Standalone WebView2 reload, recreation, event cleanup and shutdown during recovery");
        }
        finally
        {
            host.Dispose();
            await host.ShutdownCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            HtmlOverlayForm.WaitForBrowserProcessesExit(host.BrowserProcessIds, TimeSpan.FromSeconds(5), log);
        }
    }
}
