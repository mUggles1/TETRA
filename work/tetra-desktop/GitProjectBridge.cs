using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed partial class GitProjectBridge
{
    private static async Task<object> Remote(string git,string checkout,JsonElement body)
    {
        var action=Field(body,"action");
        if(action=="history"){
            var history=await Require(git,checkout,["log","-40","--graph","--decorate=short","--oneline","--no-color"]);
            var conflicts=await Require(git,checkout,["diff","--name-only","--diff-filter=U"]);
            return new {ok=true,history=history.Output,conflicts=conflicts.Output};
        }
        var branch=(await Require(git,checkout,["symbolic-ref","--short","HEAD"])).Output.Trim();
        if(branch!=Field(body,"branch"))return Failure("当前分支已改变，请刷新。");
        var url=(await Require(git,checkout,["remote","get-url","origin"])).Output.Trim();
        if(action=="pr"){
            var match=Regex.Match(url,@"^(?:https://github\.com/|git@github\.com:)([\w.-]+/[\w.-]+?)(?:\.git)?$");
            if(!match.Success)return Failure("需要 GitHub origin。");
            return new {ok=true,url="https://github.com/"+match.Groups[1].Value+"/compare/"+Uri.EscapeDataString(branch)+"?expand=1"};
        }
        if(action=="push"){
            await Require(git,checkout,["push","--porcelain","origin","refs/heads/"+branch+":refs/heads/"+branch]);
            return new {ok=true,status="已推送到 origin/"+branch};
        }
        if(action is not ("fetch" or "pull"))return Failure("不支持的远程操作。");
        if(action=="pull" && (await Require(git,checkout,StatusArgs)).Output.Length!=0)
            return Failure("存在本地修改，请先提交或暂存到 Stash。");
        if(action=="fetch")await Require(git,checkout,["fetch","--no-tags","origin"]);
        else {
            await Require(git,checkout,["fetch","--no-tags","origin","refs/heads/"+branch]);
            if((await Require(git,checkout,["symbolic-ref","--short","HEAD"])).Output.Trim()!=branch)
                return Failure("拉取过程中切换了分支，已停止合并。");
            await Require(git,checkout,["merge","--ff-only","FETCH_HEAD"]);
        }
        return new {ok=true,status=action=="pull"?"已快进同步":"已获取远程分支"};
    }

    private const int OutputLimit = 400_000;
    private static readonly StringComparer WindowsPath = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex ArenaBranchRegex = new(@"^tetra/arena-[A-Za-z0-9_-]{4,80}$", RegexOptions.Compiled);
    private static readonly Regex CommitHashRegex = new(@"^[0-9a-fA-F]{40}(?:[0-9a-fA-F]{24})?$", RegexOptions.Compiled);
    private static readonly string[] StatusArgs =
        ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all", "--ignore-submodules=none"];
    private static readonly string[] DiffArgs =
        ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--no-renames", "--ignore-submodules=none"];
    private readonly SemaphoreSlim operation = new(1);
    private readonly SemaphoreSlim readGate = new(4);

    private static bool IsReadOnlyOperation(string type) => type is
        "gitStatus" or "gitDiff" or "gitCompare" or
        "gitDevPreflight" or "gitDevInspect" or "gitDevInspectAdoption";

    public async Task<object> Handle(string type, JsonElement body)
    {
        if (type == "gitDevIntegrationTest")
            return await HandleDevIntegrationTestUnlockedAsync(body);

        // 只读操作均携带 --no-optional-locks 且不写入主仓库索引/引用，避免被大仓库 Worktree 创建或联合测试长时间阻塞。
        SemaphoreSlim gate = IsReadOnlyOperation(type) ? readGate : operation;
        await gate.WaitAsync();
        try
        {
            string? folder = Field(body, "folder");
            if (folder is null || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                return Failure("请先关联一个可用的项目文件夹。");
            string git = FindGit() ?? throw new GitProblem("找不到 Git for Windows。请安装 Git 并重新打开 TETRA。");
            var rootResult = await Run(git, folder, ["rev-parse", "--show-toplevel"]);
            if (rootResult.ExitCode != 0)
            {
                if (rootResult.Error.Contains("not a git repository", StringComparison.Ordinal))
                {
                    if (type == "gitDevPreflight")
                        return new { ok = true, isGit = false, clean = false, canIsolate = false, reasons = new[] { "当前目录不是 Git 仓库，将保持原串行目录模式。" } };
                    return Failure("关联的文件夹不在 Git 工作区内。");
                }
                throw new GitProblem(rootResult.Error.Trim());
            }
            string root = Path.GetFullPath(rootResult.Output.TrimEnd('\r', '\n'));
            var worktrees = await Worktrees(git, root);
            string? requested = Field(body, "checkout");
            var selected = worktrees.Find(item => WindowsPath.Equals(item.Path, requested) && !item.Prunable && !item.Bare);
            if (requested is not null && selected is null && type != "gitStatus")
                return Failure("选中的 Worktree 已不可用，请刷新 Git 面板。");
            string checkout = selected?.Path ?? root;
            if (!Directory.Exists(checkout)) return Failure("找不到选中的 Worktree 文件夹。");

            return type switch
            {
                "gitRemote" => await Remote(git,checkout,body),
                "gitStatus" => await Snapshot(git, root, checkout, worktrees),
                "gitCompare" => await Compare(git, checkout, body),
                "gitDiff" => await Diff(git, checkout, body),
                "gitStage" => await Stage(git, checkout, body),
                "gitUnstage" => await Unstage(git, checkout, body),
                "gitCommit" => await Commit(git, checkout, body),
                "gitSwitch" => await Switch(git, checkout, body),
                "gitCreateBranch" => await CreateBranch(git, checkout, body),
                "gitRenameBranch" => await RenameBranch(git, checkout, body),
                "gitDeleteBranch" => await DeleteBranch(git, checkout, body),
                "gitAddWorktree" => await AddWorktree(git, checkout, body),
                "gitRemoveWorktree" => await RemoveWorktree(git, root, selected),
                "gitPrepareArena" => await PrepareArena(git, root, checkout, body),
                "gitArenaDiff" => await ArenaDiff(git, root, worktrees, body),
                "gitArenaAdopt" => await AdoptArenaSlot(git, root, worktrees, body),
                "gitArenaRollback" => await RollbackArenaAdoption(git, root, body),
                "gitArenaCleanup" => await CleanupArena(git, root, worktrees, body),
                "gitDevPreflight" => await DevPreflight(git, root, checkout),
                "gitDevCreateWorktree" => await DevCreateWorktree(git, root, checkout, body),
                "gitDevSnapshot" => await DevSnapshot(git, root, worktrees, body),
                "gitDevInspect" => await DevInspect(git, root, worktrees, body),
                "gitDevCleanup" => await DevCleanup(git, root, worktrees, body),
                "gitDevPreview" => await DevPreview(git, root, checkout, body),
                "gitDevConflictWorktree" => await DevConflictWorktree(git, root, body),
                "gitDevAdoptPrepare" => await DevAdoptPrepare(git, root, checkout, body),
                "gitDevInspectAdoption" => await DevInspectAdoption(git, checkout, body),
                "gitDevAdopt" => await DevAdopt(git, root, checkout, body),
                "gitDevRollback" => await DevRollback(git, root, checkout, body),
                _ => Failure("未知的 Git 操作。")
            };
        }
        catch (GitProblem error) { return Failure(error.Message); }
        catch (OperationCanceledException) { return Failure("Git 操作超时，请刷新后检查仓库状态。"); }
        catch (Exception error) when (error is IOException or ArgumentException or Win32Exception or UnauthorizedAccessException)
        {
            return Failure("无法访问本机 Git 工作区。");
        }
        finally { gate.Release(); }
    }

    // 联合测试仅在创建与移除临时隔离工作树时短暂持有互斥锁，运行耗时外部测试命令期间完全释放锁，避免阻塞界面其他 Git 读写。
    private async Task<object> HandleDevIntegrationTestUnlockedAsync(JsonElement body)
    {
        string? git = null;
        string? root = null;
        string? intDir = null;
        string? integrationCommit = null;
        string? command = null;
        int timeoutSeconds = 90;
        bool created = false;
        try
        {
            await operation.WaitAsync();
            try
            {
                string? folder = Field(body, "folder");
                if (folder is null || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                    return Failure("请先关联一个可用的项目文件夹。");
                git = FindGit() ?? throw new GitProblem("找不到 Git for Windows。请安装 Git 并重新打开 TETRA。");
                var rootResult = await Run(git, folder, ["rev-parse", "--show-toplevel"]);
                if (rootResult.ExitCode != 0)
                {
                    if (rootResult.Error.Contains("not a git repository", StringComparison.Ordinal))
                        return Failure("关联的文件夹不在 Git 工作区内。");
                    throw new GitProblem(rootResult.Error.Trim());
                }
                root = Path.GetFullPath(rootResult.Output.TrimEnd('\r', '\n'));
                var prep = await DevIntegrationTestPrepareAsync(git, root, body);
                if (!prep.Ok) return Failure(prep.Error!);
                intDir = prep.IntDir!;
                integrationCommit = prep.IntegrationCommit!;
                command = prep.Command!;
                timeoutSeconds = prep.TimeoutSeconds;
                created = true;
            }
            finally { operation.Release(); }

            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["TETRA_TEST_STAGE"] = "integration" };
            var outcome = await ProjectTestRunner.ExecuteAsync(intDir!, command!, timeoutSeconds, CancellationToken.None, extraEnv: env);
            return new
            {
                ok = outcome.Ok,
                started = outcome.Started,
                exitCode = outcome.ExitCode,
                durationMs = outcome.DurationMs,
                timedOut = outcome.TimedOut,
                cancelled = outcome.Cancelled,
                truncated = outcome.Truncated,
                processId = outcome.ProcessId,
                startedAtUtc = outcome.StartedAtUtc,
                endedAtUtc = outcome.EndedAtUtc,
                output = outcome.Output,
                integrationCommit,
                status = outcome.Ok ? $"联合测试通过（退出码 0，{(outcome.DurationMs / 1000.0):0.1}s）" : $"联合测试未通过（{outcome.Status}），已阻止采纳。"
            };
        }
        catch (GitProblem error) { return Failure(error.Message); }
        catch (OperationCanceledException) { return Failure("Git 操作超时，请刷新后检查仓库状态。"); }
        catch (Exception error) when (error is IOException or ArgumentException or Win32Exception or UnauthorizedAccessException)
        {
            return Failure("无法访问本机 Git 工作区。");
        }
        finally
        {
            if (created && git is not null && root is not null && intDir is not null)
            {
                await operation.WaitAsync();
                try
                {
                    // Remove only the registered disposable test checkout. A lock or a Git refusal
                    // must never trigger a recursive fallback or pruning of another worktree.
                    try { await Run(git, root, ["worktree", "remove", "--force", "--", intDir]); } catch { }
                }
                finally { operation.Release(); }
            }
        }
    }

    private static async Task<object> Snapshot(string git, string root, string checkout, List<Worktree> worktrees)
    {
        var branches = await Require(git, checkout, ["for-each-ref", "--sort=refname", "--format=%(refname)", "refs/heads"]);
        var current = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        var files = ParseStatus((await Require(git, checkout, StatusArgs)).Output);
        var (ahead, behind) = await ReadAheadBehind(git, checkout);
        return new
        {
            ok = true, root, checkout, worktrees,
            branch = current.ExitCode == 0 ? BranchName(current.Output.TrimEnd('\r', '\n')) : null,
            branches = branches.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => BranchName(line.TrimEnd('\r'))).ToArray(),
            files,
            ahead,
            behind
        };
    }

    private static async Task<(int? Ahead, int? Behind)> ReadAheadBehind(string git, string checkout)
    {
        var res = await Run(git, checkout, ["rev-list", "--left-right", "--count", "@{upstream}...HEAD"]);
        if (res.ExitCode != 0) return (null, null);
        return ParseAheadBehind(res.Output);
    }

    internal static (int? Ahead, int? Behind) ParseAheadBehind(string output)
    {
        var parts = output.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out int behind) && int.TryParse(parts[1], out int ahead))
            return (ahead, behind);
        return (null, null);
    }

    public async Task<string> BuildProjectContextAsync(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            return "";
        var sb = new StringBuilder();
        sb.AppendLine("[项目上下文]");
        sb.AppendLine($"目录: {folder}");
        try
        {
            string? git = FindGit();
            if (git is not null)
            {
                var top = await Run(git, folder, ["rev-parse", "--show-toplevel"]);
                if (top.ExitCode == 0)
                {
                    var br = await Run(git, folder, ["symbolic-ref", "--quiet", "HEAD"]);
                    string branch = br.ExitCode == 0 ? BranchName(br.Output.TrimEnd('\r', '\n')) : "Detached HEAD";
                    sb.AppendLine($"Git 分支: {branch}");
                    var st = await Run(git, folder, StatusArgs);
                    if (st.ExitCode == 0)
                    {
                        var files = ParseStatus(st.Output);
                        if (files.Count == 0)
                        {
                            sb.AppendLine("工作区状态: 干净");
                        }
                        else
                        {
                            sb.AppendLine($"变更文件 ({files.Count}):");
                            foreach (var f in files.Take(15))
                                sb.AppendLine($"- [{f.Index}{f.Working}] {f.Path}");
                            if (files.Count > 15)
                                sb.AppendLine($"- ... 其余 {files.Count - 15} 个文件");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("GitContext", $"读取项目上下文失败: {ex.Message}");
        }
        return sb.ToString().TrimEnd();
    }

    internal static List<Worktree> ParseWorktrees(string output)
    {
        var list = new List<Worktree>();
        foreach (string block in output.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = block.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            string? path = fields.FirstOrDefault(field => field.StartsWith("worktree ", StringComparison.Ordinal))?[9..];
            if (path is null) continue;
            string? branch = fields.FirstOrDefault(field => field.StartsWith("branch ", StringComparison.Ordinal))?[7..];
            list.Add(new Worktree(Path.GetFullPath(path), branch is null ? null : BranchName(branch), list.Count == 0,
                fields.Any(field => IsField(field, "locked")), fields.Any(field => IsField(field, "prunable")),
                fields.Contains("bare", StringComparer.Ordinal)));
        }
        return list;
    }

    private static async Task<List<Worktree>> Worktrees(string git, string root)
    {
        var result = await Require(git, root, ["worktree", "list", "--porcelain", "-z"]);
        return ParseWorktrees(result.Output);
    }

    private static bool IsField(string field, string name) =>
        field.Equals(name, StringComparison.Ordinal) || field.StartsWith(name + " ", StringComparison.Ordinal);

    internal static string BranchName(string reference) => reference.StartsWith("refs/heads/", StringComparison.Ordinal)
        ? reference[11..] : reference;

    internal static List<ChangedFile> ParseStatus(string output) => output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
        .Where(line => line.Length > 3 && line[2] == ' ')
        .Select(line => new ChangedFile(line[3..], line[0], line[1])).ToList();

    internal static bool IsValidRelativePath([NotNullWhen(true)] string? path) =>
        !string.IsNullOrEmpty(path) && !Path.IsPathRooted(path) && !path.Contains('\\') && !path.Contains(':') &&
        !path.Split('/').Any(part => part is "." or ".." or "");

    private static async Task<object> Compare(string git, string checkout, JsonElement body)
    {
        string[] range = await CompareRange(git, checkout, Field(body, "baseBranch"));
        var result = await Require(git, checkout, [.. DiffArgs, "--name-status", "-z", .. range, "--"]);
        var fields = result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length % 2 != 0)
            throw new GitProblem("Git 返回了无法解析的分支差异。");
        var files = new List<ComparisonFile>();
        for (int i = 0; i < fields.Length; i += 2)
            files.Add(new ComparisonFile(fields[i + 1], fields[i][0]));
        return new { ok = true, files };
    }

    private static async Task<string[]> CompareRange(string git, string checkout, string? baseBranch)
    {
        string branch = await ExistingBranch(git, checkout, baseBranch);
        var tip = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (tip.ExitCode != 0) throw new GitProblem("当前工作区还没有可比较的提交。");
        string head = tip.Output.TrimEnd('\r', '\n');
        var common = await Run(git, checkout, ["merge-base", "refs/heads/" + branch, head]);
        if (common.ExitCode != 0)
            throw new GitProblem("找不到共同提交。浅克隆仓库可能需要先补全历史。");
        return [common.Output.TrimEnd('\r', '\n'), head];
    }

    private static async Task<object> Diff(string git, string checkout, JsonElement body)
    {
        string? path = Field(body, "path");
        string? mode = Field(body, "mode");
        if (!IsValidRelativePath(path))
            return Failure("文件路径无效。");
        if (mode == "compare")
        {
            string[] range = await CompareRange(git, checkout, Field(body, "baseBranch"));
            var patch = await Run(git, checkout, [.. DiffArgs, .. range, "--", path]);
            return patch.ExitCode == 0
                ? new { ok = true, patch = patch.Output, patch.Truncated }
                : Failure(patch.Error.Trim());
        }
        var state = await Require(git, checkout, [.. StatusArgs, "--", path]);
        var file = ParseStatus(state.Output).Find(item => item.Path == path);
        if (file is null) return Failure("这个文件已没有改动，请刷新列表。");
        string[]? arguments = mode switch
        {
            "untracked" when file.Index == '?' => [.. DiffArgs, "--no-index", "--", "/dev/null", path],
            "staged" when file.Index is not (' ' or '?') => [.. DiffArgs, "--cached", "--", path],
            "unstaged" when file.Working is not (' ' or '?') => [.. DiffArgs, "--", path],
            _ => null
        };
        if (arguments is null) return Failure("改动状态已变更，请刷新列表。");
        var result = await Run(git, checkout, arguments);
        if (result.ExitCode != 0 && !(mode == "untracked" && result.ExitCode == 1))
            return Failure(result.Error.Trim());
        return new { ok = true, patch = result.Output, result.Truncated };
    }

    private static async Task<object> Stage(string git, string checkout, JsonElement body)
    {
        bool all = body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
        if (all)
        {
            await Require(git, checkout, ["add", "-A"]);
            return Success("已暂存全部改动。");
        }
        string? path = Field(body, "path");
        if (!IsValidRelativePath(path)) return Failure("文件路径无效。");
        await Require(git, checkout, ["add", "--", path]);
        return Success($"已暂存 {path}。");
    }

    private static async Task<object> Unstage(string git, string checkout, JsonElement body)
    {
        bool all = body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
        var hasHead = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (all)
        {
            if (hasHead.ExitCode == 0) await Require(git, checkout, ["reset", "HEAD", "--"]);
            else await Require(git, checkout, ["rm", "--cached", "-r", "--", "."]);
            return Success("已取消全部暂存。");
        }
        string? path = Field(body, "path");
        if (!IsValidRelativePath(path)) return Failure("文件路径无效。");
        if (hasHead.ExitCode == 0) await Require(git, checkout, ["reset", "HEAD", "--", path]);
        else await Require(git, checkout, ["rm", "--cached", "--", path]);
        return Success($"已取消暂存 {path}。");
    }

    private static async Task<object> Commit(string git, string checkout, JsonElement body)
    {
        string? message = Field(body, "message")?.Trim();
        if (string.IsNullOrWhiteSpace(message)) return Failure("请输入提交说明。");
        if (message.Length > 1000) return Failure("提交说明超过 1000 字上限。");
        var staged = await Run(git, checkout, ["diff", "--cached", "--quiet"]);
        if (staged.ExitCode == 0) return Failure("当前没有已暂存的改动，请先暂存文件。");
        await Require(git, checkout, ["commit", "-m", message]);
        return Success("已完成本地提交。");
    }

    private static async Task<object> Switch(string git, string checkout, JsonElement body)
    {
        string branch = await ExistingBranch(git, checkout, Field(body, "branch"));
        await Require(git, checkout, ["switch", "--no-guess", "--no-overwrite-ignore", "--no-recurse-submodules", "--", branch]);
        return Success("已切换分支。");
    }

    private static async Task<object> CreateBranch(string git, string checkout, JsonElement body)
    {
        string branch = await ValidBranch(git, checkout, Field(body, "branch"));
        await Require(git, checkout, ["branch", "--no-track", "--", branch, "HEAD"]);
        return Success("已创建本地分支。");
    }

    private static async Task<object> RenameBranch(string git, string checkout, JsonElement body)
    {
        string branch = await ExistingBranch(git, checkout, Field(body, "branch"));
        string name = await ValidBranch(git, checkout, Field(body, "newBranch"));
        await Require(git, checkout, ["branch", "--move", "--", branch, name]);
        return Success("已重命名本地分支。");
    }

    private static async Task<object> DeleteBranch(string git, string checkout, JsonElement body)
    {
        string branch = await ExistingBranch(git, checkout, Field(body, "branch"));
        var merged = await Run(git, checkout, ["merge-base", "--is-ancestor", "refs/heads/" + branch, "HEAD"]);
        if (merged.ExitCode != 0) return Failure("此分支尚未合并到当前 HEAD，不能删除。");
        await Require(git, checkout, ["branch", "--delete", "--", branch]);
        return Success("已删除合并后的本地分支。");
    }

    private static async Task<object> AddWorktree(string git, string checkout, JsonElement body)
    {
        string? parent = Field(body, "parent");
        string? name = Field(body, "name");
        if (parent is null || !Path.IsPathFullyQualified(parent) || !Directory.Exists(parent))
            return Failure("请选择 Worktree 的上级文件夹。");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name != name.Trim() ||
            name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return Failure("请输入有效的新文件夹名称。");
        string target = Path.Combine(Path.GetFullPath(parent), name);
        if (Path.Exists(target)) return Failure("目标已存在，请使用新的文件夹名称。");

        string? baseName = Field(body, "branch");
        string? newBranch = Field(body, "newBranch");
        if (string.IsNullOrEmpty(newBranch))
        {
            string existing = await ExistingBranch(git, checkout, baseName);
            await Require(git, checkout, ["worktree", "add", "--no-guess-remote", "--", target, existing]);
        }
        else
        {
            string branch = await ValidBranch(git, checkout, newBranch);
            string start = string.IsNullOrEmpty(baseName) ? "HEAD" :
                "refs/heads/" + await ExistingBranch(git, checkout, baseName);
            await Require(git, checkout, ["worktree", "add", "--no-track", "-b", branch, "--", target, start]);
        }
        return new { ok = true, checkout = target, status = "已创建 Worktree。" };
    }

    private static async Task<object> RemoveWorktree(string git, string root, Worktree? selected)
    {
        if (selected is null || selected.Primary || selected.Locked || WindowsPath.Equals(selected.Path, root))
            return Failure("主工作区、项目关联的工作区或已锁定的 Worktree 不能从这里移除。");
        var changes = await Run(git, selected.Path, [.. StatusArgs, "--ignored=matching"]);
        if (changes.ExitCode != 0 || changes.Truncated || changes.Output.Length != 0)
            return Failure("这个 Worktree 内有改动、未跟踪或忽略的文件，请先处理后再移除。");
        await Require(git, root, ["worktree", "remove", "--", selected.Path]);
        return new { ok = true, checkout = root, status = "已移除 Worktree，分支仍可使用。" };
    }

    private static async Task<string> ExistingBranch(string git, string folder, string? branch)
    {
        string name = await ValidBranch(git, folder, branch);
        await Require(git, folder, ["show-ref", "--verify", "--", "refs/heads/" + name]);
        return name;
    }

    private static async Task<string> ValidBranch(string git, string folder, string? branch)
    {
        if (string.IsNullOrEmpty(branch) || branch.Length > 500 || branch.StartsWith('-') || branch == "HEAD")
            throw new GitProblem("请输入有效的本地分支名。");
        var result = await Run(git, folder, ["check-ref-format", "refs/heads/" + branch]);
        if (result.ExitCode != 0) throw new GitProblem("Git 不接受这个分支名。");
        return branch;
    }

    private static async Task<GitResult> Require(string git, string folder, string[] args)
    {
        var result = await Run(git, folder, args);
        if (result.ExitCode != 0) throw new GitProblem(result.Error.Trim());
        if (result.Truncated) throw new GitProblem("Git 输出超出面板容量，请缩小改动范围后重试。");
        return result;
    }

    private static async Task<GitResult> Run(string git, string folder, string[] args, IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // Stash uses pathspec magic internally to remove only its backed-up
        // untracked files. Its callers pass a fixed subcommand and no paths.
        if (args[0] != "stash") start.ArgumentList.Add("--literal-pathspecs");
        foreach (string arg in new[] { "--no-pager", "--no-optional-locks",
            "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "-c", "core.quotePath=false" })
            start.ArgumentList.Add(arg);
        foreach (string arg in args) start.ArgumentList.Add(arg);
        foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX",
            "GIT_LITERAL_PATHSPECS", "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS", "GIT_ICASE_PATHSPECS" })
            start.Environment.Remove(key);
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv) start.Environment[kv.Key] = kv.Value;
        }
        using var process = Process.Start(start) ?? throw new GitProblem("无法启动 Git。");
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var stdout = ReadBounded(process.StandardOutput, OutputLimit, timeout.Token);
        var stderr = ReadBounded(process.StandardError, 6000, timeout.Token);
        try
        {
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        return new GitResult(process.ExitCode, stdout.Result.Text, stderr.Result.Text, stdout.Result.Truncated);
    }

    private static async Task<GitResult> RunWithStdinAsync(
        string git, string folder, string[] args, byte[] stdinBytes, IReadOnlyDictionary<string, string>? extraEnv = null, int timeoutSeconds = 60)
    {
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (args[0] != "stash") start.ArgumentList.Add("--literal-pathspecs");
        foreach (string arg in new[] { "--no-pager", "--no-optional-locks",
            "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "-c", "core.quotePath=false" })
            start.ArgumentList.Add(arg);
        foreach (string arg in args) start.ArgumentList.Add(arg);
        foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX",
            "GIT_LITERAL_PATHSPECS", "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS", "GIT_ICASE_PATHSPECS" })
            start.Environment.Remove(key);
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv) start.Environment[kv.Key] = kv.Value;
        }
        using var process = Process.Start(start) ?? throw new GitProblem("无法启动 Git。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var writeTask = Task.Run(async () =>
        {
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(stdinBytes, timeout.Token);
                await process.StandardInput.BaseStream.FlushAsync(timeout.Token);
            }
            catch { }
            finally { try { process.StandardInput.Close(); } catch { } }
        }, timeout.Token);
        var stdout = ReadBounded(process.StandardOutput, OutputLimit, timeout.Token);
        var stderr = ReadBounded(process.StandardError, 6000, timeout.Token);
        try
        {
            await Task.WhenAll(writeTask, stdout, stderr, process.WaitForExitAsync(timeout.Token));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        return new GitResult(process.ExitCode, stdout.Result.Text, stderr.Result.Text, stdout.Result.Truncated);
    }

    private static async Task<(string Text, bool Truncated)> ReadBounded(StreamReader reader, int limit, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        bool truncated = false;
        int length;
        while ((length = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            int take = Math.Min(length, limit - output.Length);
            output.Append(buffer, 0, take);
            truncated |= take < length;
        }
        return (output.ToString(), truncated);
    }

    // 优先使用常见固定安装路径，最后回退 PATH，降低同名可执行文件劫持风险
    internal static string? FindGit()
    {
        var trustedDirs = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd")
        };
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator)
            .Select(path => path.Trim().Trim('"'));
        return trustedDirs.Concat(pathDirs)
            .Where(Path.IsPathFullyQualified)
            .Distinct(WindowsPath)
            .Select(path => Path.Combine(path, "git.exe"))
            .FirstOrDefault(File.Exists);
    }

    private static string? Field(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static object Success(string status) => new { ok = true, status };
    private static object Failure(string status) => new { ok = false, status = string.IsNullOrWhiteSpace(status) ? "Git 操作未完成。" : status };
    internal sealed record Worktree(string Path, string? Branch, bool Primary, bool Locked, bool Prunable, bool Bare);
    internal sealed record ChangedFile(string Path, char Index, char Working);
    private sealed record ComparisonFile(string Path, char Status);
    private sealed record GitResult(int ExitCode, string Output, string Error, bool Truncated);
    private sealed class GitProblem(string message) : Exception(message);
}
