using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal sealed record ArenaTestSlotInput(string Agent, string Branch, string Path);

internal sealed record ArenaTestSlotResult(
    string Agent,
    string Branch,
    string Path,
    bool Ok,
    int ExitCode,
    long DurationMs,
    bool TimedOut,
    bool Truncated,
    string Output,
    string Summary);

internal sealed record ArenaUnifiedTestResponse(
    bool Ok,
    string Command,
    int PassedCount,
    int TotalCount,
    string Status,
    IReadOnlyList<ArenaTestSlotResult> Results);

internal sealed class ArenaBridge
{
    private const int MaxCommandLength = 800;
    private const int MaxOutputChars = 64_000;
    private const int DefaultTimeoutSeconds = 90;
    private const int MinTimeoutSeconds = 5;
    private const int MaxTimeoutSeconds = 300;
    private static readonly StringComparer WindowsPath = StringComparer.OrdinalIgnoreCase;

    public async Task<ArenaUnifiedTestResponse> RunUnifiedTestsAsync(JsonElement body)
    {
        string? folder = GetString(body, "folder");
        string command = (GetString(body, "command") ?? "").Trim();
        int timeoutSeconds = DefaultTimeoutSeconds;
        if (body.TryGetProperty("timeoutSeconds", out var toEl) && toEl.ValueKind == JsonValueKind.Number && toEl.TryGetInt32(out int parsedTo))
            timeoutSeconds = Math.Clamp(parsedTo, MinTimeoutSeconds, MaxTimeoutSeconds);

        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            return Fail(command, "请先关联有效的本地 Git 项目文件夹。");
        if (string.IsNullOrWhiteSpace(command))
            return Fail(command, "请输入统一测试命令（例如 dotnet test 或 npm test）。");
        if (command.Length > MaxCommandLength || command.Contains('\r') || command.Contains('\n') || command.Contains('\0'))
            return Fail(command, "测试命令格式无效或超过 800 字符上限。");

        string? git = GitProjectBridge.FindGit();
        if (git is null)
            return Fail(command, "找不到 Git for Windows，无法校验竞技 Worktree。");

        string? root = await GitProjectBridge.ResolveRepoRootAsync(git, folder);
        if (root is null)
            return Fail(command, "关联的文件夹不在 Git 仓库内。");

        var registered = await GitProjectBridge.ListWorktreesAsync(git, root);
        var slots = ParseSlots(body);
        if (slots.Count == 0)
            return Fail(command, "没有可测试的隔离竞技 Worktree 槽位。");

        // 白名单校验：每个测试槽位必须既是当前仓库已注册的 Worktree，又位于合法的 <repo>-tetra-arena 隔离目录
        var validated = new List<ArenaTestSlotInput>();
        foreach (var slot in slots)
        {
            if (!GitProjectBridge.IsSafeArenaWorktreePath(root, slot.Path) || !Directory.Exists(slot.Path))
                return Fail(command, $"槽位目录未通过隔离竞技安全校验：{slot.Agent}");
            var reg = registered.Find(w => WindowsPath.Equals(w.Path, slot.Path) && !w.Primary && !w.Prunable && !w.Bare);
            if (reg is null || !GitProjectBridge.IsArenaBranchName(reg.Branch))
                return Fail(command, $"槽位不是当前仓库的合法竞技 Worktree：{slot.Agent}");
            validated.Add(slot with { Branch = reg.Branch! });
        }

        return await RunValidatedSlotsAsync(validated, command, timeoutSeconds);
    }

    internal static async Task<ArenaUnifiedTestResponse> RunValidatedSlotsAsync(
        IReadOnlyList<ArenaTestSlotInput> slots,
        string command,
        int timeoutSeconds = DefaultTimeoutSeconds)
    {
        int effectiveTimeout = Math.Clamp(timeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds);
        using var gate = new SemaphoreSlim(Math.Min(4, Math.Max(1, slots.Count)));
        var tasks = slots.Select(async slot =>
        {
            await gate.WaitAsync();
            try
            {
                return await RunSingleSlotAsync(slot, command, effectiveTimeout);
            }
            finally
            {
                gate.Release();
            }
        });
        var results = await Task.WhenAll(tasks);
        int passed = results.Count(r => r.Ok);
        string status = passed == results.Length
            ? $"统一测试完成：{passed}/{results.Length} 个竞技方案全部通过。"
            : $"统一测试完成：{passed}/{results.Length} 个竞技方案通过。";
        return new ArenaUnifiedTestResponse(true, command, passed, results.Length, status, results);
    }

    private static async Task<ArenaTestSlotResult> RunSingleSlotAsync(
        ArenaTestSlotInput slot,
        string command,
        int timeoutSeconds)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            string cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var start = new ProcessStartInfo(cmdExe)
            {
                WorkingDirectory = slot.Path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                // cmd.exe 不识别 .NET ArgumentList 的 \" 转义，/s 会精确剥离最外层一对引号并原样保留内部引号参数
                Arguments = $"/d /s /c \"{command}\""
            };
            // 清理继承的 Git 环境变量，防止误读主仓库索引
            foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE" })
                start.Environment.Remove(key);
            start.Environment["CI"] = "1";
            start.Environment["NO_COLOR"] = "1";

            using var proc = Process.Start(start);
            if (proc is null)
            {
                return new ArenaTestSlotResult(slot.Agent, slot.Branch, slot.Path, false, -1,
                    watch.ElapsedMilliseconds, false, false, "", "无法启动测试进程。");
            }
            proc.StandardInput.Close();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            var outTask = ReadBoundedAsync(proc.StandardOutput, MaxOutputChars, cts.Token);
            var errTask = ReadBoundedAsync(proc.StandardError, 16_000, cts.Token);
            bool timedOut = false;
            try
            {
                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(cts.Token));
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
            }

            string stdOut = outTask.IsCompletedSuccessfully ? outTask.Result.Text : "";
            string stdErr = errTask.IsCompletedSuccessfully ? errTask.Result.Text : "";
            bool truncated = (outTask.IsCompletedSuccessfully && outTask.Result.Truncated) ||
                             (errTask.IsCompletedSuccessfully && errTask.Result.Truncated);
            string combined = CombineOutput(stdOut, stdErr);
            int exitCode = timedOut ? -1 : proc.ExitCode;
            bool ok = !timedOut && exitCode == 0;
            string summary = timedOut
                ? $"测试超时（>{timeoutSeconds}s）"
                : ok ? $"通过（{watch.Elapsed.TotalSeconds:F1}s）" : $"失败（退出码 {exitCode} · {watch.Elapsed.TotalSeconds:F1}s）";
            return new ArenaTestSlotResult(slot.Agent, slot.Branch, slot.Path, ok, exitCode,
                watch.ElapsedMilliseconds, timedOut, truncated, combined, summary);
        }
        catch (Exception ex)
        {
            return new ArenaTestSlotResult(slot.Agent, slot.Branch, slot.Path, false, -1,
                watch.ElapsedMilliseconds, false, false, ex.Message, "执行测试命令异常");
        }
    }

    private static List<ArenaTestSlotInput> ParseSlots(JsonElement body)
    {
        var list = new List<ArenaTestSlotInput>();
        if (body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("slots", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string agent = (GetString(item, "agent") ?? "").Trim().ToLowerInvariant();
            string branch = (GetString(item, "branch") ?? "").Trim();
            string path = (GetString(item, "path") ?? "").Trim();
            if (agent is ("gemini" or "codex" or "dsh" or "claude") && !string.IsNullOrWhiteSpace(path))
                list.Add(new ArenaTestSlotInput(agent, branch, Path.GetFullPath(path)));
        }
        return list;
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var sb = new StringBuilder();
        var buf = new char[2048];
        bool truncated = false;
        int n;
        while ((n = await reader.ReadAsync(buf.AsMemory(), token)) != 0)
        {
            int take = Math.Min(n, Math.Max(0, limit - sb.Length));
            if (take > 0) sb.Append(buf, 0, take);
            if (take < n) truncated = true;
        }
        return (sb.ToString(), truncated);
    }

    private static string CombineOutput(string stdOut, string stdErr)
    {
        string a = stdOut.Trim();
        string b = stdErr.Trim();
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        return a + "\n--- stderr ---\n" + b;
    }

    private static ArenaUnifiedTestResponse Fail(string command, string status) =>
        new(false, command, 0, 0, status, []);

    private static string? GetString(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
