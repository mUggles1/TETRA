using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

internal sealed record WindowBoundsState(int X, int Y, int Width, int Height, bool Maximized);

internal sealed record RosterProfileOverride(
    string? Role = null,
    string? Species = null,
    string? Personality = null,
    string? Skills = null,
    string? Quote = null);

internal sealed record CustomSlashCommandItem(
    string Cmd = "",
    string? Desc = null,
    string Template = "");

internal sealed record UiPreferencesState(
    string? ExecutionMode = null,
    bool? IncludeHistory = null,
    bool? ShowConstellations = null);

internal sealed record AppSettingsState(
    bool MinimizeToTray = true,
    int CliTimeoutSeconds = AppSettingsState.DefaultTimeoutSeconds,
    Dictionary<string, string>? AgentModels = null,
    Dictionary<string, RosterProfileOverride>? RosterProfiles = null,
    List<CustomSlashCommandItem>? CustomCommands = null,
    UiPreferencesState? UiPreferences = null)
{
    public const int MinTimeoutSeconds = 30;
    public const int MaxTimeoutSeconds = 600;
    public const int DefaultTimeoutSeconds = 180;

    public AppSettingsState Normalize()
    {
        int timeout = Math.Clamp(
            CliTimeoutSeconds <= 0 ? DefaultTimeoutSeconds : CliTimeoutSeconds,
            MinTimeoutSeconds,
            MaxTimeoutSeconds);
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        if (AgentModels is not null)
        {
            foreach (var (key, value) in AgentModels)
            {
                if (key is not ("gemini" or "codex" or "dsh" or "claude")) continue;
                string trimmed = (value ?? "").Trim();
                if (trimmed.Length > 0 && CliProviderBridge.IsValidModelName(trimmed))
                    models[key] = trimmed;
            }
        }
        Dictionary<string, RosterProfileOverride>? profiles = null;
        if (RosterProfiles is not null)
        {
            var clean = new Dictionary<string, RosterProfileOverride>(StringComparer.Ordinal);
            foreach (var (key, val) in RosterProfiles)
            {
                if (key is not ("gemini" or "codex" or "dsh" or "claude") || val is null) continue;
                var item = new RosterProfileOverride(
                    TrimMax(val.Role, 24),
                    TrimMax(val.Species, 48),
                    TrimMax(val.Personality, 220),
                    TrimMax(val.Skills, 120),
                    TrimMax(val.Quote, 100));
                if (item.Role is not null || item.Species is not null || item.Personality is not null || item.Skills is not null || item.Quote is not null)
                    clean[key] = item;
            }
            if (clean.Count > 0) profiles = clean;
        }
        List<CustomSlashCommandItem>? commands = null;
        if (CustomCommands is not null)
        {
            var clean = new List<CustomSlashCommandItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in CustomCommands)
            {
                if (c is null || clean.Count >= 30) break;
                string rawCmd = (c.Cmd ?? "").Trim().TrimStart('/');
                rawCmd = string.Concat(rawCmd.Where(ch => !char.IsWhiteSpace(ch)));
                string? tpl = TrimMax(c.Template, 500);
                if (rawCmd.Length == 0 || rawCmd.Length > 24 || tpl is null) continue;
                string normalizedCmd = "/" + rawCmd;
                if (!seen.Add(normalizedCmd)) continue;
                clean.Add(new CustomSlashCommandItem(normalizedCmd, TrimMax(c.Desc, 60) ?? "", tpl));
            }
            if (clean.Count > 0) commands = clean;
        }
        UiPreferencesState? uiPrefs = null;
        if (UiPreferences is not null)
        {
            string? mode = UiPreferences.ExecutionMode is "cli" or "app" ? UiPreferences.ExecutionMode : null;
            if (mode is not null || UiPreferences.IncludeHistory.HasValue || UiPreferences.ShowConstellations.HasValue)
                uiPrefs = new UiPreferencesState(mode, UiPreferences.IncludeHistory, UiPreferences.ShowConstellations);
        }
        return new AppSettingsState(MinimizeToTray, timeout, models, profiles, commands, uiPrefs);
    }

    private static string? TrimMax(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string t = value.Trim();
        return t.Length > maxLen ? t[..maxLen] : t;
    }

    public string? GetModelFor(string agentId) =>
        AgentModels is not null && AgentModels.TryGetValue(agentId, out var model) && !string.IsNullOrWhiteSpace(model)
            ? model
            : null;
}

internal sealed class AppDataStore
{
    internal const int MaxWorkspaceBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly object WriteLock = new();

    public string DataRoot { get; }
    public string WebViewDirectory => Path.Combine(DataRoot, "webview");
    public string WorkspaceFile => Path.Combine(DataRoot, "workspace.json");
    public string WindowStateFile => Path.Combine(DataRoot, "window.json");
    public string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public string PortraitsDirectory => Path.Combine(DataRoot, "portraits");

    public AppDataStore(string? dataRootOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(dataRootOverride))
        {
            DataRoot = Path.GetFullPath(dataRootOverride);
        }
        else if (Environment.GetEnvironmentVariable("TETRA_DATA_DIR") is { Length: > 0 } custom)
        {
            DataRoot = Path.GetFullPath(custom);
        }
        else
        {
            DataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TETRA");
        }
    }

    // 首次启动时若新目录尚无 WebView2 数据而旧安装目录存在，则无损复制（保留旧目录作恢复副本）
    public string PrepareWebViewDirectory(string legacyAppBaseDirectory)
    {
        string target = WebViewDirectory;
        string legacy = Path.Combine(legacyAppBaseDirectory, "data", "webview");
        bool targetHasData = Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any();
        if (!targetHasData && Directory.Exists(legacy) && Directory.EnumerateFileSystemEntries(legacy).Any())
        {
            AppLog.Info("Migration", $"检测到旧版 WebView2 数据目录，开始无损复制迁移：{legacy} -> {target}");
            int copied = CopyDirectoryBestEffort(legacy, target);
            AppLog.Info("Migration", $"WebView2 数据目录迁移完成，共复制 {copied} 个文件（旧目录已保留）");
        }
        Directory.CreateDirectory(target);
        return target;
    }

    public bool UsedBackup { get; private set; }
    private string PreviousWorkspace => WorkspaceFile + ".previous";
    private static string? ReadValidWorkspace(string path)
    {
        if (!File.Exists(path)) return null;
        long bytes = new FileInfo(path).Length;
        if (bytes <= 0 || bytes > MaxWorkspaceBytes) return null;
        return ValidateAndNormalizeWorkspace(File.ReadAllText(path, Encoding.UTF8), out var json, out _) ? json : null;
    }

    public string? LoadWorkspaceJson()
    {
        lock (WriteLock)
        {
            UsedBackup = false;
            foreach (string path in new[] { WorkspaceFile, PreviousWorkspace })
            {
                try
                {
                    var value = ReadValidWorkspace(path);
                    if (value is null) continue;
                    UsedBackup = path == PreviousWorkspace;
                    return value;
                }
                catch (Exception ex) { AppLog.Error("AppDataStore", "无法读取工作区副本", ex); }
            }
            return null;
        }
    }

    public (bool Ok, string Status) SaveWorkspaceJson(string rawJson)
    {
        if (Encoding.UTF8.GetByteCount(rawJson) > MaxWorkspaceBytes)
            return (false, "工作区数据超过 4 MB 上限，无法保存。");
        if (!ValidateAndNormalizeWorkspace(rawJson, out string? normalized, out string error))
            return (false, error);
        try
        {
            lock (WriteLock)
            {
                var previous = ReadValidWorkspace(WorkspaceFile);
                if (previous != null && previous != normalized)
                    AtomicWriteUtf8(PreviousWorkspace, previous);
                AtomicWriteUtf8(WorkspaceFile, normalized!);
            }
            return (true, "已保存工作区。");
        }
        catch (Exception ex)
        {
            AppLog.Error("AppDataStore", "写入 workspace.json 失败", ex);
            return (false, "无法保存本机工作区文件。");
        }
    }

    public (bool Ok, string Status) ExportWorkspaceToFile(string rawJson, string destinationPath, AppSettingsState? preferences = null)
    {
        if (!ValidateAndNormalizeWorkspace(rawJson, out string? normalized, out string error))
            return (false, error);
        try
        {
            string output = normalized!;
            if (preferences is not null)
            {
                var normPrefs = preferences.Normalize();
                if (normPrefs.RosterProfiles is not null || normPrefs.CustomCommands is not null || normPrefs.UiPreferences is not null)
                {
                    using var doc = JsonDocument.Parse(normalized!);
                    var wrapped = new Dictionary<string, object?>
                    {
                        ["projects"] = doc.RootElement.GetProperty("projects"),
                        ["activeId"] = doc.RootElement.GetProperty("activeId").GetString(),
                        ["handoffs"] = doc.RootElement.GetProperty("handoffs"),
                        ["preferences"] = new
                        {
                            rosterProfiles = normPrefs.RosterProfiles,
                            customCommands = normPrefs.CustomCommands,
                            uiPreferences = normPrefs.UiPreferences
                        }
                    };
                    string candidate = JsonSerializer.Serialize(wrapped, CompactJson);
                    if (Encoding.UTF8.GetByteCount(candidate) <= MaxWorkspaceBytes)
                        output = candidate;
                }
            }
            AtomicWriteUtf8(destinationPath, output);
            return (true, "已导出工作区与个性化配置备份。");
        }
        catch (Exception ex)
        {
            AppLog.Error("AppDataStore", $"导出备份失败 ({destinationPath})", ex);
            return (false, "导出失败，请检查目标路径权限。");
        }
    }

    public (bool Ok, string? WorkspaceJson, string Status) ImportWorkspaceFromFile(string sourcePath)
    {
        var (ok, workspaceJson, _, status) = ImportWorkspaceWithPreferencesFromFile(sourcePath);
        return (ok, workspaceJson, status);
    }

    public (bool Ok, string? WorkspaceJson, AppSettingsState? ImportedPreferences, string Status) ImportWorkspaceWithPreferencesFromFile(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath)) return (false, null, null, "找不到选中的备份文件。");
            var info = new FileInfo(sourcePath);
            // Older exports included indentation. Limit input before parsing, then
            // apply the workspace budget to the compact representation.
            if (info.Length == 0 || info.Length > 4L * MaxWorkspaceBytes)
                return (false, null, null, "备份文件为空或超过 16 MiB 读取上限。");
            string raw = File.ReadAllText(sourcePath, Encoding.UTF8);
            if (!ValidateAndNormalizeWorkspace(raw, out string? normalized, out string error))
                return (false, null, null, error);

            AppSettingsState? importedPrefs = TryExtractPreferences(raw);

            // 导入前自动保留当前工作区备份，防止误导入覆盖
            if (File.Exists(WorkspaceFile))
            {
                string backupPath = Path.Combine(DataRoot, "workspace.pre-import.bak.json");
                File.Copy(WorkspaceFile, backupPath, overwrite: true);
            }
            AtomicWriteUtf8(WorkspaceFile, normalized!);
            string note = importedPrefs is not null
                ? "已导入工作区与个性化配置备份（原数据已留存 pre-import 备份）。"
                : "已导入备份并刷新工作区（原数据已留存 pre-import 备份）。";
            return (true, normalized, importedPrefs, note);
        }
        catch (Exception ex)
        {
            AppLog.Error("AppDataStore", $"导入备份失败 ({sourcePath})", ex);
            return (false, null, null, "读取或解析备份文件失败，请确认文件格式有效。");
        }
    }

    private static AppSettingsState? TryExtractPreferences(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("preferences", out var prefEl) ||
                prefEl.ValueKind != JsonValueKind.Object)
                return null;
            var parsed = JsonSerializer.Deserialize<AppSettingsState>(prefEl.GetRawText(), CompactJson);
            return parsed?.Normalize();
        }
        catch
        {
            return null;
        }
    }

    public WindowBoundsState? LoadWindowBounds(Size minimumSize, IEnumerable<Rectangle> workingAreas)
    {
        try
        {
            if (!File.Exists(WindowStateFile)) return null;
            string raw = File.ReadAllText(WindowStateFile, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<WindowBoundsState>(raw, CompactJson);
            if (state is null) return null;
            var rect = new Rectangle(state.X, state.Y, state.Width, state.Height);
            return IsBoundsVisibleOnScreens(rect, minimumSize, workingAreas) ? state : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn("AppDataStore", $"读取窗口状态失败，回退默认居中: {ex.Message}");
            return null;
        }
    }

    public void SaveWindowBounds(WindowBoundsState state)
    {
        try
        {
            string json = JsonSerializer.Serialize(state, PrettyJson);
            AtomicWriteUtf8(WindowStateFile, json);
        }
        catch (Exception ex)
        {
            AppLog.Warn("AppDataStore", $"保存窗口状态失败: {ex.Message}");
        }
    }

    public AppSettingsState LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return new AppSettingsState().Normalize();
            string raw = File.ReadAllText(SettingsFile, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AppSettingsState>(raw, CompactJson);
            return (parsed ?? new AppSettingsState()).Normalize();
        }
        catch (Exception ex)
        {
            AppLog.Warn("AppDataStore", $"读取 settings.json 失败，使用默认设置: {ex.Message}");
            return new AppSettingsState().Normalize();
        }
    }

    public void SaveSettings(AppSettingsState settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings.Normalize(), PrettyJson);
            AtomicWriteUtf8(SettingsFile, json);
        }
        catch (Exception ex)
        {
            AppLog.Warn("AppDataStore", $"保存 settings.json 失败: {ex.Message}");
        }
    }

    internal static bool IsBoundsVisibleOnScreens(Rectangle bounds, Size minimumSize, IEnumerable<Rectangle> workingAreas)
    {
        if (bounds.Width < minimumSize.Width || bounds.Height < minimumSize.Height) return false;
        foreach (var area in workingAreas)
        {
            var overlap = Rectangle.Intersect(bounds, area);
            if (overlap.Width >= 100 && overlap.Height >= 60 && bounds.Top >= area.Top - 12)
                return true;
        }
        return false;
    }

    internal static bool ValidateAndNormalizeWorkspace(string rawJson, out string? normalizedJson, out string error)
    {
        normalizedJson = null;
        error = "备份文件不是有效的 TETRA 工作区 JSON。";
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("projects", out var projectsEl) || projectsEl.ValueKind != JsonValueKind.Array || projectsEl.GetArrayLength() == 0)
            {
                error = "工作区缺少有效的 projects 列表。";
                return false;
            }
            if (!root.TryGetProperty("handoffs", out var handoffsEl) || handoffsEl.ValueKind != JsonValueKind.Array)
            {
                error = "工作区缺少有效的 handoffs 列表。";
                return false;
            }
            var projectIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in projectsEl.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object ||
                    !p.TryGetProperty("id", out var pid) || pid.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pid.GetString()) ||
                    !p.TryGetProperty("name", out var pname) || pname.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pname.GetString()))
                {
                    error = "projects 中包含缺少 id 或 name 的无效项。";
                    return false;
                }
                projectIds.Add(pid.GetString()!);
            }
            foreach (var h in handoffsEl.EnumerateArray())
            {
                if (h.ValueKind != JsonValueKind.Object ||
                    !h.TryGetProperty("id", out var hid) || hid.ValueKind != JsonValueKind.String ||
                    !h.TryGetProperty("task", out var htask) || htask.ValueKind != JsonValueKind.String ||
                    !h.TryGetProperty("agent", out var hagent) || hagent.ValueKind != JsonValueKind.String)
                {
                    error = "handoffs 中包含格式无效的记录。";
                    return false;
                }
            }
            string? activeId = root.TryGetProperty("activeId", out var aid) && aid.ValueKind == JsonValueKind.String
                ? aid.GetString() : null;
            if (activeId is null || !projectIds.Contains(activeId))
                activeId = projectsEl[0].GetProperty("id").GetString()!;

            var normalized = new Dictionary<string, object?>
            {
                ["projects"] = projectsEl,
                ["activeId"] = activeId,
                ["handoffs"] = handoffsEl
            };
            normalizedJson = JsonSerializer.Serialize(normalized, CompactJson);
            if (Encoding.UTF8.GetByteCount(normalizedJson) > MaxWorkspaceBytes)
            {
                normalizedJson = null;
                error = "工作区超过 4 MiB 上限，请清理历史记录。";
                return false;
            }
            error = "";
            return true;
        }
        catch (JsonException)
        {
            error = "JSON 语法错误，无法解析工作区数据。";
            return false;
        }
    }

    private static void AtomicWriteUtf8(string path, string content)
    {
        lock (WriteLock)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }
    }

    private static int CopyDirectoryBestEffort(string sourceDir, string destinationDir)
    {
        int count = 0;
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            try
            {
                File.Copy(file, destFile, overwrite: false);
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn("Migration", $"跳过无法复制的文件 {file}: {ex.Message}");
            }
        }
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            string destSub = Path.Combine(destinationDir, Path.GetFileName(subDir));
            count += CopyDirectoryBestEffort(subDir, destSub);
        }
        return count;
    }
}
