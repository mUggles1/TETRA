using System.Runtime.InteropServices;

internal sealed record TrayNotification(string Title, string Body, ToolTipIcon Icon);

internal sealed class TrayHost : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const int HotKeyId = 0x5454;
    private const uint ModAlt = 0x0001;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private readonly Form form;
    private readonly NotifyIcon notifyIcon;
    private readonly ContextMenuStrip menu;
    private readonly Font boldMenuFont;
    private readonly ToolStripMenuItem minimizeToTrayItem;
    private readonly Action<bool> onMinimizeToTrayChanged;
    private readonly Action onOpenConnections;
    private readonly Action onRequestExit;
    private readonly Action onSaveBounds;
    private bool minimizeToTray;
    private bool hotKeyRegistered;
    private bool minimizedHintShown;
    private bool disposed;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public bool MinimizeToTray => minimizeToTray;

    public TrayHost(
        Form form,
        bool initialMinimizeToTray,
        Action<bool> onMinimizeToTrayChanged,
        Action onOpenConnections,
        Action onRequestExit,
        Action onSaveBounds)
    {
        this.form = form;
        minimizeToTray = initialMinimizeToTray;
        this.onMinimizeToTrayChanged = onMinimizeToTrayChanged;
        this.onOpenConnections = onOpenConnections;
        this.onRequestExit = onRequestExit;
        this.onSaveBounds = onSaveBounds;

        menu = new ContextMenuStrip { ShowImageMargin = true };
        boldMenuFont = new Font(menu.Font, FontStyle.Bold);

        var toggleItem = new ToolStripMenuItem("显示 / 隐藏 TETRA (&T)")
        {
            ShortcutKeyDisplayString = "Alt+Shift+T",
            Font = boldMenuFont
        };
        toggleItem.Click += (_, _) => ToggleWindowVisibility();

        var connectionsItem = new ToolStripMenuItem("桌面连接状态 (&C)");
        connectionsItem.Click += (_, _) =>
        {
            ShowAndActivate();
            this.onOpenConnections();
        };

        minimizeToTrayItem = new ToolStripMenuItem("关闭按钮最小化到托盘")
        {
            CheckOnClick = true,
            Checked = minimizeToTray
        };
        minimizeToTrayItem.CheckedChanged += (_, _) =>
        {
            minimizeToTray = minimizeToTrayItem.Checked;
            this.onMinimizeToTrayChanged(minimizeToTray);
        };

        var exitItem = new ToolStripMenuItem("退出 TETRA (&X)");
        exitItem.Click += (_, _) => this.onRequestExit();

        menu.Items.Add(toggleItem);
        menu.Items.Add(connectionsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(minimizeToTrayItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        notifyIcon = new NotifyIcon
        {
            Icon = form.Icon ?? SystemIcons.Application,
            Text = "TETRA 指挥台 (Alt+Shift+T)",
            ContextMenuStrip = menu,
            Visible = true
        };
        notifyIcon.DoubleClick += (_, _) => ToggleWindowVisibility();
        notifyIcon.BalloonTipClicked += (_, _) => ShowAndActivate();
    }

    public void RegisterGlobalHotKey()
    {
        if (disposed || !form.IsHandleCreated) return;
        UnregisterGlobalHotKey();
        hotKeyRegistered = RegisterHotKey(
            form.Handle,
            HotKeyId,
            ModAlt | ModShift | ModNoRepeat,
            (uint)Keys.T);
        if (hotKeyRegistered)
        {
            AppLog.Info("TrayHost", "已注册全局快捷键 Alt+Shift+T");
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            AppLog.Warn("TrayHost", $"注册全局快捷键 Alt+Shift+T 失败（可能已被其他程序占用，Win32={err}）");
        }
    }

    public void UnregisterGlobalHotKey()
    {
        if (!hotKeyRegistered) return;
        hotKeyRegistered = false;
        if (form.IsHandleCreated)
        {
            try { UnregisterHotKey(form.Handle, HotKeyId); } catch { }
        }
    }

    public bool HandleWndProc(Message message)
    {
        if (disposed || message.Msg != WmHotKey || message.WParam != (IntPtr)HotKeyId) return false;
        ToggleWindowVisibility();
        return true;
    }

    public void ToggleWindowVisibility()
    {
        if (disposed) return;
        bool isActiveForeground = form.Visible &&
            form.WindowState != FormWindowState.Minimized &&
            GetForegroundWindow() == form.Handle;
        if (isActiveForeground)
        {
            HideToTray(showHint: false);
        }
        else
        {
            ShowAndActivate();
        }
    }

    public void ShowAndActivate()
    {
        if (disposed) return;
        if (!form.Visible) form.Show();
        if (form.WindowState == FormWindowState.Minimized)
            form.WindowState = FormWindowState.Normal;
        form.BringToFront();
        form.Activate();
        if (form.IsHandleCreated) SetForegroundWindow(form.Handle);
    }

    public void HideToTray(bool showHint)
    {
        if (disposed) return;
        onSaveBounds();
        form.Hide();
        if (showHint) NotifyMinimizedOnce();
    }

    public void NotifyMinimizedOnce()
    {
        if (disposed || minimizedHintShown) return;
        minimizedHintShown = true;
        try
        {
            notifyIcon.ShowBalloonTip(
                3500,
                "TETRA 已转入系统托盘",
                "按 Alt+Shift+T 可随时呼出窗口，右键托盘图标可彻底退出。",
                ToolTipIcon.Info);
        }
        catch { }
    }

    public void NotifyCliFinished(string agentId, CliRunResult result)
    {
        if (disposed || !form.IsHandleCreated) return;
        bool isBackground = !form.Visible ||
            form.WindowState == FormWindowState.Minimized ||
            GetForegroundWindow() != form.Handle;
        if (!isBackground) return;

        var notice = BuildCliNotification(
            agentId,
            result.Ok,
            result.Cancelled,
            result.TimedOut,
            result.DurationMs,
            result.Output,
            result.Status);
        if (notice is null) return;

        try
        {
            notifyIcon.ShowBalloonTip(4500, notice.Title, notice.Body, notice.Icon);
        }
        catch (Exception ex)
        {
            AppLog.Warn("TrayHost", $"弹出系统通知失败: {ex.Message}");
        }
    }

    internal static TrayNotification? BuildCliNotification(
        string agentId,
        bool ok,
        bool cancelled,
        bool timedOut,
        long durationMs,
        string? output,
        string? status)
    {
        if (cancelled) return null;
        string name = AgentDisplayName(agentId);
        double seconds = Math.Max(0.1, durationMs / 1000.0);
        string summary = CompactExcerpt(ok ? output : (status ?? output), 96);

        if (ok)
        {
            string body = string.IsNullOrEmpty(summary) ? "执行已完成，点击查看完整回执。" : summary;
            return new TrayNotification($"{name} 已完成 ({seconds:0.0}s)", body, ToolTipIcon.Info);
        }
        if (timedOut)
        {
            string body = string.IsNullOrEmpty(summary) ? "任务执行超时，点击返回窗口查看。" : summary;
            return new TrayNotification($"{name} 执行超时", body, ToolTipIcon.Warning);
        }
        string failBody = string.IsNullOrEmpty(summary) ? "任务执行失败，点击返回窗口查看详情。" : summary;
        return new TrayNotification($"{name} 执行失败", failBody, ToolTipIcon.Error);
    }

    internal static string AgentDisplayName(string agentId) => agentId switch
    {
        "gemini" => "哈基米",
        "codex" => "大白龙",
        "dsh" => "大肥鱼",
        "claude" => "大小姐",
        _ => string.IsNullOrWhiteSpace(agentId) ? "TETRA 成员" : agentId
    };

    internal static string CompactExcerpt(string? raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0) return "";
        var collapsed = string.Join(" ", raw
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxChars) return collapsed;
        return collapsed[..(maxChars - 1)] + "…";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        UnregisterGlobalHotKey();
        try
        {
            notifyIcon.Visible = false;
            notifyIcon.Dispose();
        }
        catch { }
        try { menu.Dispose(); } catch { }
        try { boldMenuFont.Dispose(); } catch { }
    }
}
