using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    [STAThread]
    private static void Main(string[] arguments)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => AppLog.Error("UI", "未捕获的界面线程异常", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("AppDomain", $"未捕获的进程异常 (IsTerminating={e.IsTerminating})", e.ExceptionObject as Exception);
        ApplicationConfiguration.Initialize();
        AppLog.Info("Startup", $"TETRA 启动 (args={arguments.Length})");
        if (arguments is ["--inspect", var destination])
        {
            File.WriteAllText(destination, JsonSerializer.Serialize(new DesktopProviderBridge().Inspect()));
            return;
        }
        if (arguments is ["--verify-bridge", var resultPath])
        {
            BridgeVerification.Run(resultPath);
            return;
        }
        if (arguments is ["--check-window", var output, var fixture])
        {
            string expected = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "sample-project");
            if (!string.Equals(Path.GetFullPath(fixture), expected, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Git verification requires its sibling sample-project fixture.");
            Application.Run(new TetraWindow(output, expected));
            return;
        }
        if (arguments is ["--check-window", var report])
        {
            Application.Run(new TetraWindow(report));
            return;
        }
        using var singleInstance = SingleInstanceGuard.TryAcquire();
        if (!singleInstance.IsPrimary)
        {
            AppLog.Info("Startup", "检测到已有 TETRA 实例运行，已通知唤醒主窗口并退出重复进程。");
            SingleInstanceGuard.NotifyExistingInstance();
            return;
        }
        Application.Run(new TetraWindow(null));
    }
}

internal sealed partial class TetraWindow : Form
{
    private const string AppPage = "https://tetra.local/index.html";
    private const string Origin = "https://tetra.local/";
    private const string ActivatedMessage = "{\"event\":\"windowActivated\"}";
    private const string OpenConnectionsMessage = "{\"event\":\"openConnections\"}";
    private static readonly JsonSerializerOptions JsonFormat = new(JsonSerializerDefaults.Web);
    private readonly string? windowReport;
    private readonly string? gitFixture;
    private readonly AppDataStore dataStore;
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill };
    private readonly IProviderBridge bridge = new DesktopProviderBridge();
    private readonly CliProviderBridge cli = new();
    private readonly AgentUsageBridge usageBridge = new();
    private readonly RulesMcpBridge rulesMcp = new();
    private readonly GitProjectBridge git = new();
    private readonly ArenaBridge arena = new();
    private readonly WorkflowTestBridge workflowTests = new();
    private readonly TrayHost? trayHost;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> mockRunCancels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> mockFailedOnceTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> managedAgentRuns = new(StringComparer.Ordinal);
    private AppSettingsState appSettings = new();
    // The workspace is a JSON string inside a second JSON envelope.
    private const int MaxMessageChars = AppDataStore.MaxWorkspaceBytes * 2 + 1024;
    private long lastSavedWorkspaceRevision;
    private bool forceExit;
    private bool darkFrameApplied;

    public TetraWindow(string? windowReport, string? gitFixture = null)
    {
        this.windowReport = windowReport;
        this.gitFixture = gitFixture;
        dataStore = windowReport is null
            ? new AppDataStore()
            : new AppDataStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(windowReport))!, "verify-data-" + Guid.NewGuid().ToString("N")));
        Text = "TETRA";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 570);
        Size = new Size(1490, 890);
        BackColor = Color.FromArgb(8, 11, 22);
        string iconPath = Path.Combine(AppContext.BaseDirectory, "TETRA.ico");
        if (File.Exists(iconPath)) Icon = new Icon(iconPath);
        if (windowReport is null)
        {
            appSettings = dataStore.LoadSettings();
            RestoreSavedWindowBounds();
            trayHost = new TrayHost(
                this,
                appSettings.MinimizeToTray,
                enabled =>
                {
                    appSettings = (appSettings with { MinimizeToTray = enabled }).Normalize();
                    dataStore.SaveSettings(appSettings);
                },
                OpenConnectionsOverlay,
                RequestRealExit,
                SaveCurrentWindowBounds);
        }
        else
        {
            appSettings = dataStore.LoadSettings();
        }
        Controls.Add(browser);
        Shown += Initialize;
        Activated += (_, _) => { NotifyActivation(); SendRenderState(); };
        Deactivate += (_, _) => SendRenderState();
        VisibleChanged += (_, _) => SendRenderState();
        Resize += (_, _) => SendRenderState();
        FormClosing += HandleFormClosing;
    }

    private void RequestRealExit()
    {
        forceExit = true;
        Close();
    }

    private void OpenConnectionsOverlay()
    {
        if (CanReply()) browser.CoreWebView2.PostWebMessageAsJson(OpenConnectionsMessage);
    }

    private void HandleFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (windowReport is null &&
            !forceExit &&
            e.CloseReason == CloseReason.UserClosing &&
            trayHost is { MinimizeToTray: true })
        {
            e.Cancel = true;
            trayHost.HideToTray(showHint: true);
            return;
        }
        cli.CancelAll();
        workflowTests.StopAll();
        SaveCurrentWindowBounds();
        trayHost?.Dispose();
    }

    private void RestoreSavedWindowBounds()
    {
        var saved = dataStore.LoadWindowBounds(MinimumSize, Screen.AllScreens.Select(screen => screen.WorkingArea));
        if (saved is null) return;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
        if (saved.Maximized) WindowState = FormWindowState.Maximized;
    }

    private void SaveCurrentWindowBounds()
    {
        if (windowReport is not null) return;
        var rect = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (rect.Width < MinimumSize.Width || rect.Height < MinimumSize.Height) return;
        dataStore.SaveWindowBounds(new WindowBoundsState(
            rect.X, rect.Y, rect.Width, rect.Height, WindowState == FormWindowState.Maximized));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        darkFrameApplied = WindowFrame.Apply(Handle);
        trayHost?.RegisterGlobalHotKey();
    }

    protected override void WndProc(ref Message m)
    {
        if (windowReport is null && SingleInstanceGuard.IsShowMessage(m))
        {
            if (trayHost is not null) trayHost.ShowAndActivate();
            else
            {
                if (!Visible) Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
            }
            return;
        }
        if (trayHost is not null && trayHost.HandleWndProc(m)) return;
        base.WndProc(ref m);
    }

    private async void Initialize(object? sender, EventArgs eventArgs)
    {
        try
        {
            string folder = Path.Combine(AppContext.BaseDirectory, "ui");
            string dataFolder = windowReport is not null
                ? Path.Combine(Path.GetDirectoryName(windowReport)!, "verify-profile-" + Guid.NewGuid().ToString("N"))
                : dataStore.PrepareWebViewDirectory(AppContext.BaseDirectory);
            Directory.CreateDirectory(dataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: dataFolder);
            await browser.EnsureCoreWebView2Async(environment);
            var web = browser.CoreWebView2;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = true;
#if DEBUG
            web.Settings.AreDevToolsEnabled = true;
#else
            web.Settings.AreDevToolsEnabled = false;
#endif
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.IsMuted = true;
            browser.DefaultBackgroundColor = Color.FromArgb(8, 11, 22);
            web.NavigationStarting += (_, args) =>
            {
                args.Cancel = !string.Equals(args.Uri, AppPage, StringComparison.Ordinal);
                if (!args.Cancel) workflowTests.StopAll();
                // Save sequences belong to the current WebView document.
                if (!args.Cancel) lastSavedWorkspaceRevision = 0;
            };
            web.FrameNavigationStarting += (_, args) => args.Cancel = true;
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.WebMessageReceived += ReceiveMessage;
            web.SetVirtualHostNameToFolderMapping("tetra.local", folder, CoreWebView2HostResourceAccessKind.Deny);
            if (windowReport is not null)
            {
                await web.AddScriptToExecuteOnDocumentCreatedAsync("""
                    if (location.href === 'https://tetra.local/index.html' && !localStorage.getItem('tetra-desktop-handoffs-v1')) {
                      localStorage.setItem('tetra-desktop-handoffs-v1', JSON.stringify([{
                        id: 'legacy-test', agent: 'claude', task: '旧版交接记录', receipt: '旧回执', mode: 'draft', at: 1
                      }]));
                    }
                    """);
                web.NavigationCompleted += VerifyWindow;
            }
            web.NavigationCompleted += (_, _) => SendRenderState();
            web.Navigate(AppPage);
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            AppLog.Error("Initialize", "未检测到 Microsoft Edge WebView2 Runtime", ex);
            if (windowReport is not null)
            {
                File.WriteAllText(windowReport, JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
                Close();
            }
            else
            {
                var choice = MessageBox.Show(this,
                    "当前系统未安装 Microsoft Edge WebView2 Runtime，TETRA 无法渲染桌面界面。\n\n点击「是」将打开微软官方下载页。",
                    "TETRA 缺少运行环境", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (choice == DialogResult.Yes)
                {
                    try
                    {
                        using (Process.Start(new ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true })) { }
                    }
                    catch { }
                }
                RequestRealExit();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Initialize", "WebView2 初始化失败", ex);
            if (windowReport is not null)
            {
                File.WriteAllText(windowReport, JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
                Close();
            }
            else
            {
                MessageBox.Show(this, "TETRA 无法启动界面。请检查 Microsoft Edge WebView2 和程序目录的访问权限。\n" + ex.Message,
                    "TETRA", MessageBoxButtons.OK, MessageBoxIcon.Error);
                RequestRealExit();
            }
        }
    }

    private async void ReceiveMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!string.Equals(args.Source, AppPage, StringComparison.Ordinal) ||
            !string.Equals(browser.CoreWebView2.Source, AppPage, StringComparison.Ordinal)) return;
        if (args.WebMessageAsJson.Length > MaxMessageChars) return;
        string? request = null;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var body = document.RootElement;
            request = GetString(body, "request");
            if (request is null || request.Length > 60) return;
            string? type = GetString(body, "type");
            int limit = type is "workspaceSave" or "exportWorkspace" or "gitDevAdopt" or "gitDevInspectAdoption" or "gitDevRollback" ? MaxMessageChars
                : type == "cliRun" && body.TryGetProperty("manualReview", out _) ? 96_000
                : type is "copyText" or "rulesSync" ? 512_000
                : type is "cliRun" or "open" or "arenaRunTests" or "gitArenaDiff" or "gitArenaAdopt" or "gitArenaCleanup" or "gitDevCreateWorktree" or "gitDevInspect" or "gitDevCleanup" or "gitDevPreview" or "gitDevAdoptPrepare" or "savePreferences" ? 64_000
                : 8000;
            if (args.WebMessageAsJson.Length > limit) return;
            object result = type switch
            {
                "gitDevAdopt" when string.IsNullOrWhiteSpace(GetString(body, "adoptionId")) ||
                    !body.TryGetProperty("plannedFiles", out var plan) || plan.ValueKind != JsonValueKind.Array =>
                    new { ok = false, drifted = true, status = "采纳操作缺少预写清单，目标文件未改动。" },
                "connections" => new { ok = true, connections = bridge.Inspect(), cliEnabled = true, desktopOnly = DesktopOnly(), cliProviders = cli.Inspect(), settings = appSettings, customPortraits = LoadCustomPortraits() },
                "checkUpdates" => await CheckUpdates(false),
                "downloadUpdate" => await CheckUpdates(true),
                "pickMedia" => await PickMediaInfo(),
                "openCodeDesk" => OpenCodeDesk(body),
                "setDesktopOnly" => SetDesktopOnly(body),
                "saveSettings" => SaveAppSettings(body),
                "savePreferences" => SaveUserPreferences(body),
                "pickPortrait" => PickCustomPortrait(body),
                "resetPortrait" => ResetCustomPortrait(body),
                "cliPing" => await PingCliAsync(body),
                "agentUsage" => await GetAgentUsageAsync(body),
                "rulesInspect" => InspectProjectRules(body),
                "rulesSync" => SyncProjectRules(body),
                "mcpInspect" => InspectLocalMcp(body),
                "open" => Handoff(body),
                "copyText" => CopyTextToClipboard(GetString(body, "text")),
                "cliRun" when body.TryGetProperty("manualReview", out var segment) => await ReviewSegmentAsync(body, segment),
                "cliRun" => await RunCliAsync(body),
                "cliCancel" => new { ok = CancelCliRun(GetString(body, "runId") ?? "") },
                "projectContext" => new { ok = true, context = await git.BuildProjectContextAsync(GetString(body, "folder")) },
                "workspaceLoad" => LoadWorkspace(),
                "workspaceSave" => SaveWorkspace(body),
                "exportWorkspace" => ExportWorkspace(body),
                "importWorkspace" => ImportWorkspace(),
                "chooseProjectFolder" => ChooseProjectFolder(GetString(body, "folder"), false),
                "chooseWorktreeParent" => ChooseProjectFolder(GetString(body, "folder"), true),
                "openProjectFolder" => OpenProjectFolder(GetString(body, "folder")),
                "gitRemote" or "gitStatus" or "gitCompare" or "gitDiff" or "gitStage" or "gitUnstage" or "gitCommit"
                    or "gitSwitch" or "gitCreateBranch" or "gitRenameBranch"
                    or "gitDeleteBranch" or "gitAddWorktree" or "gitRemoveWorktree" or "gitPrepareArena"
                    or "gitArenaDiff" or "gitArenaAdopt" or "gitArenaRollback" or "gitArenaCleanup"
                    or "gitDevPreflight" or "gitDevCreateWorktree" or "gitDevSnapshot" or "gitDevInspect" or "gitDevCleanup"
                    or "gitDevInspectAdoption" or "gitDevRollback" => await git.Handle(type, body),
                "gitDevPreview" or "gitDevIntegrationTest" or "gitDevConflictWorktree" or "gitDevAdoptPrepare" or "gitDevAdopt"
                    => await HandleIntegrationAsync(type, body),
                "arenaRunTests" => await arena.RunUnifiedTestsAsync(body),
                "testPrepare" => await workflowTests.PrepareAsync(body, dataStore.LoadWorkspaceJson()),
                "testRun" => await workflowTests.RunAsync(body),
                "testRelease" => new { ok = workflowTests.Release(GetString(body,"ticket")) },
                _ => new { ok = false, status = "未知请求。" }
            };
            if (CanReply()) browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { request, result }, JsonFormat));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            AppLog.Warn("WebMessage", $"处理消息失败 ({request ?? "unknown"}): {ex.Message}");
            if (request is not null && CanReply())
                browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { request, result = new { ok = false, status = "本机桌面接入失败。" } }, JsonFormat));
        }
        catch (Exception ex)
        {
            AppLog.Error("WebMessage", $"未预期的消息异常 ({request ?? "unknown"})", ex);
            if (request is not null && CanReply())
                browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { request, result = new { ok = false, status = "本机桌面操作发生异常，已记录日志。" } }, JsonFormat));
        }
    }

    private bool CanReply() => !IsDisposed && !Disposing &&
        string.Equals(browser.CoreWebView2?.Source, AppPage, StringComparison.Ordinal);

    private void SendRenderState()
    {
        if (windowReport is not null || !CanReply()) return;
        bool paused = !Visible || WindowState == FormWindowState.Minimized;
        browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(
            new { @event = "renderState", paused, active = ActiveForm == this || ContainsFocus }));
    }

    private void NotifyActivation()
    {
        if (CanReply()) browser.CoreWebView2.PostWebMessageAsJson(ActivatedMessage);
    }

    private async Task<object> CheckUpdates(bool download)
    {
        try{
            var release=await Updates.Latest();
            if(!download||!release.Newer)return new{ok=true,newer=release.Newer,status=release.Newer?"可用稳定版 "+release.Tag:"最新稳定版 "+release.Tag+"，无需升级"};
            using var picker=new SaveFileDialog{FileName=release.Asset,Filter="ZIP|*.zip"};
            if(picker.ShowDialog(this)!=DialogResult.OK)return new{ok=false,status="已取消下载。"};
            if(File.Exists(picker.FileName))return new{ok=false,status="请选择新文件名。"};
            await Updates.Download(release,picker.FileName);
            return new{ok=true,status="已下载并核对 SHA-256。退出后请将新版解压到新目录，保留原版以便回退。"};
        }catch(Exception ex){AppLog.Error("Update","更新检查失败",ex);return new{ok=false,status="无法获取或校验稳定版，请稍后重试。"};}
    }

    private async Task<object> PickMediaInfo()
    {
        using var picker=new OpenFileDialog{Title="选择可信素材，只向草稿添加文件名及媒体参数",
            Filter="媒体与场景|*.mp4;*.mov;*.webm;*.png;*.jpg;*.jpeg;*.webp;*.mp3;*.wav;*.blend"};
        if(picker.ShowDialog(this)!=DialogResult.OK)return new {ok=false,status="已取消。"};
        try{
            var content=await MediaTools.Describe(picker.FileName);
            return new {ok=true,name=Path.GetFileName(picker.FileName),content};
        }catch(Exception ex){return new {ok=false,status=ex.Message};}
    }

    private object OpenCodeDesk(JsonElement body)
    {
        var root=GetString(body,"folder");
        if(string.IsNullOrWhiteSpace(root)||!Path.IsPathFullyQualified(root)||root.StartsWith(@"\")||!Directory.Exists(root))
            return new {ok=false,status="请先关联本地项目目录。"};
        new CodeDesk(root).Show(this);
        return new {ok=true};
    }

    private string RouteFile => Path.Combine(dataStore.DataRoot, "desktop-only.json");
    private string[] DesktopOnly()
    {
        if (!File.Exists(RouteFile)) return [];
        try { return JsonSerializer.Deserialize<string[]>(File.ReadAllText(RouteFile)) ?? []; }
        catch { return ["gemini","codex","dsh","claude"]; }
    }

    private object SetDesktopOnly(JsonElement body)
    {
        string agent = GetString(body,"agent") ?? "";
        if (agent is not ("gemini" or "codex" or "dsh" or "claude")) return new { ok = false };
        var entries = DesktopOnly().ToHashSet();
        if (body.GetProperty("enabled").GetBoolean()) entries.Add(agent);
        else entries.Remove(agent);
        Directory.CreateDirectory(dataStore.DataRoot);
        File.WriteAllText(RouteFile + ".tmp", JsonSerializer.Serialize(entries));
        File.Move(RouteFile + ".tmp", RouteFile, true);
        return new {ok = true};
    }

    private async Task<object> RunCliAsync(JsonElement body)
    {
        string runId = GetString(body, "runId") ?? Guid.NewGuid().ToString("N");
        string agent = GetString(body, "agent") ?? "";
        if (DesktopOnly().Contains(agent)) return new {ok=false,status="该成员仅使用桌面模式，请先切换到桌面交接。"};
        string prompt = GetString(body, "prompt") ?? "";
        string mode = GetString(body, "permissionMode") ?? "readonly";
        string? folder = GetString(body, "folder");
        string? sessionId = GetString(body, "sessionId");
        bool enableSession = body.TryGetProperty("enableSession", out var es) && es.ValueKind == JsonValueKind.True;
        bool managedTask = body.TryGetProperty("managedTask", out var managed) && managed.ValueKind == JsonValueKind.True;

        if (managedTask && !managedAgentRuns.TryAdd(agent, runId))
            return new CliRunResult(false, "", $"成员 {agent} 已有托管任务正在执行，同一 CLI 同时仅允许一次调用。", -1, 0, false, false, false,
                null, 0, DateTimeOffset.UtcNow.ToString("O"), DateTimeOffset.UtcNow.ToString("O"));

        try
        {
            if (windowReport is not null)
            {
                if (await DevelopmentReplyAsync(runId, agent, mode, prompt, folder) is { } reply) return reply;
                return await RunControlledMockCliAsync(runId, agent, prompt, folder, sessionId, enableSession);
            }

            string? model = appSettings.GetModelFor(agent);
            var result = await cli.RunAsync(
                runId,
                agent,
                prompt,
                mode,
                folder,
                (stream, chunk) => EmitCliStream(runId, stream, chunk),
                model,
                appSettings.CliTimeoutSeconds,
                sessionId,
                enableSession,
                managedTask: managedTask,
                diffOnly: body.TryGetProperty("manualReview", out _));
            NotifyCliFinishedOnUi(agent, result);
            return result;
        }
        finally
        {
            if (managedTask) managedAgentRuns.TryRemove(new KeyValuePair<string, string>(agent, runId));
        }
    }

    private async Task<object> PingCliAsync(JsonElement body)
    {
        string agent = GetString(body, "agent") ?? "";
        if (DesktopOnly().Contains(agent)) return new {ok=false,status="该成员仅使用桌面模式。"};
        string? rawModel = GetString(body, "model");
        if (!string.IsNullOrWhiteSpace(rawModel) && !CliProviderBridge.IsValidModelName(rawModel))
            return new CliPingResult(false, agent, agent, 0, "参数无效", "模型名仅支持字母、数字及 . _ : / @ -，且不能以 - 开头。");

        string? model = rawModel is null ? appSettings.GetModelFor(agent) : rawModel.Trim();
        if (windowReport is not null)
        {
            await Task.Delay(20);
            return new CliPingResult(true, agent, "测试 CLI", 20, "连通正常",
                string.IsNullOrWhiteSpace(model) ? "OK（测试探活）" : $"OK（测试探活 · {model}）");
        }
        return await cli.PingAsync(agent, model);
    }

    private async Task<object> GetAgentUsageAsync(JsonElement body)
    {
        string agent = GetString(body, "agent") ?? "";
        bool force = body.TryGetProperty("force", out var f) && f.ValueKind == JsonValueKind.True;
        if (windowReport is not null)
        {
            await Task.Delay(15);
            var today = DateTime.Now.Date;
            var mockSeries = Enumerable.Range(0, 7)
                .Select(i => new DailyUsagePoint(
                    today.AddDays(i - 6).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    (i + 1) * 120_000L,
                    Math.Round((i + 1) * 0.22, 2)))
                .ToList();
            return new AgentUsageReport(
                true,
                agent,
                "自检模拟配额",
                "Test Plan",
                appSettings.GetModelFor(agent) ?? "test-model",
                DateTimeOffset.UtcNow.ToString("O"),
                [
                    new UsageQuotaItem("主窗口", "5 小时剩余", 78.5, DateTimeOffset.UtcNow.AddHours(3).ToString("O"), null),
                    new UsageQuotaItem("主窗口", "每周剩余", 64.0, DateTimeOffset.UtcNow.AddDays(4).ToString("O"), null)
                ],
                [
                    new UsageMetricItem("近 7 天总 Token", "1.25M", "12 次响应"),
                    new UsageMetricItem("缓存命中", "86%", "Prompt Cache")
                ],
                null,
                1.42,
                mockSeries);
        }
        if (agent == "gemini" && DesktopOnly().Contains(agent))
            return new AgentUsageReport(false, agent, "仅桌面", null, null, null, [], [], "仅桌面模式不启动 agy 用量查询。");
        return await usageBridge.GetUsageAsync(agent, force);
    }

    private object InspectProjectRules(JsonElement body)
    {
        string? folder = GetString(body, "folder");
        return rulesMcp.InspectRules(folder);
    }

    private object SyncProjectRules(JsonElement body)
    {
        string? folder = GetString(body, "folder");
        string content = GetString(body, "content") ?? "";
        var targets = new List<string>();
        if (body.TryGetProperty("targets", out var el) && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                    targets.Add(name);
            }
        }
        if (windowReport is not null)
        {
            // 自检模式下备份也落到临时测试目录，不污染用户真实 LocalAppData
            var isolated = new RulesMcpBridge(
                Path.GetDirectoryName(Path.GetFullPath(windowReport))!,
                Path.Combine(dataStore.DataRoot, "rules-backups"));
            return isolated.SyncRules(folder, content, targets);
        }
        return rulesMcp.SyncRules(folder, content, targets);
    }

    private object InspectLocalMcp(JsonElement body)
    {
        string? folder = GetString(body, "folder");
        if (windowReport is not null)
        {
            return new McpInspectResult(
                true,
                [
                    new AgentMcpSummary("gemini", "哈基米", "自检模拟", [new McpServerEntry("agy-fast", "stdio", "node.exe", true, "测试")]),
                    new AgentMcpSummary("codex", "大白龙", "自检模拟", [new McpServerEntry("context7", "http", "https://mcp.context7.com", true, "测试")]),
                    new AgentMcpSummary("dsh", "大肥鱼", "自检模拟", []),
                    new AgentMcpSummary("claude", "大小姐", "自检模拟", [new McpServerEntry("agy-fast", "stdio", "node.exe", true, "测试")])
                ],
                []);
        }
        return rulesMcp.InspectMcp(folder);
    }

    private object SaveAppSettings(JsonElement body)
    {
        int timeout = appSettings.CliTimeoutSeconds;
        if (body.TryGetProperty("cliTimeoutSeconds", out var timeoutEl) && timeoutEl.ValueKind == JsonValueKind.Number && timeoutEl.TryGetInt32(out int parsed))
            timeout = parsed;
        if (timeout < AppSettingsState.MinTimeoutSeconds || timeout > AppSettingsState.MaxTimeoutSeconds)
            return new { ok = false, status = $"超时时间需在 {AppSettingsState.MinTimeoutSeconds}–{AppSettingsState.MaxTimeoutSeconds} 秒之间。" };

        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.TryGetProperty("agentModels", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in modelsEl.EnumerateObject())
            {
                if (prop.Name is not ("gemini" or "codex" or "dsh" or "claude")) continue;
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                string value = (prop.Value.GetString() ?? "").Trim();
                if (value.Length == 0) continue;
                if (!CliProviderBridge.IsValidModelName(value))
                    return new { ok = false, status = $"「{TrayHost.AgentDisplayName(prop.Name)}」模型名格式无效：仅支持字母、数字及 . _ : / @ -，且不能以 - 开头。" };
                models[prop.Name] = value;
            }
        }

        appSettings = (appSettings with
        {
            CliTimeoutSeconds = timeout,
            AgentModels = models
        }).Normalize();
        dataStore.SaveSettings(appSettings);
        return new { ok = true, settings = appSettings, status = "CLI 模型与超时设置已保存。" };
    }

    private object SaveUserPreferences(JsonElement body)
    {
        var profiles = appSettings.RosterProfiles;
        if (body.TryGetProperty("rosterProfiles", out var profEl))
        {
            profiles = profEl.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, RosterProfileOverride>>(profEl.GetRawText(), JsonFormat)
                : null;
        }
        var commands = appSettings.CustomCommands;
        if (body.TryGetProperty("customCommands", out var cmdEl))
        {
            commands = cmdEl.ValueKind == JsonValueKind.Array
                ? JsonSerializer.Deserialize<List<CustomSlashCommandItem>>(cmdEl.GetRawText(), JsonFormat)
                : null;
        }
        var uiPrefs = appSettings.UiPreferences;
        if (body.TryGetProperty("uiPreferences", out var uiEl) && uiEl.ValueKind == JsonValueKind.Object)
        {
            var incoming = JsonSerializer.Deserialize<UiPreferencesState>(uiEl.GetRawText(), JsonFormat);
            uiPrefs = new UiPreferencesState(
                incoming?.ExecutionMode ?? uiPrefs?.ExecutionMode,
                incoming?.IncludeHistory ?? uiPrefs?.IncludeHistory,
                incoming?.ShowConstellations ?? uiPrefs?.ShowConstellations);
        }
        appSettings = (appSettings with
        {
            RosterProfiles = profiles,
            CustomCommands = commands,
            UiPreferences = uiPrefs
        }).Normalize();
        dataStore.SaveSettings(appSettings);
        return new { ok = true, settings = appSettings };
    }

    private Dictionary<string, string> LoadCustomPortraits()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string dir = dataStore.PortraitsDirectory;
        if (!Directory.Exists(dir)) return map;
        foreach (string agent in new[] { "gemini", "codex", "dsh", "claude" })
        {
            string file = Path.Combine(dir, $"{agent}.png");
            if (!File.Exists(file)) continue;
            try
            {
                var info = new FileInfo(file);
                if (info.Length == 0 || info.Length > 2 * 1024 * 1024) continue;
                string b64 = Convert.ToBase64String(File.ReadAllBytes(file));
                map[agent] = "data:image/png;base64," + b64;
            }
            catch { }
        }
        return map;
    }

    private object PickCustomPortrait(JsonElement body)
    {
        string agent = (GetString(body, "agent") ?? "").Trim().ToLowerInvariant();
        if (agent is not ("gemini" or "codex" or "dsh" or "claude"))
            return new { ok = false, status = "无效的成员标识。" };
        if (windowReport is not null)
            return new { ok = false, status = "自检模式不弹出本地文件对话框。" };

        using var picker = new OpenFileDialog
        {
            Title = $"选择 {TrayHost.AgentDisplayName(agent)} 的自定义立绘图片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return new { ok = false };

        try
        {
            var fileInfo = new FileInfo(picker.FileName);
            if (fileInfo.Length == 0 || fileInfo.Length > 12 * 1024 * 1024)
                return new { ok = false, status = "图片文件过大（上限 12 MB）或为空。" };

            using var source = Image.FromFile(picker.FileName);
            const int maxSide = 640;
            double ratio = Math.Min(1.0, Math.Min((double)maxSide / source.Width, (double)maxSide / source.Height));
            int tw = Math.Max(1, (int)Math.Round(source.Width * ratio));
            int th = Math.Max(1, (int)Math.Round(source.Height * ratio));

            using var resized = new Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.DrawImage(source, 0, 0, tw, th);
            }

            Directory.CreateDirectory(dataStore.PortraitsDirectory);
            string dest = Path.Combine(dataStore.PortraitsDirectory, $"{agent}.png");
            using var ms = new MemoryStream();
            resized.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            byte[] bytes = ms.ToArray();
            File.WriteAllBytes(dest, bytes);
            return new
            {
                ok = true,
                agent,
                dataUrl = "data:image/png;base64," + Convert.ToBase64String(bytes),
                status = $"已更新 {TrayHost.AgentDisplayName(agent)} 的本地自定义立绘。"
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("Portrait", $"读取或转换自定义立绘失败: {ex.Message}");
            return new { ok = false, status = "无法解析该图片文件，请选择有效的 PNG/JPG 图片。" };
        }
    }

    private object ResetCustomPortrait(JsonElement body)
    {
        string agent = (GetString(body, "agent") ?? "").Trim().ToLowerInvariant();
        if (agent is not ("gemini" or "codex" or "dsh" or "claude"))
            return new { ok = false, status = "无效的成员标识。" };
        string dest = Path.Combine(dataStore.PortraitsDirectory, $"{agent}.png");
        try
        {
            if (File.Exists(dest)) File.Delete(dest);
            return new { ok = true, agent, status = $"已恢复 {TrayHost.AgentDisplayName(agent)} 的默认立绘。" };
        }
        catch (Exception ex)
        {
            AppLog.Warn("Portrait", $"恢复默认立绘失败: {ex.Message}");
            return new { ok = false, status = "无法删除自定义立绘文件，请稍后重试。" };
        }
    }

    private void NotifyCliFinishedOnUi(string agent, CliRunResult result)
    {
        if (trayHost is null || IsDisposed || Disposing || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() => trayHost.NotifyCliFinished(agent, result));
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void EmitCliStream(string runId, string stream, string chunk)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        string payload = JsonSerializer.Serialize(new { @event = "cliStream", runId, stream, chunk }, JsonFormat);
        try
        {
            BeginInvoke(() =>
            {
                if (CanReply()) browser.CoreWebView2.PostWebMessageAsJson(payload);
            });
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private object CopyTextToClipboard(string? text)
    {
        if (text is null) return new { ok = false, status = "没有可复制的内容。" };
        if (text.Length > 256_000) return new { ok = false, status = "文本超过复制上限。" };
        try
        {
            if (windowReport is null)
                Clipboard.SetDataObject(text, true, 4, 50);
            return new { ok = true };
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            AppLog.Warn("Clipboard", $"复制文本失败: {ex.Message}");
            return new { ok = false, status = "系统剪贴板暂时不可用。" };
        }
    }

    private bool CancelCliRun(string runId)
    {
        if (windowReport is not null && mockRunCancels.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            return true;
        }
        return cli.Cancel(runId);
    }

    private async Task<CliRunResult> RunControlledMockCliAsync(
        string runId, string agent, string prompt, string? folder, string? sessionId, bool enableSession)
    {
        if (ControlledLoopReply(agent, prompt, folder) is { } loopReply) return loopReply;
        if (prompt.Contains("模拟失败", StringComparison.Ordinal))
        {
            await Task.Delay(20);
            return new CliRunResult(false, "", "测试 CLI 模拟执行失败（无输出）", 1, 20, false, false, false);
        }

        // 受控竞技代码写入（仅在 --check-window 临时 fixture 的 -tetra-arena 隔离目录中生效）
        if (prompt.Contains("[MOCK_ARENA_WRITE]", StringComparison.Ordinal) &&
            gitFixture is not null &&
            !string.IsNullOrWhiteSpace(folder) &&
            GitProjectBridge.IsSafeArenaWorktreePath(gitFixture, folder) &&
            Directory.Exists(folder))
        {
            string marker = agent == "codex" ? "PASS_SOLUTION_CODEX" : $"FAIL_SOLUTION_{agent.ToUpperInvariant()}";
            string targetFile = Path.Combine(folder, "arena_solution.txt");
            await File.WriteAllTextAsync(targetFile, $"agent={agent}\nstatus={marker}\n", new System.Text.UTF8Encoding(false));
            string reply = $"[受控竞技写入·{PipelineEngine.AgentName(agent)}] 已写入 arena_solution.txt ({marker})";
            EmitCliStream(runId, "stdout", reply);
            await Task.Delay(25);
            return new CliRunResult(true, reply, "受控竞技成员已完成写入。", 0, 25, false, false, false);
        }

        // 受控竞技评审：依据提示中的统一测试与 Diff 摘要输出受控评审结论
        if (prompt.Contains("[隔离竞技评审]", StringComparison.Ordinal))
        {
            bool codexPassed = prompt.Contains("大白龙", StringComparison.Ordinal) && prompt.Contains("PASS_SOLUTION_CODEX", StringComparison.Ordinal);
            string verdict = codexPassed
                ? $"[受控评审·{PipelineEngine.AgentName(agent)}] 综合统一测试与并排 Diff，大白龙方案通过统一测试且改动最小，建议采纳大白龙方案。"
                : $"[受控评审·{PipelineEngine.AgentName(agent)}] 已完成各竞技方案的测试结果与 Diff 对比评审。";
            EmitCliStream(runId, "stdout", verdict);
            await Task.Delay(25);
            return new CliRunResult(true, verdict, "受控评审已完成。", 0, 25, false, false, false);
        }

        // 受控一次失败令牌：用于验证流水线失败后原地重试（首次失败，第二次成功）
        var failOnceMatch = System.Text.RegularExpressions.Regex.Match(prompt, @"\[MOCK_FAIL_ONCE:([A-Za-z0-9_-]{1,40})\]");
        if (failOnceMatch.Success)
        {
            string token = failOnceMatch.Groups[1].Value;
            if (mockFailedOnceTokens.TryAdd(token, 1))
            {
                await Task.Delay(25);
                return new CliRunResult(false, "", $"受控模拟单次失败（{token}），可点击重试继续。", 1, 25, false, false, false);
            }
        }

        // 受控慢任务：用于验证流水线或单步运行中途取消
        if (prompt.Contains("[MOCK_SLOW]", StringComparison.Ordinal))
        {
            using var cts = new CancellationTokenSource();
            mockRunCancels[runId] = cts;
            var watch = Stopwatch.StartNew();
            try
            {
                EmitCliStream(runId, "stdout", $"[{agent}] 正在执行受控慢任务…");
                for (int i = 0; i < 60; i++)
                    await Task.Delay(100, cts.Token);
                return new CliRunResult(true, $"[{agent}] 受控慢任务完成", "测试 CLI 已完成。", 0, watch.ElapsedMilliseconds, false, false, false);
            }
            catch (OperationCanceledException)
            {
                return new CliRunResult(false, $"[{agent}] 正在执行受控慢任务…", "已手动中止任务。", -1, watch.ElapsedMilliseconds, true, false, false);
            }
            finally
            {
                mockRunCancels.TryRemove(runId, out _);
            }
        }

        // 受控四体圆桌辩论：按成员角色返回明确立场标签，供投票汇总端到端验证
        if (prompt.Contains("[四体圆桌辩论", StringComparison.Ordinal))
        {
            string stance = agent switch
            {
                "codex" => "落地快且易测试，建议先推进。[立场: 赞成]",
                "dsh" => "需防边界与迁移风险，暂不建议直接全量替换。[立场: 反对]",
                "claude" => "可采用渐进双写策略控制风险。[立场: 保留]",
                _ => "综合三方观点，建议先小步灰度验证再切换。[立场: 赞成]"
            };
            string reply = $"[受控圆桌·{PipelineEngine.AgentName(agent)}] {stance}";
            EmitCliStream(runId, "stdout", reply);
            await Task.Delay(25);
            return new CliRunResult(true, reply, "受控圆桌发言已完成。", 0, 25, false, false, false);
        }

        // 流水线受控模拟成员：回显接收到的前序步骤标记与人工交接说明，便于客观断言完整上下文传递
        if (prompt.Contains("[多成员接力流水线", StringComparison.Ordinal))
        {
            var stepMatch = System.Text.RegularExpressions.Regex.Match(prompt, @"第\s*(\d+)/(\d+)\s*步");
            string stepNum = stepMatch.Success ? stepMatch.Groups[1].Value : "1";
            var seenTokens = System.Text.RegularExpressions.Regex.Matches(prompt, @"CTX_STEP_\d+:[a-z]+")
                .Select(m => m.Value).Distinct(StringComparer.Ordinal).ToList();
            string noteEcho = "";
            var noteIdx = prompt.IndexOf("[人工交接补充说明]", StringComparison.Ordinal);
            if (noteIdx >= 0)
            {
                var lines = prompt[(noteIdx + "[人工交接补充说明]".Length)..]
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => !l.StartsWith("请基于以上", StringComparison.Ordinal))
                    .Take(2);
                string joined = string.Join(" ", lines);
                if (!string.IsNullOrWhiteSpace(joined)) noteEcho = $" | 收到交接补充={joined}";
            }
            string reply = $"[受控模拟·第{stepNum}步·{PipelineEngine.AgentName(agent)}] 已完成本步输出 CTX_STEP_{stepNum}:{agent}" +
                (seenTokens.Count > 0 ? $" | 继承前序上下文={string.Join(",", seenTokens)}" : "") +
                noteEcho;
            EmitCliStream(runId, "stdout", reply);
            await Task.Delay(30);
            return new CliRunResult(true, reply, "测试 CLI 已完成，回执已自动录入。", 0, 30, false, false, false);
        }

        // 自检模式下不调用真实外部模型，通过受控流式回执验证前后端完整闭环
        EmitCliStream(runId, "stdout", "CLI 测试回执（只读）");
        await Task.Delay(30);
        string? mockSession = (enableSession || !string.IsNullOrWhiteSpace(sessionId))
            ? (string.IsNullOrWhiteSpace(sessionId) ? $"sess-{agent}-test01" : sessionId)
            : null;
        return new CliRunResult(true, "CLI 测试回执（只读）", "测试 CLI 已完成，回执已自动录入。", 0, 30, false, false, false, mockSession);
    }

    private HandoffReply Handoff(JsonElement body)
    {
        string agent = GetString(body, "agent") ?? "";
        string? draft = GetString(body, "draft");
        if (windowReport is null) return bridge.Open(agent, draft);
        // Use a controlled reply during the UI test. No external desktop app is launched.
        if (agent is ("gemini" or "codex" or "dsh" or "claude") &&
            draft is not null &&
            (draft.Contains("[多成员接力流水线", StringComparison.Ordinal) ||
             draft.Contains("[隔离竞技评审]", StringComparison.Ordinal) ||
             draft.Contains("[四体圆桌辩论", StringComparison.Ordinal)))
        {
            return new(true, "受控桌面交接已就绪（未启动外部客户端）", "draft");
        }
        if (agent == "dot")
        {
            return new(true, string.IsNullOrWhiteSpace(draft)
                ? "已请求打开 ChatGPT 桌面端（自检模拟）。"
                : "已交给 ChatGPT 桌面端打开 Dot 草稿（自检模拟）。", "draft");
        }
        return agent == "codex" && draft == "镜头 A+B & 光线"
            ? new(true, "联调回执", "draft")
            : new(false, "测试交接内容不匹配。", "");
    }

    private object ChooseProjectFolder(string? current, bool worktreeParent)
    {
        if (windowReport is not null)
        {
            string reportFolder = Path.GetDirectoryName(Path.GetFullPath(windowReport))!;
            string folder = gitFixture is null ? reportFolder :
                worktreeParent ? Path.GetDirectoryName(gitFixture)! : gitFixture;
            return new { ok = true, folder, status = "已选择文件夹。" };
        }
        using var picker = new FolderBrowserDialog
        {
            Description = worktreeParent ? "选择新 Worktree 的上级文件夹" : "选择 TETRA 项目文件夹",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (IsExistingFolder(current)) picker.SelectedPath = current!;
        return picker.ShowDialog(this) == DialogResult.OK
            ? new { ok = true, folder = picker.SelectedPath, status = "已关联文件夹。" }
            : new { ok = false };
    }

    private object OpenProjectFolder(string? folder)
    {
        if (!IsExistingFolder(folder))
            return new { ok = false, status = "找不到此文件夹，请重新关联。" };
        try
        {
            if (windowReport is null)
                using (Process.Start(new ProcessStartInfo(folder!) { UseShellExecute = true })) { }
            return new { ok = true };
        }
        catch (Win32Exception)
        {
            return new { ok = false, status = "无法打开文件夹，请检查访问权限。" };
        }
    }

    private object LoadWorkspace()
    {
        string? raw = dataStore.LoadWorkspaceJson();
        return raw is null
            ? new { ok = true, found = false, dataDir = dataStore.DataRoot }
            : new { ok = true, found = true, recovered = dataStore.UsedBackup, data = raw, dataDir = dataStore.DataRoot };
    }

    private object SaveWorkspace(JsonElement body)
    {
        string? raw = GetString(body, "data");
        if (string.IsNullOrWhiteSpace(raw)) return new { ok = false, status = "缺少工作区数据。" };
        long revision = body.TryGetProperty("revision", out var revEl) && revEl.ValueKind == JsonValueKind.Number && revEl.TryGetInt64(out long r)
            ? r : 0;
        if (revision > 0 && revision < lastSavedWorkspaceRevision)
            return new { ok = false, skipped = true, status = "工作区版本过旧，未写入磁盘。" };
        var (ok, status) = dataStore.SaveWorkspaceJson(raw);
        if (ok && revision > lastSavedWorkspaceRevision)
            lastSavedWorkspaceRevision = revision;
        return new { ok, status };
    }

    private object ExportWorkspace(JsonElement body)
    {
        string? raw = GetString(body, "data");
        if (string.IsNullOrWhiteSpace(raw)) return new { ok = false, status = "缺少工作区数据。" };
        using var picker = new SaveFileDialog
        {
            Title = "导出 TETRA 工作区备份",
            Filter = "TETRA 备份文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = "json",
            FileName = $"tetra-workspace-{DateTime.Now:yyyyMMdd}.json",
            OverwritePrompt = true
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return new { ok = false };
        var (ok, status) = dataStore.ExportWorkspaceToFile(raw, picker.FileName, appSettings);
        return new { ok, status };
    }

    private object ImportWorkspace()
    {
        using var picker = new OpenFileDialog
        {
            Title = "导入 TETRA 工作区备份",
            Filter = "TETRA 备份文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return new { ok = false };
        var (ok, data, importedPrefs, status) = dataStore.ImportWorkspaceWithPreferencesFromFile(picker.FileName);
        if (ok && importedPrefs is not null)
        {
            appSettings = (appSettings with
            {
                RosterProfiles = importedPrefs.RosterProfiles ?? appSettings.RosterProfiles,
                CustomCommands = importedPrefs.CustomCommands ?? appSettings.CustomCommands,
                UiPreferences = importedPrefs.UiPreferences ?? appSettings.UiPreferences
            }).Normalize();
            dataStore.SaveSettings(appSettings);
        }
        return new { ok, data, settings = appSettings, status };
    }

    private static bool IsExistingFolder(string? path) =>
        path is not null && Path.IsPathFullyQualified(path) && Directory.Exists(path);

    private static string? GetString(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}





