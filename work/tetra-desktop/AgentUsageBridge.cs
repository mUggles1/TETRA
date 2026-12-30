using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

internal sealed record UsageQuotaItem(
    string Group,
    string Label,
    double RemainingPercent,
    string? ResetAt,
    string? Note);

internal sealed record UsageMetricItem(
    string Label,
    string Value,
    string? Sub);

internal sealed record DailyUsagePoint(
    string Date,
    long Tokens,
    double EstimatedCostUsd);

internal sealed record AgentUsageReport(
    bool Ok,
    string AgentId,
    string SourceLabel,
    string? PlanLabel,
    string? LatestModel,
    string? UpdatedAt,
    IReadOnlyList<UsageQuotaItem> Quotas,
    IReadOnlyList<UsageMetricItem> Metrics,
    string? Note,
    double? EstimatedCostUsd = null,
    IReadOnlyList<DailyUsagePoint>? DailySeries = null);

internal sealed class AgentUsageBridge
{
    private static readonly TimeSpan AgyCacheTtl = TimeSpan.FromSeconds(60);
    private const long MaxJsonlTailBytes = 4 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, (DateTimeOffset FetchedAt, AgentUsageReport Report)> cache = new(StringComparer.Ordinal);
    private readonly Func<string, string?> resolveExecutable;
    private readonly string userProfile;

    public AgentUsageBridge() : this(CliProviderBridge.ResolveOnWindows, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) { }

    internal AgentUsageBridge(Func<string, string?> resolveExecutable, string userProfile)
    {
        this.resolveExecutable = resolveExecutable;
        this.userProfile = userProfile;
    }

    public async Task<AgentUsageReport> GetUsageAsync(string agentId, bool forceRefresh = false)
    {
        try
        {
            return agentId switch
            {
                "gemini" => await GetAgyUsageAsync(forceRefresh),
                "codex" => await Task.Run(() => ReadCodexUsage(Path.Combine(userProfile, ".codex", "sessions"))),
                "dsh" => await Task.Run(() => ReadDshUsage(Path.Combine(userProfile, ".dsh", "storages", "session_projcache", "sessions"))),
                "claude" => await Task.Run(() => ReadClaudeUsage(Path.Combine(userProfile, ".claude", "projects"))),
                _ => new AgentUsageReport(false, agentId, "未知成员", null, null, null, [], [], "未识别的成员标识。")
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("AgentUsage", $"读取 {agentId} 用量失败: {ex.Message}");
            return new AgentUsageReport(false, agentId, "本机用量读取", null, null, null, [], [], "读取本机用量数据时发生异常。");
        }
    }

    private async Task<AgentUsageReport> GetAgyUsageAsync(bool forceRefresh)
    {
        if (!forceRefresh &&
            cache.TryGetValue("gemini", out var entry) &&
            DateTimeOffset.UtcNow - entry.FetchedAt < AgyCacheTtl)
        {
            return entry.Report;
        }

        string? agyExe = resolveExecutable("agy");
        if (string.IsNullOrWhiteSpace(agyExe) || !File.Exists(agyExe))
        {
            return new AgentUsageReport(false, "gemini", "Antigravity CLI", null, null, null, [], [],
                "未检测到 agy.exe，仅展示 TETRA 本机调度统计。");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var start = new ProcessStartInfo(agyExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("usage");
        start.ArgumentList.Add("--json");
        start.Environment["NO_COLOR"] = "1";

        using var proc = Process.Start(start);
        if (proc is null)
            return new AgentUsageReport(false, "gemini", "Antigravity 官方配额", null, null, null, [], [], "无法启动 agy usage。");

        var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return new AgentUsageReport(false, "gemini", "Antigravity 官方配额", null, null, null, [], [], "查询配额超时，请稍后重试。");
        }

        string stdout = await outTask;
        string stderr = await errTask;
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            string errHint = FirstLine(stderr, 100);
            return new AgentUsageReport(false, "gemini", "Antigravity 官方配额", null, null, null, [], [],
                string.IsNullOrEmpty(errHint) ? "无法获取配额，请确认 agy 已登录。" : errHint);
        }

        var report = ParseAgyUsageJson(stdout);
        if (report.Ok)
            cache["gemini"] = (DateTimeOffset.UtcNow, report);
        return report;
    }

    internal static AgentUsageReport ParseAgyUsageJson(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var quotas = new List<UsageQuotaItem>();
            if (root.TryGetProperty("command", out var cmd) &&
                cmd.TryGetProperty("data", out var data) &&
                data.TryGetProperty("groups", out var groups) &&
                groups.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in groups.EnumerateArray())
                {
                    string groupName = group.TryGetProperty("name", out var gn) && gn.ValueKind == JsonValueKind.String
                        ? gn.GetString() ?? "" : "";
                    string shortGroup = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ? "Gemini"
                        : groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) ? "Claude / GPT"
                        : groupName;
                    if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var bucket in buckets.EnumerateArray())
                    {
                        if (!bucket.TryGetProperty("remaining_fraction", out var frac) || frac.ValueKind != JsonValueKind.Number)
                            continue;
                        double remaining = Math.Clamp(Math.Round(frac.GetDouble() * 100.0, 1), 0, 100);
                        string window = bucket.TryGetProperty("window", out var w) && w.ValueKind == JsonValueKind.String
                            ? w.GetString() ?? "" : "";
                        string label = window switch
                        {
                            "5h" => "5 小时剩余",
                            "weekly" => "每周剩余",
                            _ => bucket.TryGetProperty("name", out var bn) && bn.ValueKind == JsonValueKind.String ? bn.GetString() ?? "配额" : "配额"
                        };
                        string? resetAt = bucket.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String
                            ? rt.GetString() : null;
                        quotas.Add(new UsageQuotaItem(shortGroup, label, remaining, resetAt, null));
                    }
                }
            }

            // 优先把 5 小时窗口排在前面，视觉上更直观
            quotas.Sort((a, b) =>
            {
                int ga = a.Group == "Gemini" ? 0 : 1;
                int gb = b.Group == "Gemini" ? 0 : 1;
                if (ga != gb) return ga.CompareTo(gb);
                int wa = a.Label.Contains("5 小时") ? 0 : 1;
                int wb = b.Label.Contains("5 小时") ? 0 : 1;
                return wa.CompareTo(wb);
            });

            if (quotas.Count == 0)
            {
                return new AgentUsageReport(false, "gemini", "Antigravity 官方配额", null, null, null, [], [],
                    "配额返回中未包含可用额度项。");
            }
            return new AgentUsageReport(
                true,
                "gemini",
                "Antigravity 官方配额",
                "agy usage 实时",
                null,
                DateTimeOffset.UtcNow.ToString("O"),
                quotas,
                [],
                null);
        }
        catch (JsonException)
        {
            return new AgentUsageReport(false, "gemini", "Antigravity 官方配额", null, null, null, [], [], "解析 agy 配额响应失败。");
        }
    }

    internal static AgentUsageReport ReadCodexUsage(string sessionsDir)
    {
        if (!Directory.Exists(sessionsDir))
        {
            return new AgentUsageReport(false, "codex", "Codex 本地会话", null, null, null, [], [],
                "未发现 ~/.codex/sessions 记录，仅展示 TETRA 调度统计。");
        }

        var files = new DirectoryInfo(sessionsDir)
            .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(24)
            .ToList();

        AgentUsageReport? latest = null;
        var dailyTokens = new Dictionary<string, long>(StringComparer.Ordinal);
        var dailyCosts = new Dictionary<string, double>(StringComparer.Ordinal);
        DateTime cutoff7d = DateTime.Now.Date.AddDays(-6);
        double total7dCost = 0;

        foreach (var file in files)
        {
            string tail = ReadTailUtf8(file.FullName, MaxJsonlTailBytes);
            var parsed = ParseCodexSessionJsonl(tail, out long sessTotal, out double sessCost);
            if (parsed is null) continue;
            latest ??= parsed;
            DateTime localDay = file.LastWriteTime.Date;
            if (localDay >= cutoff7d && sessTotal > 0)
            {
                string key = localDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                dailyTokens[key] = dailyTokens.GetValueOrDefault(key) + sessTotal;
                dailyCosts[key] = dailyCosts.GetValueOrDefault(key) + sessCost;
                total7dCost += sessCost;
            }
        }

        if (latest is not null)
        {
            var series = BuildLast7DaysSeries(DateTime.Now.Date, dailyTokens, dailyCosts);
            return latest with
            {
                EstimatedCostUsd = total7dCost > 0 ? Math.Round(total7dCost, 2) : latest.EstimatedCostUsd,
                DailySeries = series
            };
        }

        return new AgentUsageReport(false, "codex", "Codex 本地会话", null, null, null, [], [],
            "最近会话中未找到速率限制或 Token 统计记录。");
    }

    internal static AgentUsageReport? ParseCodexSessionJsonl(string content) =>
        ParseCodexSessionJsonl(content, out _, out _);

    internal static AgentUsageReport? ParseCodexSessionJsonl(string content, out long sessionTotalTokens, out double sessionCostUsd)
    {
        sessionTotalTokens = 0;
        sessionCostUsd = 0;
        if (string.IsNullOrWhiteSpace(content)) return null;
        string[] lines = content.Split('\n');

        string? plan = null;
        string? latestTimestamp = null;
        var quotas = new List<UsageQuotaItem>();
        long totalTokens = 0, inputTokens = 0, cachedTokens = 0, outputTokens = 0, reasoningTokens = 0, lastTokens = 0, contextWindow = 0;
        bool hasTokenUsage = false;

        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i].Trim();
            if (line.Length < 20 || !line.Contains("\"token_count\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) continue;
                if (!payload.TryGetProperty("type", out var ptype) || ptype.GetString() != "token_count") continue;

                latestTimestamp ??= root.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String
                    ? ts.GetString() : null;

                if (!hasTokenUsage &&
                    payload.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
                {
                    if (info.TryGetProperty("total_token_usage", out var total) && total.ValueKind == JsonValueKind.Object)
                    {
                        inputTokens = ReadLong(total, "input_tokens");
                        cachedTokens = ReadLong(total, "cached_input_tokens");
                        outputTokens = ReadLong(total, "output_tokens");
                        reasoningTokens = ReadLong(total, "reasoning_output_tokens");
                        totalTokens = ReadLong(total, "total_tokens");
                        hasTokenUsage = totalTokens > 0 || inputTokens > 0 || outputTokens > 0;
                    }
                    if (info.TryGetProperty("last_token_usage", out var last) && last.ValueKind == JsonValueKind.Object)
                        lastTokens = ReadLong(last, "total_tokens");
                    contextWindow = ReadLong(info, "model_context_window");
                }

                if (quotas.Count == 0 &&
                    payload.TryGetProperty("rate_limits", out var rl) && rl.ValueKind == JsonValueKind.Object)
                {
                    if (rl.TryGetProperty("plan_type", out var pt) && pt.ValueKind == JsonValueKind.String)
                        plan = pt.GetString();

                    TryAddCodexWindow(rl, "primary", "Codex", quotas);
                    TryAddCodexWindow(rl, "secondary", "Codex", quotas);
                }

                if (quotas.Count > 0 && hasTokenUsage) break;
            }
            catch (JsonException) { }
        }

        if (quotas.Count == 0 && !hasTokenUsage) return null;

        long uncachedInput = Math.Max(0, inputTokens - cachedTokens);
        sessionTotalTokens = totalTokens > 0 ? totalTokens : (inputTokens + outputTokens);
        sessionCostUsd = hasTokenUsage
            ? EstimateCostUsd("codex", null, uncachedInput, cachedTokens, 0, outputTokens)
            : 0;

        var metrics = new List<UsageMetricItem>();
        if (hasTokenUsage)
        {
            double cacheRate = inputTokens > 0 ? Math.Round(cachedTokens * 100.0 / inputTokens, 1) : 0;
            metrics.Add(new UsageMetricItem("最近会话总 Token", FormatCount(totalTokens),
                lastTokens > 0 ? $"末轮 {FormatCount(lastTokens)}" : null));
            metrics.Add(new UsageMetricItem("输入 / 缓存命中", FormatCount(inputTokens),
                cachedTokens > 0 ? $"缓存 {cacheRate:0.#}%" : "无缓存"));
            metrics.Add(new UsageMetricItem("输出 / 推理", FormatCount(outputTokens),
                reasoningTokens > 0 ? $"含推理 {FormatCount(reasoningTokens)}" : null));
            if (contextWindow > 0)
            {
                double ctxPct = lastTokens > 0 ? Math.Min(100, Math.Round(lastTokens * 100.0 / contextWindow, 1)) : 0;
                metrics.Add(new UsageMetricItem("上下文窗口", FormatCount(contextWindow),
                    lastTokens > 0 ? $"最近占用 {ctxPct:0.#}%" : null));
            }
        }

        return new AgentUsageReport(
            true,
            "codex",
            "Codex 本地速率限制",
            string.IsNullOrWhiteSpace(plan) ? null : $"Plan: {plan}",
            null,
            latestTimestamp,
            quotas,
            metrics,
            null,
            sessionCostUsd > 0 ? Math.Round(sessionCostUsd, 2) : null);
    }

    private static void TryAddCodexWindow(JsonElement rateLimits, string propName, string group, List<UsageQuotaItem> target)
    {
        if (!rateLimits.TryGetProperty(propName, out var win) || win.ValueKind != JsonValueKind.Object) return;
        if (!win.TryGetProperty("used_percent", out var usedEl) || usedEl.ValueKind != JsonValueKind.Number) return;
        double used = Math.Clamp(usedEl.GetDouble(), 0, 100);
        double remaining = Math.Round(100.0 - used, 1);
        long minutes = ReadLong(win, "window_minutes");
        string label = minutes switch
        {
            >= 9000 => "每周剩余",
            >= 240 and <= 360 => "5 小时剩余",
            > 0 => $"{minutes / 60.0:0.#} 小时剩余",
            _ => propName == "primary" ? "短窗剩余" : "长窗剩余"
        };
        string? resetAt = null;
        long resetEpoch = ReadLong(win, "resets_at");
        if (resetEpoch > 0)
            resetAt = DateTimeOffset.FromUnixTimeSeconds(resetEpoch).UtcDateTime.ToString("O");
        target.Add(new UsageQuotaItem(group, label, remaining, resetAt, $"已用 {used:0.#}%"));
    }

    internal static AgentUsageReport ReadDshUsage(string cacheDir)
    {
        if (!Directory.Exists(cacheDir))
        {
            return new AgentUsageReport(false, "dsh", "DSH 本地会话缓存", null, null, null, [], [],
                "未发现 ~/.dsh 本地会话缓存，仅展示 TETRA 调度统计。");
        }

        var files = new DirectoryInfo(cacheDir)
            .EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(200)
            .ToList();

        if (files.Count == 0)
        {
            return new AgentUsageReport(false, "dsh", "DSH 本地会话缓存", null, null, null, [], [],
                "尚无 DSH 本地会话记录。");
        }

        DateTime cutoff7d = DateTime.Now.Date.AddDays(-6);
        long allInput = 0, allOutput = 0, allCacheRead = 0, weekTotal = 0;
        double weekCost = 0;
        int sessionsCount = 0, weekSessions = 0;
        string? latestModel = null;
        DateTime? latestAt = null;
        var dailyTokens = new Dictionary<string, long>(StringComparer.Ordinal);
        var dailyCosts = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            if (file.Length > 2 * 1024 * 1024) continue;
            try
            {
                string raw = File.ReadAllText(file.FullName, Encoding.UTF8);
                var item = ParseDshSessionJson(raw);
                if (item is null) continue;
                sessionsCount++;
                allInput += item.Value.UncachedInput;
                allOutput += item.Value.Output;
                allCacheRead += item.Value.CacheRead;
                DateTime localDay = file.LastWriteTime.Date;
                if (localDay >= cutoff7d)
                {
                    weekSessions++;
                    long sessTok = item.Value.UncachedInput + item.Value.Output + item.Value.CacheRead + item.Value.CacheWrite;
                    double sessCost = EstimateCostUsd("dsh", item.Value.Model, item.Value.UncachedInput, item.Value.CacheRead, item.Value.CacheWrite, item.Value.Output);
                    weekTotal += sessTok;
                    weekCost += sessCost;
                    string key = localDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    dailyTokens[key] = dailyTokens.GetValueOrDefault(key) + sessTok;
                    dailyCosts[key] = dailyCosts.GetValueOrDefault(key) + sessCost;
                }
                if (latestModel is null && !string.IsNullOrWhiteSpace(item.Value.Model))
                    latestModel = item.Value.Model;
                if (latestAt is null || file.LastWriteTimeUtc > latestAt.Value)
                    latestAt = file.LastWriteTimeUtc;
            }
            catch { }
        }

        if (sessionsCount == 0)
        {
            return new AgentUsageReport(false, "dsh", "DSH 本地会话缓存", null, null, null, [], [],
                "缓存中暂无 Token 统计数据。");
        }

        long grandTotal = allInput + allOutput + allCacheRead;
        var metrics = new List<UsageMetricItem>
        {
            new("近 7 天总 Token", FormatCount(weekTotal), $"{weekSessions} 个会话"),
            new("累计总 Token", FormatCount(grandTotal), $"共 {sessionsCount} 个会话"),
            new("输入 / 输出", $"{FormatCount(allInput)} / {FormatCount(allOutput)}", "未命中缓存输入 / 输出"),
            new("缓存命中读取", FormatCount(allCacheRead),
                (allInput + allCacheRead) > 0 ? $"命中率 {allCacheRead * 100.0 / (allInput + allCacheRead):0.#}%" : null)
        };

        return new AgentUsageReport(
            true,
            "dsh",
            "DSH 本地会话统计",
            "DeepSeek Harness",
            latestModel,
            latestAt?.ToString("O"),
            [],
            metrics,
            "DSH CLI 暂未提供官方配额接口，当前展示本机历史会话 Token 与公开费率估算。",
            weekCost > 0 ? Math.Round(weekCost, 2) : null,
            BuildLast7DaysSeries(DateTime.Now.Date, dailyTokens, dailyCosts));
    }

    internal static (long UncachedInput, long Output, long CacheRead, long CacheWrite, string? Model)? ParseDshSessionJson(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("record", out var rec) || rec.ValueKind != JsonValueKind.Object) return null;
            if (!rec.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Object) return null;

            long uncached = 0, output = 0, cacheRead = 0, cacheWrite = 0;
            bool hasUsage = false;
            if (rows.TryGetProperty("tokenUsage", out var tu) &&
                tu.TryGetProperty("val", out var val) &&
                val.TryGetProperty("totals", out var totals) &&
                totals.ValueKind == JsonValueKind.Object)
            {
                uncached = ReadLong(totals, "uncachedInputTokens");
                output = ReadLong(totals, "outputTokens");
                cacheRead = ReadLong(totals, "cacheReadTokens");
                cacheWrite = ReadLong(totals, "cacheWriteTokens");
                hasUsage = (uncached + output + cacheRead + cacheWrite) > 0;
            }
            if (!hasUsage) return null;

            string? model = null;
            if (rows.TryGetProperty("modelSelection", out var ms) &&
                ms.TryGetProperty("val", out var msVal) &&
                msVal.TryGetProperty("lastUsed", out var lastUsed) &&
                lastUsed.TryGetProperty("model", out var modelEl) &&
                modelEl.ValueKind == JsonValueKind.String)
            {
                model = modelEl.GetString();
            }
            return (uncached, output, cacheRead, cacheWrite, model);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static AgentUsageReport ReadClaudeUsage(string projectsDir)
    {
        if (!Directory.Exists(projectsDir))
        {
            return new AgentUsageReport(false, "claude", "Claude Code 本地日志", null, null, null, [], [],
                "未发现 ~/.claude/projects 记录，仅展示 TETRA 调度统计。");
        }

        DateTime cutoff7d = DateTime.UtcNow.AddDays(-7);
        var files = new DirectoryInfo(projectsDir)
            .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
            .Where(f => f.LastWriteTimeUtc >= cutoff7d)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(60)
            .ToList();

        if (files.Count == 0)
        {
            return new AgentUsageReport(false, "claude", "Claude Code 本地日志", null, null, null, [], [],
                "近 7 天暂无 Claude Code 本地会话记录。");
        }

        var summary = new ClaudeUsageAccumulator(DateTimeOffset.UtcNow.ToLocalTime().Date);
        foreach (var file in files)
        {
            string tail = ReadTailUtf8(file.FullName, MaxJsonlTailBytes);
            summary.IngestJsonl(tail);
        }

        return summary.BuildReport();
    }

    internal sealed class ClaudeUsageAccumulator
    {
        private readonly DateTime localToday;
        private readonly HashSet<string> seenMessageIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> dailyTokens = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> dailyCosts = new(StringComparer.Ordinal);
        public long InputTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public long CacheReadTokens { get; private set; }
        public long CacheCreateTokens { get; private set; }
        public long ThinkingTokens { get; private set; }
        public long TodayTokens { get; private set; }
        public double TotalCostUsd { get; private set; }
        public int TurnCount { get; private set; }
        public int TodayTurns { get; private set; }
        public string? LatestModel { get; private set; }
        public DateTimeOffset? LatestTimestamp { get; private set; }

        public ClaudeUsageAccumulator(DateTime localToday)
        {
            this.localToday = localToday;
        }

        public void IngestJsonl(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return;
            DateTimeOffset cutoff7d = DateTimeOffset.UtcNow.AddDays(-7);

            foreach (string rawLine in content.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length < 40 || !line.Contains("\"usage\":", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                    if (!msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) continue;

                    DateTimeOffset? ts = null;
                    if (root.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTs))
                    {
                        if (parsedTs < cutoff7d) continue;
                        ts = parsedTs;
                    }

                    if (msg.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        string? msgId = idEl.GetString();
                        if (!string.IsNullOrEmpty(msgId) && !seenMessageIds.Add(msgId)) continue;
                    }

                    long inp = ReadLong(usage, "input_tokens");
                    long outp = ReadLong(usage, "output_tokens");
                    long cr = ReadLong(usage, "cache_read_input_tokens");
                    long cc = ReadLong(usage, "cache_creation_input_tokens");
                    long think = usage.TryGetProperty("output_tokens_details", out var od) && od.ValueKind == JsonValueKind.Object
                        ? ReadLong(od, "thinking_tokens") : 0;

                    long lineTotal = inp + outp + cr + cc;
                    if (lineTotal <= 0) continue;

                    string? lineModel = msg.TryGetProperty("model", out var lmEl) && lmEl.ValueKind == JsonValueKind.String
                        ? lmEl.GetString() : null;
                    double lineCost = EstimateCostUsd("claude", lineModel, inp, cr, cc, outp);

                    InputTokens += inp;
                    OutputTokens += outp;
                    CacheReadTokens += cr;
                    CacheCreateTokens += cc;
                    ThinkingTokens += think;
                    TotalCostUsd += lineCost;
                    TurnCount++;

                    if (ts is not null)
                    {
                        DateTime localDate = ts.Value.ToLocalTime().Date;
                        if (localDate >= localToday.AddDays(-6))
                        {
                            string dayKey = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                            dailyTokens[dayKey] = dailyTokens.GetValueOrDefault(dayKey) + lineTotal;
                            dailyCosts[dayKey] = dailyCosts.GetValueOrDefault(dayKey) + lineCost;
                        }
                        if (localDate == localToday)
                        {
                            TodayTokens += lineTotal;
                            TodayTurns++;
                        }
                    }
                    if (ts is not null && (LatestTimestamp is null || ts.Value > LatestTimestamp.Value))
                    {
                        LatestTimestamp = ts.Value;
                        if (lineModel is not null) LatestModel = lineModel;
                    }
                    else if (LatestModel is null && lineModel is not null)
                    {
                        LatestModel = lineModel;
                    }
                }
                catch (JsonException) { }
            }
        }

        public AgentUsageReport BuildReport()
        {
            long total7d = InputTokens + OutputTokens + CacheReadTokens + CacheCreateTokens;
            if (TurnCount == 0)
            {
                return new AgentUsageReport(false, "claude", "Claude Code 本地日志", null, null, null, [], [],
                    "近 7 天暂无可解析的 Token 统计。");
            }

            var metrics = new List<UsageMetricItem>
            {
                new("今日总 Token", FormatCount(TodayTokens), $"{TodayTurns} 次响应"),
                new("近 7 天总 Token", FormatCount(total7d), $"{TurnCount} 次响应"),
                new("输出 / 思考", FormatCount(OutputTokens),
                    ThinkingTokens > 0 ? $"含思考 {FormatCount(ThinkingTokens)}" : $"纯输入 {FormatCount(InputTokens)}"),
                new("缓存读 / 写", $"{FormatCount(CacheReadTokens)} / {FormatCount(CacheCreateTokens)}", "Prompt Cache")
            };

            return new AgentUsageReport(
                true,
                "claude",
                "Claude Code 7日统计",
                null,
                LatestModel,
                LatestTimestamp?.UtcDateTime.ToString("O"),
                [],
                metrics,
                "Claude CLI 暂未提供本地配额接口，当前汇总本机近 7 天 Token 与公开费率估算。",
                TotalCostUsd > 0 ? Math.Round(TotalCostUsd, 2) : null,
                BuildLast7DaysSeries(localToday, dailyTokens, dailyCosts));
        }
    }

    // 参考公开 API 定价估算近 7 日等效美元消耗（单位：USD / 1M tokens）
    internal static double EstimateCostUsd(
        string agentId,
        string? model,
        long uncachedInput,
        long cacheRead,
        long cacheCreate,
        long output)
    {
        string m = (model ?? "").ToLowerInvariant();
        (double inRate, double outRate, double readMult, double writeMult) = agentId switch
        {
            "claude" when m.Contains("opus") => (15.0, 75.0, 0.10, 1.25),
            "claude" when m.Contains("haiku") => (0.8, 4.0, 0.10, 1.25),
            "claude" => (3.0, 15.0, 0.10, 1.25),
            "codex" when m.Contains("mini") => (1.1, 4.4, 0.25, 1.0),
            "codex" => (2.5, 10.0, 0.25, 1.0),
            "dsh" => (0.28, 0.42, 0.10, 1.0),
            _ => (1.25, 5.0, 0.25, 1.0)
        };
        const double perMillion = 1_000_000.0;
        return (Math.Max(0, uncachedInput) * inRate
            + Math.Max(0, cacheRead) * inRate * readMult
            + Math.Max(0, cacheCreate) * inRate * writeMult
            + Math.Max(0, output) * outRate) / perMillion;
    }

    internal static IReadOnlyList<DailyUsagePoint> BuildLast7DaysSeries(
        DateTime localToday,
        IReadOnlyDictionary<string, long> dailyTokens,
        IReadOnlyDictionary<string, double> dailyCosts)
    {
        var list = new List<DailyUsagePoint>(7);
        for (int offset = 6; offset >= 0; offset--)
        {
            string key = localToday.AddDays(-offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            long tokens = dailyTokens.TryGetValue(key, out long t) ? t : 0;
            double cost = dailyCosts.TryGetValue(key, out double c) ? Math.Round(c, 2) : 0;
            list.Add(new DailyUsagePoint(key, tokens, cost));
        }
        return list;
    }

    internal static string FormatCount(long value)
    {
        if (value >= 1_000_000_000) return $"{value / 1_000_000_000.0:0.##}B";
        if (value >= 1_000_000) return $"{value / 1_000_000.0:0.##}M";
        if (value >= 1_000) return $"{value / 1_000.0:0.#}K";
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static long ReadLong(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : 0;

    private static string ReadTailUtf8(string path, long maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes)
        {
            fs.Seek(-maxBytes, SeekOrigin.End);
            // 跳过可能截断的首行残片
            int b;
            while ((b = fs.ReadByte()) != -1 && b != '\n') { }
        }
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string FirstLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string single = string.Join(" ", text.Replace('\r', ' ').Replace('\n', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= maxChars ? single : single[..(maxChars - 1)] + "…";
    }
}
