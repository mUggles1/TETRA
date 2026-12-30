using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record RuleFileStatus(
    string FileName,
    bool Exists,
    int Length,
    string? Hash,
    string? UpdatedAt);

internal sealed record RulesInspectResult(
    bool Ok,
    string Status,
    string? Folder,
    bool AllSynced,
    string Content,
    string? SourceFile,
    IReadOnlyList<RuleFileStatus> Files);

internal sealed record McpServerEntry(
    string Name,
    string Transport,
    string EndpointSummary,
    bool Enabled,
    string Scope);

internal sealed record AgentMcpSummary(
    string Id,
    string Name,
    string SourceHint,
    IReadOnlyList<McpServerEntry> Servers);

internal sealed record McpInspectResult(
    bool Ok,
    IReadOnlyList<AgentMcpSummary> Agents,
    IReadOnlyList<McpServerEntry> ProjectServers);

internal sealed class RulesMcpBridge
{
    public static readonly string[] AllowedRuleFiles = ["AGENTS.md", "CLAUDE.md", "GEMINI.md"];
    private static readonly HashSet<string> AllowedSet = new(AllowedRuleFiles, StringComparer.OrdinalIgnoreCase);
    private const int MaxRuleChars = 256_000;
    private static readonly Regex TomlSectionRegex = new(@"^\s*\[([^\]]+)\]\s*(?:#.*)?$", RegexOptions.Compiled);
    private static readonly Regex TomlKvRegex = new(@"^\s*([A-Za-z0-9_-]+)\s*=\s*(.+?)\s*$", RegexOptions.Compiled);

    private readonly string userProfile;
    private readonly string backupRoot;

    public RulesMcpBridge(string? userProfileOverride = null, string? backupRootOverride = null)
    {
        userProfile = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userProfileOverride);
        backupRoot = string.IsNullOrWhiteSpace(backupRootOverride)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TETRA", "rules-backups")
            : Path.GetFullPath(backupRootOverride);
    }

    public RulesInspectResult InspectRules(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            return new(false, "请先为当前项目关联本地文件夹，再查看或同步项目规则。", null, false, "", null, []);

        var statuses = new List<RuleFileStatus>(AllowedRuleFiles.Length);
        string? primaryContent = null;
        string? sourceFile = null;
        var hashes = new HashSet<string>(StringComparer.Ordinal);

        foreach (string name in AllowedRuleFiles)
        {
            string full = Path.Combine(folder, name);
            if (!File.Exists(full))
            {
                statuses.Add(new RuleFileStatus(name, false, 0, null, null));
                continue;
            }
            try
            {
                var info = new FileInfo(full);
                if (info.Length > MaxRuleChars * 4L)
                {
                    statuses.Add(new RuleFileStatus(name, true, (int)Math.Min(int.MaxValue, info.Length), "too-large", info.LastWriteTimeUtc.ToString("O")));
                    continue;
                }
                string text = NormalizeNewlines(File.ReadAllText(full, Encoding.UTF8));
                string hash = ComputeShortHash(text);
                hashes.Add(hash);
                statuses.Add(new RuleFileStatus(name, true, text.Length, hash, info.LastWriteTimeUtc.ToString("O")));
                if (primaryContent is null)
                {
                    primaryContent = text;
                    sourceFile = name;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("RulesMcp", $"读取规则文件失败 ({full}): {ex.Message}");
                statuses.Add(new RuleFileStatus(name, true, 0, "read-error", null));
            }
        }

        int existingCount = statuses.Count(s => s.Exists);
        bool allSynced = existingCount == AllowedRuleFiles.Length && hashes.Count == 1;
        string statusMsg = existingCount == 0
            ? "当前目录尚未创建 AGENTS.md / CLAUDE.md / GEMINI.md，可在下方编写后一键生成。"
            : allSynced
                ? "3 份规则文件内容完全一致。"
                : existingCount < AllowedRuleFiles.Length
                    ? $"已存在 {existingCount}/3 份规则文件，可一键补齐同步。"
                    : "3 份规则文件内容存在差异，可一键统一同步。";

        return new(true, statusMsg, folder, allSynced, primaryContent ?? "", sourceFile, statuses);
    }

    public RulesInspectResult SyncRules(string? folder, string content, IReadOnlyList<string> targetFiles)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            return new(false, "目标项目文件夹不存在，无法同步规则。", null, false, content, null, []);
        if (content.Length > MaxRuleChars)
            return new(false, $"规则内容超过 {MaxRuleChars} 字上限，请精简后再试。", folder, false, content, null, []);

        var validTargets = targetFiles
            .Where(name => !string.IsNullOrWhiteSpace(name) && AllowedSet.Contains(name.Trim()))
            .Select(name => AllowedRuleFiles.First(a => a.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validTargets.Count == 0)
            return new(false, "请至少勾选 1 个目标规则文件。", folder, false, content, null, []);

        string normalized = NormalizeNewlines(content);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string? backupDir = null;

        try
        {
            foreach (string fileName in validTargets)
            {
                string dest = Path.Combine(folder, fileName);
                // 覆盖前先在工作区外备份原文件，不污染用户 Git 状态
                if (File.Exists(dest))
                {
                    backupDir ??= Path.Combine(backupRoot, $"{Path.GetFileName(folder.TrimEnd('\\', '/'))}-{stamp}");
                    Directory.CreateDirectory(backupDir);
                    File.Copy(dest, Path.Combine(backupDir, fileName), overwrite: true);
                }
                string tmp = dest + ".tetra-tmp." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(tmp, normalized, new UTF8Encoding(false));
                    File.Move(tmp, dest, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
                }
            }

            var refreshed = InspectRules(folder);
            string tip = $"已同步写入 {string.Join("、", validTargets)}" +
                (backupDir is not null ? "（覆盖前已在本地应用目录自动留存备份）。" : "。");
            return refreshed with { Status = tip };
        }
        catch (Exception ex)
        {
            AppLog.Error("RulesMcp", $"同步规则失败 ({folder})", ex);
            return new(false, $"同步规则失败：{ex.Message}", folder, false, content, null, []);
        }
    }

    public McpInspectResult InspectMcp(string? projectFolder)
    {
        var agents = new List<AgentMcpSummary>
        {
            InspectGeminiMcp(),
            InspectCodexMcp(),
            InspectDshMcp(),
            InspectClaudeMcp()
        };

        var projectServers = new List<McpServerEntry>();
        if (!string.IsNullOrWhiteSpace(projectFolder) && Directory.Exists(projectFolder))
        {
            string projMcp = Path.Combine(projectFolder, ".mcp.json");
            if (File.Exists(projMcp))
                projectServers.AddRange(ParseMcpJsonFile(projMcp, "项目 .mcp.json"));
        }

        return new McpInspectResult(true, agents, projectServers);
    }

    private AgentMcpSummary InspectGeminiMcp()
    {
        var list = new List<McpServerEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in new[]
        {
            Path.Combine(userProfile, ".gemini", "config", "mcp_config.json"),
            Path.Combine(userProfile, ".gemini", "antigravity", "mcp_config.json")
        })
        {
            if (!File.Exists(path)) continue;
            foreach (var entry in ParseMcpJsonFile(path, "全局配置"))
            {
                if (seen.Add(entry.Name)) list.Add(entry);
            }
        }

        string pluginsDir = Path.Combine(userProfile, ".gemini", "config", "plugins");
        if (Directory.Exists(pluginsDir))
        {
            foreach (string dir in Directory.EnumerateDirectories(pluginsDir).Take(40))
            {
                foreach (string candidate in new[] { Path.Combine(dir, "mcp.json"), Path.Combine(dir, ".mcp.json") })
                {
                    if (!File.Exists(candidate)) continue;
                    string pluginName = Path.GetFileName(dir);
                    foreach (var entry in ParseMcpJsonFile(candidate, $"插件:{pluginName}"))
                    {
                        if (seen.Add(entry.Name)) list.Add(entry);
                    }
                }
            }
        }

        return new AgentMcpSummary("gemini", "哈基米", "~/.gemini/config", list);
    }

    private AgentMcpSummary InspectCodexMcp()
    {
        string tomlPath = Path.Combine(userProfile, ".codex", "config.toml");
        var list = File.Exists(tomlPath) ? ParseCodexTomlMcp(File.ReadAllText(tomlPath, Encoding.UTF8)) : [];
        return new AgentMcpSummary("codex", "大白龙", "~/.codex/config.toml", list);
    }

    private AgentMcpSummary InspectDshMcp()
    {
        var list = new List<McpServerEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string profilesDir = Path.Combine(userProfile, ".dsh", "profiles");
        if (Directory.Exists(profilesDir))
        {
            foreach (string file in Directory.EnumerateFiles(profilesDir, "*.json", SearchOption.AllDirectories).Take(20))
            {
                foreach (var entry in ParseMcpJsonFile(file, "DSH profile"))
                {
                    if (seen.Add(entry.Name)) list.Add(entry);
                }
            }
        }
        return new AgentMcpSummary("dsh", "大肥鱼", "~/.dsh/profiles", list);
    }

    private AgentMcpSummary InspectClaudeMcp()
    {
        var list = new List<McpServerEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in new[]
        {
            Path.Combine(userProfile, ".claude", "mcp.json"),
            Path.Combine(userProfile, ".claude.json")
        })
        {
            if (!File.Exists(path)) continue;
            foreach (var entry in ParseMcpJsonFile(path, Path.GetFileName(path)))
            {
                if (seen.Add(entry.Name)) list.Add(entry);
            }
        }
        return new AgentMcpSummary("claude", "大小姐", "~/.claude/mcp.json", list);
    }

    internal static IReadOnlyList<McpServerEntry> ParseMcpJsonText(string rawJson, string scope)
    {
        var result = new List<McpServerEntry>();
        if (string.IsNullOrWhiteSpace(rawJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return result;
            if (!root.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var prop in servers.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var obj = prop.Value;
                bool enabled = true;
                if (obj.TryGetProperty("disabled", out var dis) && dis.ValueKind == JsonValueKind.True)
                    enabled = false;
                if (obj.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False)
                    enabled = false;

                string? url = TryReadString(obj, "url") ?? TryReadString(obj, "httpUrl") ?? TryReadString(obj, "serverUrl");
                string? command = TryReadString(obj, "command");
                // 严格脱敏：绝不读取 env / headers / 原始 args / URL query，仅保留命令基名或协议+主机名
                string transport = !string.IsNullOrWhiteSpace(url) ? "http" : "stdio";
                string summary = !string.IsNullOrWhiteSpace(url)
                    ? SanitizeUrlHost(url)
                    : SanitizeCommandName(command);

                result.Add(new McpServerEntry(prop.Name, transport, summary, enabled, scope));
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static IReadOnlyList<McpServerEntry> ParseMcpJsonFile(string path, string scope)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length == 0 || info.Length > 2 * 1024 * 1024) return [];
            return ParseMcpJsonText(File.ReadAllText(path, Encoding.UTF8), scope);
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<McpServerEntry> ParseCodexTomlMcp(string tomlText)
    {
        var map = new Dictionary<string, (string? Command, string? Url, bool Enabled)>(StringComparer.OrdinalIgnoreCase);
        string? currentServer = null;

        foreach (string rawLine in tomlText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var secMatch = TomlSectionRegex.Match(line);
            if (secMatch.Success)
            {
                string sec = secMatch.Groups[1].Value.Trim();
                // 仅匹配顶层 [mcp_servers.<name>]，刻意忽略 [mcp_servers.<name>.env] / .headers 等敏感子表
                if (sec.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = sec["mcp_servers.".Length..].Trim();
                    if (!rest.Contains('.'))
                    {
                        currentServer = rest.Trim('"', '\'');
                        if (!string.IsNullOrWhiteSpace(currentServer) && !map.ContainsKey(currentServer))
                            map[currentServer] = (null, null, true);
                        continue;
                    }
                }
                currentServer = null;
                continue;
            }

            if (currentServer is null) continue;
            var kv = TomlKvRegex.Match(line);
            if (!kv.Success) continue;
            string key = kv.Groups[1].Value.Trim();
            string val = StripTomlComment(kv.Groups[2].Value.Trim());
            var cur = map[currentServer];
            if (key.Equals("command", StringComparison.OrdinalIgnoreCase))
                map[currentServer] = (UnquoteToml(val), cur.Url, cur.Enabled);
            else if (key.Equals("url", StringComparison.OrdinalIgnoreCase))
                map[currentServer] = (cur.Command, UnquoteToml(val), cur.Enabled);
            else if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                map[currentServer] = (cur.Command, cur.Url, !val.Equals("false", StringComparison.OrdinalIgnoreCase));
        }

        return map.Select(pair =>
        {
            bool isHttp = !string.IsNullOrWhiteSpace(pair.Value.Url);
            string summary = isHttp ? SanitizeUrlHost(pair.Value.Url!) : SanitizeCommandName(pair.Value.Command);
            return new McpServerEntry(pair.Key, isHttp ? "http" : "stdio", summary, pair.Value.Enabled, "config.toml");
        }).ToList();
    }

    private static string SanitizeUrlHost(string rawUrl)
    {
        if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return $"{uri.Scheme}://{uri.Authority}";
        return "http(s)";
    }

    private static string SanitizeCommandName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "local";
        string cleaned = command.Trim().Trim('"', '\'');
        string file = Path.GetFileName(cleaned);
        return string.IsNullOrWhiteSpace(file) ? "local" : file;
    }

    private static string StripTomlComment(string value)
    {
        bool inQuotes = false;
        char quoteChar = '\0';
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (inQuotes)
            {
                if (c == '\\') { i++; continue; }
                if (c == quoteChar) inQuotes = false;
            }
            else if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (c == '#')
            {
                return value[..i].Trim();
            }
        }
        return value;
    }

    private static string UnquoteToml(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }

    private static string? TryReadString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string ComputeShortHash(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }
}
