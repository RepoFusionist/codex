using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CodexProxySetup;

internal sealed class WebConfiguratorForm : Form
{
    private const string UiUrl = "https://codexproxy.local/index.html";
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill };
    private readonly Panel operationPanel = new() { Dock = DockStyle.Bottom, Height = 52, Visible = false,
        BackColor = Color.FromArgb(232, 237, 247), Padding = new Padding(16, 8, 16, 8) };
    private readonly Label operationLabel = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "正在处理…", TextAlign = ContentAlignment.MiddleLeft };
    private readonly ProgressBar operationProgress = new() { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 24 };
    private readonly System.Windows.Forms.Timer operationTimer = new() { Interval = 1000 };
    private readonly ConfiguratorBridge bridge;
    private int? activeOperationId;
    private DateTimeOffset operationStarted;
    private string operationText = "";
    private bool showingFallback;

    internal WebConfiguratorForm()
    {
        Text = "Codex 代理配置";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1160, 820);
        MinimumSize = new Size(840, 620);
        AutoScaleMode = AutoScaleMode.Dpi;
        var operationLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        operationLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        operationLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        operationLayout.Controls.Add(operationLabel, 0, 0);
        operationLayout.Controls.Add(operationProgress, 1, 0);
        operationPanel.Controls.Add(operationLayout);
        Controls.Add(browser);
        Controls.Add(operationPanel);
        bridge = new ConfiguratorBridge(this);
        operationTimer.Tick += (_, _) => UpdateOperationLabel();
        Shown += async (_, _) => await InitializeAsync();
        FormClosing += (_, args) =>
        {
            if (args.CloseReason == CloseReason.UserClosing && activeOperationId is not null)
            {
                args.Cancel = true;
                SetOperationProgress(true, "操作进行中，请等待完成后关闭窗口。");
            }
        };
        FormClosed += (_, _) => operationTimer.Dispose();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CodexProxy", "WebView2");
            PrivateStore.SecureDirectory(userData);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await browser.EnsureCoreWebView2Async(environment);
            browser.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            browser.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
            browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            browser.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.Equals(UiUrl, StringComparison.OrdinalIgnoreCase)) args.Cancel = true;
            };
            browser.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
            browser.CoreWebView2.AddWebResourceRequestedFilter(UiUrl, CoreWebView2WebResourceContext.Document);
            browser.CoreWebView2.WebResourceRequested += (_, args) =>
            {
                if (!args.Request.Uri.Equals(UiUrl, StringComparison.OrdinalIgnoreCase)) return;
                var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("configurator-ui.html")
                    ?? throw new InvalidOperationException("内置配置界面不存在。");
                args.Response = environment.CreateWebResourceResponse(resource, 200, "OK",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            browser.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                if (!args.IsSuccess) { ShowFallback(); return; }
                try
                {
                    await Task.Delay(1500);
                    if (IsDisposed || showingFallback) return;
                    var rendered = await browser.CoreWebView2.ExecuteScriptAsync(
                        "document.querySelector('#app')?.childElementCount ?? 0");
                    if (rendered == "0") ShowFallback();
                }
                catch { ShowFallback(); }
            };
            browser.CoreWebView2.Navigate(UiUrl);
        }
        catch
        {
            ShowFallback();
        }
    }

    private void ShowFallback()
    {
        if (showingFallback || IsDisposed) return;
        showingFallback = true;
        Hide();
        using var fallback = new MainForm();
        fallback.ShowDialog(this);
        Close();
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        int id = 0;
        var ownsProgress = false;
        object? reply = null;
        try
        {
            var message = args.WebMessageAsJson;
            if (message.Length > 8 * 1024 * 1024) throw new InvalidOperationException("内容太大了，请精简后再试。");
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            id = root.GetProperty("id").GetInt32();
            var method = root.GetProperty("method").GetString() ?? "";
            var payload = root.TryGetProperty("payload", out var value) ? value.Clone() : default;
            var label = OperationLabel(method);
            if (label is not null)
            {
                if (activeOperationId is not null) throw new InvalidOperationException("上一项操作正在进行，请等待完成。");
                activeOperationId = id;
                ownsProgress = true;
                operationStarted = DateTimeOffset.Now;
                browser.Enabled = false;
                UseWaitCursor = true;
                SetOperationProgress(true, label);
                // Allow an actual paint before signature checks, file parsing
                // or the administrator authorization prompt can take time.
                operationPanel.Update();
                await Task.Delay(50);
            }
            var progress = new Progress<string>(text =>
            {
                if (activeOperationId == id && !IsDisposed) SetOperationProgress(true, text);
            });
            var result = await bridge.DispatchAsync(method, payload, progress);
            reply = new { id, result };
        }
        catch (Exception error)
        {
            var message = error is InvalidOperationException ? error.Message : "操作失败，请检查网络或本机配置。";
            reply = new { id, error = message };
        }
        finally
        {
            // Release the host-side busy state before replying. The web UI continues
            // from a successful reply by persisting profile/settings in new requests.
            // If the reply were posted first, those requests could be rejected by
            // this still-active operation and show a false "previous operation"
            // error even though configuration had already succeeded.
            if (ownsProgress)
            {
                activeOperationId = null;
                if (!IsDisposed)
                {
                    browser.Enabled = true;
                    UseWaitCursor = false;
                    SetOperationProgress(false, "");
                }
            }
        }
        if (reply is not null) PostReply(reply);
    }

    private void PostReply(object reply)
    {
        if (!IsDisposed && !browser.IsDisposed && browser.CoreWebView2 is { } core)
            core.PostWebMessageAsJson(JsonSerializer.Serialize(reply));
    }

    private static string? OperationLabel(string method) => method switch
    {
        "loadState" => "正在读取已保存配置…",
        "applyProfile" => "正在保存配置并准备运行组件…",
        "disableProxy" => "正在停用代理并恢复官方 CLI…",
        "uninstallProxy" => "正在卸载代理、服务和运行时…",
        "fetchNodes" => "正在下载并解析订阅节点…",
        "importFile" => "正在选择并读取配置文件…",
        "importClipboard" => "正在读取并解析剪贴板节点…",
        "getNodeExitIpv4" => "正在准备所选节点的出口检测…",
        "locateDesktop" => "正在查找并验证官方桌面…",
        "chooseDesktop" => "正在选择并验证桌面文件…",
        "verifyDesktop" => "正在验证桌面文件签名…",
        "exportProfile" => "正在导出配置文件…",
        // These are short state-store writes. The web UI intentionally sends
        // saveProfile and saveSettings together after applyProfile, while
        // ConfiguratorBridge.storeGate already serializes the actual writes.
        // They must not participate in the foreground-operation busy guard.
        _ => null
    };

    private void UpdateOperationLabel()
    {
        var seconds = Math.Max(0, (int)(DateTimeOffset.Now - operationStarted).TotalSeconds);
        operationLabel.Text = seconds > 0 ? $"{operationText} 已用 {seconds} 秒" : operationText;
    }

    private void SetOperationProgress(bool visible, string text)
    {
        if (IsDisposed) return;
        operationText = text;
        UpdateOperationLabel();
        operationPanel.Visible = visible;
        if (visible) { operationTimer.Start(); operationPanel.BringToFront(); }
        else operationTimer.Stop();
    }
}
