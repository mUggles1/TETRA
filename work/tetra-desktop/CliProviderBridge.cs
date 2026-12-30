using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record CliProviderInfo(
    string Id,
    string Name,
    string CliName,
    bool Found,
    string? ResolvedPath,
    bool SupportsModelOverride);

internal sealed record CliPingResult(
    bool Ok,
    string AgentId,
    string CliName,
    long DurationMs,
    string Status,
    string Detail);

internal sealed record CliInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    string DisplayName,
    string WorkingDirectory,
    string Kind);

internal sealed record CliRunResult(
    bool Ok,
    string Output,
    string Status,
    int ExitCode,
    long DurationMs,
    bool Cancelled,
    bool TimedOut,
    bool Truncated,
    string? SessionId = null,
    int ProcessId = 0,
    string? StartedAtUtc = null,
    string? EndedAtUtc = null);

internal sealed class CliProviderBridge : IDisposable
{
    internal const int MaxPromptLength = 12_000;
    private const int MaxOutputChars = 256_000;
    private static readonly Regex NpmCmdJsRegex = new(
        @"%dp0%\\([^""]+\.(?:js|cjs|mjs))""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ModelNameRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,79}$",
        RegexOptions.Compiled);
    private static readonly Regex SessionIdRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]{3,119}$",
        RegexOptions.Compiled);
    private static readonly Regex CodexSessionIdRegex = new(
        @"session\s+id\s*:\s*([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[A-Za-z0-9_-]{8,80})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsValidModelName(string? model) =>
        !string.IsNullOrWhiteSpace(model) && ModelNameRegex.IsMatch(model.Trim());

    internal static bool IsValidSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && SessionIdRegex.IsMatch(sessionId.Trim());

    internal static string? ExtractCodexSessionId(string? stderrOrStdout)
    {
        if (string.IsNullOrWhiteSpace(stderrOrStdout)) return null;
        var match = CodexSessionIdRegex.Match(stderrOrStdout);
        if (!match.Success) return null;
        string candidate = match.Groups[1].Value.Trim();
        return IsValidSessionId(candidate) ? candidate : null;
    }

    private readonly AgentUsageBridge usageBridge = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> running = new(StringComparer.Ordinal);
    private readonly Func<string, string?> resolveExecutable;

    public CliProviderBridge() : this(ResolveOnWindows) { }
    internal CliProviderBridge(Func<string, string?> resolveExecutable)
    {
        this.resolveExecutable = resolveExecutable;
    }

    public IReadOnlyList<CliProviderInfo> Inspect()
    {
        return
        [
            InspectOne("gemini", "哈基米"),
            InspectOne("codex", "大白龙"),
            InspectOne("dsh", "大肥鱼"),
            InspectOne("claude", "大小姐"),
        ];
    }

    private CliProviderInfo InspectOne(string id, string name)
    {
        var spec = ResolveProviderSpec(id);
        return new CliProviderInfo(id, name, spec.DisplayName, spec.Command is not null, spec.Command, spec.Kind != "dsh");
    }

    internal CliInvocation? BuildInvocation(
        string id,
        string permissionMode,
        string workingDirectory,
        out string error,
        string? model = null,
        string? resumeSessionId = null,
        string? newSessionId = null)
    {
        error = "";
        bool allowWrite = string.Equals(permissionMode, "write", StringComparison.OrdinalIgnoreCase);
        var spec = ResolveProviderSpec(id);
        if (spec.Command is null)
        {
            error = $"未在本机找到 {spec.DisplayName}，请检查安装或切换到桌面 App 模式。";
            return null;
        }

        bool hasFolder = !string.IsNullOrWhiteSpace(workingDirectory);
        if ((allowWrite || hasFolder) &&
            (!hasFolder || !Path.IsPathFullyQualified(workingDirectory) || !Directory.Exists(workingDirectory)))
        {
            error = "项目或 Worktree 目录无效，请先关联可用的本地文件夹。";
            return null;
        }
        string cwd = hasFolder ? workingDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var rawArgs = BuildProviderArgs(id, spec.Kind, allowWrite, model, resumeSessionId, newSessionId);
        if (spec.Command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            spec.Command.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            if (TryUnwrapNpmCmd(spec.Command, out string? nodeExe, out string? jsEntry))
            {
                var args = new List<string>(rawArgs.Count + 1) { jsEntry! };
                args.AddRange(rawArgs);
                return new CliInvocation(nodeExe!, args, spec.DisplayName, cwd, spec.Kind);
            }
            error = $"无法安全解析 {spec.DisplayName} 的启动入口，已拒绝通过 cmd.exe 执行。";
            return null;
        }

        return new CliInvocation(spec.Command, rawArgs, spec.DisplayName, cwd, spec.Kind);
    }

    public async Task<CliRunResult> RunAsync(
        string runId,
        string agentId,
        string prompt,
        string permissionMode,
        string? workingDirectory,
        Action<string, string> onChunk,
        string? model = null,
        int timeoutSeconds = AppSettingsState.DefaultTimeoutSeconds,
        string? sessionId = null,
        bool enableSession = false,
        bool managedTask = false,
        bool diffOnly = false)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return new(false, "", "任务内容不能为空。", -1, 0, false, false, false);
        if (prompt.Length > MaxPromptLength)
            return new(false, "", $"任务超过 {MaxPromptLength} 字上限，请精简后再试。", -1, 0, false, false, false);

        string? safeResumeId = IsValidSessionId(sessionId) ? sessionId!.Trim() : null;
        // Claude 支持在首轮指定 UUID 创建可续聊会话
        string? assignedNewId = safeResumeId is null && enableSession && agentId == "claude"
            ? Guid.NewGuid().ToString("D")
            : null;

        var invocation = BuildInvocation(agentId, permissionMode, workingDirectory ?? "", out string buildError, model, safeResumeId, assignedNewId);
        if (invocation is null)
            return new(false, "", buildError, -1, 0, false, false, false);
        if (diffOnly)
        {
            if (invocation.Kind != "claude" || permissionMode != "readonly" || enableSession || safeResumeId is not null)
                return new(false, "", "快照审查只允许新的 Claude 只读调用。", -1, 0, false, false, false);
            invocation = invocation with { Arguments = [.. invocation.Arguments, "--tools", "", "--no-session-persistence"] };
        }

        bool agy = invocation.Kind == "agy";
        int effectiveTimeoutSeconds = Math.Clamp(timeoutSeconds, 10, AppSettingsState.MaxTimeoutSeconds);
        using var userCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, timeoutCts.Token);
        if (!running.TryAdd(runId, userCts))
            return new(false, "", "该任务已在运行中。", -1, 0, false, false, false);

        var watch = Stopwatch.StartNew();
        string startedAtUtc = DateTimeOffset.UtcNow.ToString("O");
        int processId = 0;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        bool truncated = false;

        try
        {
            if (agy)
            {
                var usage = await usageBridge.GetUsageAsync("gemini").WaitAsync(linked.Token);
                if (FailureHint(usage.Note) is { } hint)
                    return new(false, hint, hint, -1, watch.ElapsedMilliseconds, false, false, false, null, 0, startedAtUtc, DateTimeOffset.UtcNow.ToString("O"));
            }
            var start = new ProcessStartInfo(invocation.FileName)
            {
                WorkingDirectory = invocation.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in invocation.Arguments)
                start.ArgumentList.Add(arg);
            if (agy) start.ArgumentList.Add("--print=" + prompt);
            start.Environment["NO_COLOR"] = "1";
            start.Environment["FORCE_COLOR"] = "0";
            start.Environment["TERM"] = "dumb";

            AppLog.Info("CliBridge", $"启动 {invocation.DisplayName} (agent={agentId}, mode={permissionMode}, cwd={invocation.WorkingDirectory})");
            using var job = managedTask ? new ChildProcessJob() : null;
            using var process = Process.Start(start);
            if (process is null)
                return new(false, "", $"无法启动 {invocation.DisplayName} 进程。", -1, watch.ElapsedMilliseconds, false, false, false, null, 0, startedAtUtc, DateTimeOffset.UtcNow.ToString("O"));
            startedAtUtc = DateTimeOffset.UtcNow.ToString("O");
            try { processId = process.Id; } catch { }
            job?.Attach(process);

            using var termination = linked.Token.Register(() => TryKillTree(process));
            bool structured = agy || agentId == "dsh";
            var reply = structured ? ReadProviderOutputAsync(process.StandardOutput, stdout, agy,
                chunk => onChunk("stdout", chunk), () => truncated = true, linked.Token) : null;
            Task outTask = (Task?)reply ?? PumpStreamAsync(process.StandardOutput, stdout, "stdout", chunk => onChunk("stdout", chunk),
                    () => truncated = true, linked.Token);
            var errTask = PumpStreamAsync(process.StandardError, stderr, "stderr", _ => { },
                () => truncated = true, linked.Token);

            try
            {
                if (!agy) await process.StandardInput.WriteAsync(prompt.AsMemory(), linked.Token);
                process.StandardInput.Close();
                await Task.WhenAll(outTask, errTask, process.WaitForExitAsync(linked.Token));
                linked.Token.ThrowIfCancellationRequested();
            }
            catch (Exception) when (linked.IsCancellationRequested)
            {
                TryKillTree(process);
                try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
                bool timedOut = timeoutCts.IsCancellationRequested && !userCts.IsCancellationRequested;
                string partial = CombineOutput(stdout, stderr);
                string msg = timedOut ? $"{invocation.DisplayName} 执行超时（已超过 {effectiveTimeoutSeconds} 秒）并已终止。" : "已手动中止任务。";
                AppLog.Warn("CliBridge", $"{invocation.DisplayName} 结束: {msg}");
                return new(false, partial, msg, -1, watch.ElapsedMilliseconds, !timedOut, timedOut, truncated, null, processId, startedAtUtc, DateTimeOffset.UtcNow.ToString("O"));
            }

            catch
            {
                TryKillTree(process);
                throw;
            }
            var parsed = reply is null ? null : await reply;
            string finalOutput = CombineOutput(stdout, stderr);
            bool ok = process.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout.ToString()) &&
                (parsed is null || parsed.Completed);
            string? failure = ok ? null : FailureHint(stderr + " " + finalOutput);
            if (failure is not null) finalOutput = failure;
            if (parsed is not null && !parsed.Completed && string.IsNullOrWhiteSpace(finalOutput))
                finalOutput = "CLI 未返回完整的结构化结果，请检查版本和连接状态。";
            string? resolvedSessionId = null;
            if (ok && (enableSession || safeResumeId is not null))
            {
                resolvedSessionId = parsed?.SessionId ?? safeResumeId ?? assignedNewId;
                if (resolvedSessionId is null && agentId == "codex")
                    resolvedSessionId = ExtractCodexSessionId(stderr.ToString()) ?? ExtractCodexSessionId(stdout.ToString());
            }
            string status = ok
                ? $"{invocation.DisplayName} 已完成（{watch.Elapsed.TotalSeconds:F1}s），回执已自动录入。"
                : failure ?? (process.ExitCode == 0 ? "CLI 未返回有效回执。" : $"{invocation.DisplayName} 退出码 {process.ExitCode}，请查看输出。");
            string endedAtUtc = DateTimeOffset.UtcNow.ToString("O");
            AppLog.Info("CliBridge", $"{invocation.DisplayName} 退出 (pid={processId}, code={process.ExitCode}, ms={watch.ElapsedMilliseconds}, chars={finalOutput.Length})");
            return new(ok, finalOutput, status, process.ExitCode, watch.ElapsedMilliseconds, false, false, truncated, resolvedSessionId, processId, startedAtUtc, endedAtUtc);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            bool cancelled = userCts.IsCancellationRequested;
            return new(false, "", cancelled ? "已手动中止任务。" : "CLI 登录检测超时。", -1,
                watch.ElapsedMilliseconds, cancelled, !cancelled, false, null, processId, startedAtUtc, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            AppLog.Error("CliBridge", $"执行 {invocation.DisplayName} 异常", ex);
            return new(false, CombineOutput(stdout, stderr), $"启动或运行 {invocation.DisplayName} 失败：{ex.Message}",
                -1, watch.ElapsedMilliseconds, false, false, truncated, null, processId, startedAtUtc, DateTimeOffset.UtcNow.ToString("O"));
        }
        finally
        {
            running.TryRemove(runId, out _);
        }
    }

    public async Task<CliPingResult> PingAsync(string agentId, string? model = null, int timeoutSeconds = 60)
    {
        var spec = ResolveProviderSpec(agentId);
        if (spec.Command is null)
            return new(false, agentId, spec.DisplayName, 0, "未检测到 CLI", $"未在本机找到 {spec.DisplayName}。");

        string? normalizedModel = !string.IsNullOrWhiteSpace(model) && IsValidModelName(model) ? model.Trim() : null;
        string runId = $"ping-{agentId}-{Guid.NewGuid():N}";
        var result = await RunAsync(
            runId,
            agentId,
            "Reply with exactly OK.",
            "readonly",
            null,
            (_, _) => { },
            normalizedModel,
            Math.Clamp(timeoutSeconds, 15, 60));

        string excerpt = CompactOneLine(result.Output, result.Ok ? 72 : 120);
        if (result.Ok && string.Equals(excerpt, "OK", StringComparison.OrdinalIgnoreCase))
            return new(true, agentId, spec.DisplayName, result.DurationMs, "连通正常", excerpt);
        if (result.Ok)
            return new(false, agentId, spec.DisplayName, result.DurationMs, "探活回复不符", excerpt);
        if (result.TimedOut)
            return new(false, agentId, spec.DisplayName, result.DurationMs, "探活超时", result.Status);
        return new(false, agentId, spec.DisplayName, result.DurationMs, "连通失败",
            FailureHint(result.Status + " " + result.Output) ?? result.Status);
    }

    private static string CompactOneLine(string? raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0) return "";
        string single = string.Join(" ", raw.Replace('\r', ' ').Replace('\n', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return single.Length <= maxChars ? single : single[..(maxChars - 1)] + "…";
    }

    public bool Cancel(string runId)
    {
        if (running.TryGetValue(runId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            return true;
        }
        return false;
    }

    public void CancelAll()
    {
        foreach (var pair in running)
        {
            try { pair.Value.Cancel(); } catch { }
        }
    }

    public void Dispose() => CancelAll();

    private static async Task PumpStreamAsync(
        StreamReader reader,
        StringBuilder sink,
        string streamName,
        Action<string> emit,
        Action markTruncated,
        CancellationToken token)
    {
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            string chunk = new(buffer, 0, read);
            int remaining = MaxOutputChars - sink.Length;
            if (remaining > 0)
            {
                if (chunk.Length <= remaining)
                {
                    sink.Append(chunk);
                }
                else
                {
                    sink.Append(chunk, 0, remaining);
                    markTruncated();
                    chunk = chunk[..remaining];
                }
                emit(chunk);
            }
            else
            {
                markTruncated();
            }
        }
    }

    internal static string? FailureHint(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        bool Has(string text) => output.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("no API key for provider route"))
            return "DSH 当前路由缺少 API 凭据，请在 Models 中检查 headless 使用的提供商。";
        if (Has("Please sign in") || Has("Authentication required"))
            return "CLI 尚未登录。请在终端完成登录后重新测连通。";
        if (Has("model_not_found") || Has("model is not supported"))
            return "当前账号无法使用所选模型，请在桌面连接中指定可用模型并重新测连通。";
        if (Has("User location is not supported") || Has("unsupported_country_region_territory"))
            return "当前服务不支持此地区，请核对账号和服务可用范围。";
        if (Has("insufficient_quota") || Has("quota exceeded") || Has("credit balance is too low"))
            return "额度不足，请检查当前账号余额或重置周期。";
        if (Has("rate_limit") || Has("too many requests"))
            return "请求频率受限，请稍后重试。";
        if (Has("invalid_grant") || Has("unauthorized") || Has("token has expired"))
            return "登录授权无效或过期，请在对应客户端重新登录。";
        if (Has("ECONNREFUSED") || Has("connection refused"))
            return "连接被拒绝，请检查本机网络和代理端口。";
        if (Has("all_proxy") && Has("SOCKS"))
            return "CLI 不支持当前 SOCKS 代理，请检查 HTTP/HTTPS 代理设置。";
        return null;
    }

    internal sealed record ProviderReply(bool Completed, string? SessionId);

    internal static async Task<ProviderReply> ReadProviderOutputAsync(StreamReader reader, StringBuilder output,
        bool agy, Action<string> emit, Action markTruncated, CancellationToken token)
    {
        string? session = null;
        bool completed = false;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                string? Field(string key) => root.TryGetProperty(key, out var value) &&
                    value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                string? id = Field(agy ? "conversation_id" : "sessionId");
                if (IsValidSessionId(id)) session = id;
                string? type = Field("type");
                if (!agy && type == "text")
                {
                    if (Field("text") is { } delta) emit(delta);
                    continue;
                }
                if (!agy && type != "final") continue;
                string text = (agy ? Field("response") : Field("text")) ?? "";
                completed = text.Length > 0 && Field("status") != "ERROR" && Field("reason") != "error";
                if (text.Length == 0) text = Field("error") ?? "";
                if (text.Length > MaxOutputChars)
                {
                    text = text[..MaxOutputChars];
                    markTruncated();
                }
                output.Clear().Append(text);
                if (agy && completed) emit(text);
            }
            catch (JsonException)
            {
                // Some CLI builds print startup diagnostics before the first event.
                if (!completed && output.Length == 0) output.Append(line.AsSpan(0, Math.Min(512, line.Length)));
            }
        }
        return new(completed, session);
    }

    private static string CombineOutput(StringBuilder stdout, StringBuilder stderr)
    {
        string main = stdout.ToString().Trim();
        string err = stderr.ToString().Trim();
        if (main.Length > 0) return main;
        return err;
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private (string? Command, string Kind, string DisplayName) ResolveProviderSpec(string id)
    {
        return id switch
        {
            "gemini" => resolveExecutable("agy") is { } agy
                ? (agy, "agy", "Antigravity CLI (agy)")
                : (resolveExecutable("gemini"), "gemini", "Gemini CLI"),
            "codex" => (resolveExecutable("codex"), "codex", "Codex CLI"),
            "dsh" => (resolveExecutable("dsh"), "dsh", "DeepSeek Harness CLI (dsh)"),
            "claude" => (resolveExecutable("claude"), "claude", "Claude Code CLI"),
            _ => (null, "unknown", "未知 CLI")
        };
    }

    internal static IReadOnlyList<string> BuildProviderArgs(
        string id,
        string kind,
        bool allowWrite,
        string? model = null,
        string? resumeSessionId = null,
        string? newSessionId = null)
    {
        string? safeModel = !string.IsNullOrWhiteSpace(model) && IsValidModelName(model) ? model.Trim() : null;
        string? safeResume = IsValidSessionId(resumeSessionId) ? resumeSessionId!.Trim() : null;
        string? safeNew = safeResume is null && IsValidSessionId(newSessionId) ? newSessionId!.Trim() : null;

        List<string> args;
        if (kind == "codex" && safeResume is not null)
        {
            // codex exec resume 不接受子命令层 --sandbox / --color，安全沙箱放在顶层 -s
            args = ["-a", "never", "-s", allowWrite ? "workspace-write" : "read-only", "exec", "resume", "--skip-git-repo-check"];
            if (safeModel is not null)
            {
                args.Add("--model");
                args.Add(safeModel);
            }
            args.Add(safeResume);
            args.Add("-");
            return args;
        }

        args = kind switch
        {
            "agy" => allowWrite
                ? ["--output-format", "json", "--mode", "accept-edits"]
                : ["--output-format", "json", "--mode", "plan", "--sandbox"],
            "gemini" => allowWrite
                ? ["-p", "", "--yolo"]
                : ["-p", "", "--sandbox"],
            "codex" => allowWrite
                ? ["-a", "never", "exec", "--skip-git-repo-check", "--sandbox", "workspace-write", "--color", "never", "-"]
                : ["-a", "never", "exec", "--skip-git-repo-check", "--sandbox", "read-only", "--color", "never", "-"],
            "dsh" => allowWrite
                ? ["--profile", "headless", "--approval-policy", "never", "--permission-mode", "workspace-write", "-"]
                : ["--profile", "headless", "--approval-policy", "never", "-"],
            "claude" => allowWrite
                ? ["-p", "--output-format", "text", "--permission-mode", "acceptEdits"]
                : ["-p", "--output-format", "text", "--permission-mode", "plan"],
            _ => []
        };

        if (kind == "dsh") args.Insert(2, "--json");
        if (safeResume is not null)
        {
            switch (kind)
            {
                case "agy":
                case "claude":
                    args.Add("--resume");
                    args.Add(safeResume);
                    break;
                case "dsh":
                    int dshDash = args.Count > 0 && args[^1] == "-" ? args.Count - 1 : args.Count;
                    args.Insert(dshDash, safeResume);
                    args.Insert(dshDash, "--session-id");
                    break;
            }
        }
        else if (safeNew is not null && kind == "claude")
        {
            args.Add("--session-id");
            args.Add(safeNew);
        }

        if (safeModel is not null)
        {
            switch (kind)
            {
                case "agy":
                case "gemini":
                case "claude":
                    args.Add("--model");
                    args.Add(safeModel);
                    break;
                case "codex":
                    // codex exec 末尾的 "-" 表示从 stdin 读取任务，--model 必须放在 "-" 之前
                    int dashIndex = args.Count > 0 && args[^1] == "-" ? args.Count - 1 : args.Count;
                    args.Insert(dashIndex, safeModel);
                    args.Insert(dashIndex, "--model");
                    break;
            }
        }
        return args;
    }

    internal static bool TryUnwrapNpmCmd(string cmdPath, out string? nodeExe, out string? jsEntry)
    {
        nodeExe = null;
        jsEntry = null;
        try
        {
            string? dir = Path.GetDirectoryName(cmdPath);
            if (string.IsNullOrEmpty(dir) || !File.Exists(cmdPath)) return false;
            string text = File.ReadAllText(cmdPath);
            var match = NpmCmdJsRegex.Match(text);
            if (!match.Success) return false;
            string script = Path.GetFullPath(Path.Combine(dir, match.Groups[1].Value));
            if (!File.Exists(script)) return false;

            string siblingNode = Path.Combine(dir, "node.exe");
            string? resolvedNode = File.Exists(siblingNode) ? siblingNode : ResolveOnWindows("node");
            if (string.IsNullOrEmpty(resolvedNode) || !File.Exists(resolvedNode)) return false;

            nodeExe = resolvedNode;
            jsEntry = script;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string? ResolveOnWindows(string name)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var fixedCandidates = name switch
        {
            "agy" => new[]
            {
                Path.Combine(localAppData, "agy", "bin", "agy.exe")
            },
            "claude" => new[]
            {
                Path.Combine(userProfile, ".claude", "local", "claude.exe"),
                Path.Combine(appData, "npm", "claude.cmd")
            },
            "codex" => new[]
            {
                Path.Combine(appData, "npm", "codex.cmd")
            },
            "gemini" => new[]
            {
                Path.Combine(appData, "npm", "gemini.cmd")
            },
            "dsh" => new[]
            {
                Path.Combine(appData, "npm", "dsh.cmd")
            },
            "node" => new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe")
            },
            _ => Array.Empty<string>()
        };

        foreach (string path in fixedCandidates)
        {
            if (File.Exists(path)) return path;
        }

        string[] extensions = name == "node" ? [".exe"] : [".exe", ".cmd"];
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim().Trim('"'))
            .Where(Path.IsPathFullyQualified);

        foreach (string dir in pathDirs)
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}
