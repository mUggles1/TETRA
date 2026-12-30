using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

internal sealed record HandoffReply(bool Ok, string Status, string Mode);
internal sealed record DesktopProvider(string Id, string Name, string AppName, string Scheme, string? DraftUri, string OpenUri, string? AppId = null);
internal sealed record ConnectionStatus(string Id, string Name, string AppName, bool Found, string Mode);

internal interface IProviderBridge
{
    IReadOnlyList<ConnectionStatus> Inspect();
    HandoffReply Open(string id, string? draft);
}

internal sealed class DesktopProviderBridge : IProviderBridge
{
    private static readonly DesktopProvider[] Providers =
    [
        new("gemini", "哈基米", "Antigravity", "antigravity", "antigravity://open?prompt=", "antigravity://open", "electron.app.Antigravity"),
        new("codex", "大白龙", "Codex Desktop", "codex", "codex://threads/new?prompt=", "codex://threads/new", "OpenAI.Codex_2p2nqsd0c76g0!App"),
        new("dsh", "大肥鱼", "DeepSeek Harness", "dsh", null, "dsh://open", "com.deepseek.dsh"),
        new("claude", "大小姐", "Claude Desktop", "claude", "claude://code/new?q=", "claude://code/new", "AnthropicPBC.Claude_fnn82j28hfe8t!Claude"),
    ];
    private static readonly DesktopProvider DotProvider =
        new("dot", "Dot", "ChatGPT 桌面端", "codex", "codex://threads/new?prompt=", "codex://threads/new", "OpenAI.Codex_2p2nqsd0c76g0!App");
    private readonly Func<string, bool> protocolExists;
    private readonly Func<string, bool>? customAppExists;
    private readonly Action<string> launchUri;
    private readonly Action<string> launchApp;
    private readonly Action<string> copyDraft;

    public DesktopProviderBridge() : this(
        RegisteredProtocol, null, UriStart, ShellAppStart,
        value => Clipboard.SetDataObject(value, true, 4, 50)) { }
    internal DesktopProviderBridge(Func<string, bool> protocolExists, Func<string, bool>? appExists,
        Action<string> launchUri, Action<string> launchApp, Action<string> copyDraft)
    {
        this.protocolExists = protocolExists;
        this.customAppExists = appExists;
        this.launchUri = launchUri;
        this.launchApp = launchApp;
        this.copyDraft = copyDraft;
    }

    public IReadOnlyList<ConnectionStatus> Inspect()
    {
        using var apps = customAppExists is null ? new AppsFolderLookup() : null;
        Func<string, bool> hasApp = customAppExists ?? apps!.Contains;
        return Providers.Select(provider =>
        {
            bool route = HasProtocol(provider, hasApp);
            bool app = provider.AppId is not null && hasApp(provider.AppId);
            return new ConnectionStatus(provider.Id, provider.Name, provider.AppName,
                route || app, route && provider.DraftUri is not null ? "draft" : "clipboard");
        }).ToArray();
    }

    public HandoffReply Open(string id, string? draft)
    {
        var provider = string.Equals(id, "dot", StringComparison.Ordinal)
            ? DotProvider
            : Providers.SingleOrDefault(item => item.Id == id);
        if (provider is null) return new(false, "无法识别成员。", "");
        draft = string.IsNullOrWhiteSpace(draft) ? null : draft;
        if (draft?.Length > 4000) return new(false, "任务超过 4000 字，请分段交接。", "");
        try
        {
            using var apps = customAppExists is null ? new AppsFolderLookup() : null;
            Func<string, bool> hasApp = customAppExists ?? apps!.Contains;
            var route = HasProtocol(provider, hasApp);
            var installed = provider.AppId is not null && hasApp(provider.AppId);
            if (!route && !installed) return new(false, "未找到 " + provider.AppName + " 的桌面入口。", "");
            if (route && provider.DraftUri is not null && !string.IsNullOrWhiteSpace(draft))
            {
                string fullUri = provider.DraftUri + Uri.EscapeDataString(draft);
                // Windows ShellExecute URI 长度受限，超长任务平滑降级为剪贴板交接
                if (draft.Length <= 1500 && fullUri.Length <= 2000)
                {
                    launchUri(fullUri);
                    return new(true, "已交给 " + provider.AppName + " 打开草稿，请在客户端确认发送。", "draft");
                }
            }
            if (!string.IsNullOrWhiteSpace(draft)) copyDraft(draft);
            if (route) launchUri(provider.OpenUri);
            else if (provider.AppId is not null) launchApp(provider.AppId);
            return draft is not null
                ? new(true, "已复制任务并唤醒 " + provider.AppName + "，请在客户端粘贴后发送。", "clipboard")
                : new(true, "已请求打开 " + provider.AppName + "。", "open");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ExternalException or InvalidOperationException or UriFormatException)
        {
            AppLog.Warn("DesktopBridge", $"打开桌面入口失败 ({id}): {ex.Message}");
            return new(false, "Windows 未能打开对应桌面入口，请检查系统关联。", "");
        }
    }

    private bool HasProtocol(DesktopProvider provider, Func<string, bool> hasApp) =>
        protocolExists(provider.Scheme) ||
        (provider.Id is ("codex" or "dot") && provider.AppId is not null && hasApp(provider.AppId));

    private static bool RegisteredProtocol(string scheme)
    {
        using var route = Registry.ClassesRoot.OpenSubKey(scheme);
        return route?.GetValueNames().Contains("URL Protocol", StringComparer.OrdinalIgnoreCase) == true;
    }

    // 单次扫描复用同一个 Shell.Application COM 实例，避免对每个成员重复创建
    private sealed class AppsFolderLookup : IDisposable
    {
        private object? shell;
        private object? folder;
        private bool initialized;

        public bool Contains(string appId)
        {
            try
            {
                if (!initialized)
                {
                    initialized = true;
                    var type = Type.GetTypeFromProgID("Shell.Application");
                    if (type is not null)
                    {
                        shell = Activator.CreateInstance(type);
                        if (shell is not null)
                        {
                            dynamic s = shell;
                            folder = s.NameSpace("shell:AppsFolder");
                        }
                    }
                }
                if (folder is null) return false;
                dynamic f = folder;
                return f.ParseName(appId) is not null;
            }
            catch (COMException) { return false; }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
        }

        public void Dispose()
        {
            if (folder is not null && Marshal.IsComObject(folder)) Marshal.ReleaseComObject(folder);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            folder = null;
            shell = null;
        }
    }

    private static void UriStart(string uri)
    {
        using var result = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    private static void ShellAppStart(string appId)
    {
        var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        start.ArgumentList.Add("shell:AppsFolder\\" + appId);
        using var result = Process.Start(start);
    }
}

// Reserved contract. The desktop release does not construct or invoke a command-line provider.
internal sealed class DisabledCliBridge : IProviderBridge
{
    public IReadOnlyList<ConnectionStatus> Inspect() => [];
    public HandoffReply Open(string id, string? draft) => new(false, "CLI 接入暂未启用。", "");
}


