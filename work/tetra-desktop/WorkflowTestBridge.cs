using System.Collections.Concurrent;
using System.Text.Json;

internal sealed record TestPermit(bool Ok, string Status, string? Ticket = null);
// User-approved command and checkout are immutable for a run. Neither model
// responses nor restored checkpoints can supply a replacement command to RunAsync.
internal sealed class WorkflowTestBridge
{
    private sealed class Plan(string projectId, string folder, string command, int timeout,
        string? taskId = null, string? runId = null, string? stage = null, string? taskKey = null, string? taskTitle = null)
    {
        internal readonly string ProjectId = projectId;
        internal readonly string Folder = folder;
        internal readonly string Command = command;
        internal readonly int Timeout = timeout;
        internal readonly string? TaskId = taskId;
        internal readonly string? RunId = runId;
        internal readonly string? Stage = stage;
        internal readonly string? TaskKey = taskKey;
        internal readonly string? TaskTitle = taskTitle;
        internal readonly CancellationTokenSource Stop = new();
        internal int Busy;
        internal int Released;
        internal int Disposed;

        internal void TryDisposeWhenIdle()
        {
            if (Volatile.Read(ref Released) == 0 || Volatile.Read(ref Busy) != 0) return;
            if (Interlocked.Exchange(ref Disposed, 1) == 0)
            {
                try { Stop.Dispose(); } catch { }
            }
        }
    }

    private readonly ConcurrentDictionary<string, Plan> plans = new();
    private readonly ConcurrentDictionary<string, string> busyFolders = new(StringComparer.OrdinalIgnoreCase);

    private static string Field(JsonElement body, string key) =>
        body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    internal async Task<TestPermit> PrepareAsync(JsonElement body, string? workspace)
    {
        string command = Field(body, "command");
        string folder = Field(body, "folder");
        string project = Field(body, "projectId");
        if (command.Any(char.IsControl) || string.IsNullOrWhiteSpace(command) || command.Length > 800)
            return new(false, "请输入不超过 800 个字符的单行测试命令。");
        if (!body.TryGetProperty("timeoutSeconds", out var to) || to.ValueKind != JsonValueKind.Number ||
            !to.TryGetInt32(out int timeout) || timeout is < 5 or > 300)
            return new(false, "测试超时须为 5 到 300 秒之间的整数。");
        if (string.IsNullOrEmpty(workspace) || string.IsNullOrWhiteSpace(project) ||
            !Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\") || !Directory.Exists(folder))
            return new(false, "请先关联可用的本机项目目录。");
        try
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            using var doc = JsonDocument.Parse(workspace);
            var link = doc.RootElement.GetProperty("projects").EnumerateArray()
                .FirstOrDefault(p => Field(p, "id") == project);
            string root = link.ValueKind == JsonValueKind.Object ? Field(link, "folder") : "";
            if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
                return new(false, "磁盘上的项目尚未关联目录，请等待保存后重试。");
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!StringComparer.OrdinalIgnoreCase.Equals(root, folder))
            {
                string? git = GitProjectBridge.FindGit();
                string? repo = git is null ? null : await GitProjectBridge.ResolveRepoRootAsync(git, root);
                if (repo is null || !(await GitProjectBridge.ListWorktreesAsync(git!, repo)).Any(
                    t => !t.Prunable && !t.Bare && StringComparer.OrdinalIgnoreCase.Equals(t.Path, folder)))
                    return new(false, "测试目录不属于当前项目的可用 Worktree。");
            }
            string? taskId = Field(body, "taskId") is { Length: > 0 } tid ? tid : null;
            string? runId = Field(body, "runId") is { Length: > 0 } rid ? rid : null;
            string? rawStage = Field(body, "stage");
            string? stage = rawStage is "task" or "upstream_precheck" or "integration" ? rawStage : null;
            string? taskKey = Field(body, "taskKey") is { Length: > 0 and <= 64 } tk ? tk : null;
            string? taskTitle = Field(body, "taskTitle") is { Length: > 0 and <= 120 } tt && !tt.Any(char.IsControl) ? tt : null;
            var ticket = Guid.NewGuid().ToString("N");
            if (!plans.TryAdd(ticket, new Plan(project, folder, command.Trim(), timeout, taskId, runId, stage, taskKey, taskTitle))) return new(false, "无法创建测试任务。");
            return new(true, "测试命令已锁定。", ticket);
        }
        catch (Exception ex)
        {
            AppLog.Warn("WorkflowTests", $"项目验证失败 ({ex.GetType().Name})");
            return new(false, "无法确认测试目录，请检查项目关联。");
        }
    }

    internal async Task<TestOutcome> RunAsync(JsonElement body)
    {
        string ticket = Field(body, "ticket");
        if (!plans.TryGetValue(ticket,out var plan) || plan.Stop.IsCancellationRequested)
            return new(false,"测试授权已失效，请重新确认命令。");
        if (body.TryGetProperty("command", out _) || body.TryGetProperty("folder", out _))
            return new(false, "不得更改已确认的测试命令或目录。");
        string? reqTaskId = Field(body, "taskId") is { Length: > 0 } tid ? tid : null;
        string? reqRunId = Field(body, "runId") is { Length: > 0 } rid ? rid : null;
        if (plan.TaskId is not null && !string.Equals(plan.TaskId, reqTaskId, StringComparison.Ordinal))
            return new(false, "测试授权与任务标识不匹配，已拒绝串用。");
        if (plan.RunId is not null && !string.Equals(plan.RunId, reqRunId, StringComparison.Ordinal))
            return new(false, "测试授权与执行轮次不匹配，已拒绝串用。");
        if (Interlocked.Exchange(ref plan.Busy,1) != 0)
            return new(false, "此验收仍在运行，请勿重复发起。");
        if (!busyFolders.TryAdd(plan.Folder,ticket))
        {
            Volatile.Write(ref plan.Busy,0);
            return new(false,"该目录已有测试运行中。");
        }
        try
        {
            Dictionary<string, string>? env = null;
            if (plan.Stage is not null || plan.TaskId is not null || plan.TaskKey is not null || plan.TaskTitle is not null)
            {
                env = new Dictionary<string, string>(StringComparer.Ordinal);
                if (plan.Stage is not null) env["TETRA_TEST_STAGE"] = plan.Stage;
                if (plan.TaskId is not null) env["TETRA_TASK_ID"] = plan.TaskId;
                if (plan.TaskKey is not null) env["TETRA_TASK_KEY"] = plan.TaskKey;
                if (plan.TaskTitle is not null) env["TETRA_TASK_TITLE"] = plan.TaskTitle;
            }
            var result = await ProjectTestRunner.ExecuteAsync(plan.Folder,plan.Command,plan.Timeout,plan.Stop.Token, extraEnv: env);
            AppLog.Info("WorkflowTests",$"测试结束 (pid={result.ProcessId}, code={result.ExitCode}, ms={result.DurationMs}, timeout={result.TimedOut}, cancelled={result.Cancelled})");
            return result with { TaskId = plan.TaskId, RunId = plan.RunId, Folder = plan.Folder };
        }
        catch (Exception ex)
        {
            AppLog.Warn("WorkflowTests", $"测试中断 ({ex.GetType().Name})");
            return new(false,"测试进程未正常完成。", Cancelled:plan.Stop.IsCancellationRequested, TaskId:plan.TaskId, RunId:plan.RunId, Folder:plan.Folder);
        }
        finally
        {
            busyFolders.TryRemove(plan.Folder, out _);
            Volatile.Write(ref plan.Busy,0);
            plan.TryDisposeWhenIdle();
        }
    }

    internal bool Release(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket) || !plans.TryRemove(ticket, out var p)) return false;
        Volatile.Write(ref p.Released, 1);
        try { p.Stop.Cancel(); } catch (ObjectDisposedException) { }
        p.TryDisposeWhenIdle();
        return true;
    }

    internal void StopAll()
    {
        foreach (var key in plans.Keys) Release(key);
    }

}
