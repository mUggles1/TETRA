using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed partial class GitProjectBridge
{
    private static readonly Regex DevSegmentRegex = new(@"^[a-z0-9][a-z0-9_-]{2,48}$", RegexOptions.Compiled);
    private static readonly Regex DevRefRegex = new(@"^refs/tetra/dev/(?:[a-z0-9][a-z0-9_-]{2,48}/[a-z0-9][a-z0-9_-]{2,48}/(base|verified)|integrate/[a-z0-9][a-z0-9_-]{2,48}/tree|adoptions/(?:latest|[a-z0-9][a-z0-9_-]{2,64})|conflicts/[a-z0-9][a-z0-9_-]{2,64})$", RegexOptions.Compiled);

    internal static bool IsValidDevSegment([NotNullWhen(true)] string? value) =>
        !string.IsNullOrWhiteSpace(value) && DevSegmentRegex.IsMatch(value.Trim());

    internal static bool IsDevRefName([NotNullWhen(true)] string? refName) =>
        !string.IsNullOrWhiteSpace(refName) && DevRefRegex.IsMatch(refName.Trim());

    internal static string GetDevParentDirectory(string root)
    {
        string trimmed = Path.GetFullPath(root).TrimEnd('\\', '/');
        string? rootParent = Path.GetDirectoryName(trimmed);
        string repoName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(rootParent)
            ? ""
            : Path.GetFullPath(Path.Combine(rootParent, repoName + "-tetra-dev"));
    }

    internal static bool IsSafeDevWorktreePath(string root, [NotNullWhen(true)] string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath)) return false;
        string fullRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
        string fullCand = Path.GetFullPath(candidatePath).TrimEnd('\\', '/');
        if (WindowsPath.Equals(fullRoot, fullCand)) return false;
        string devParent = GetDevParentDirectory(fullRoot).TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(devParent)) return false;
        // Must be exactly 2 levels under <repo>-tetra-dev: <devParent>\<batchId>\<taskKey>
        string? batchDir = Path.GetDirectoryName(fullCand)?.TrimEnd('\\', '/');
        string? parentDir = batchDir is null ? null : Path.GetDirectoryName(batchDir)?.TrimEnd('\\', '/');
        if (batchDir is null || parentDir is null || !WindowsPath.Equals(parentDir, devParent)) return false;
        string batchName = Path.GetFileName(batchDir);
        string taskName = Path.GetFileName(fullCand);
        return IsValidDevSegment(batchName) && IsValidDevSegment(taskName);
    }

    private static async Task<List<string>> DetectInProgressGitOpsAsync(string git, string checkout)
    {
        var ops = new List<string>();
        var gitDirRes = await Run(git, checkout, ["rev-parse", "--git-dir"]);
        if (gitDirRes.ExitCode != 0) return ops;
        string rawGitDir = gitDirRes.Output.Trim();
        string gitDir = Path.IsPathFullyQualified(rawGitDir)
            ? Path.GetFullPath(rawGitDir)
            : Path.GetFullPath(Path.Combine(checkout, rawGitDir));
        if (!Directory.Exists(gitDir)) return ops;

        var checks = new (string Path, string Label, bool IsDir)[]
        {
            ("MERGE_HEAD", "正在进行的合并 (merge)", false),
            ("CHERRY_PICK_HEAD", "正在进行的拣选 (cherry-pick)", false),
            ("REVERT_HEAD", "正在进行的回退 (revert)", false),
            ("BISECT_LOG", "正在进行的二分排查 (bisect)", false),
            ("rebase-merge", "正在进行的变基 (rebase-merge)", true),
            ("rebase-apply", "正在进行的变基/补丁 (rebase-apply)", true),
            ("sequencer", "未完成的序列操作 (sequencer)", true)
        };
        foreach (var (rel, label, isDir) in checks)
        {
            string full = Path.Combine(gitDir, rel);
            if (isDir ? Directory.Exists(full) : File.Exists(full))
                ops.Add(label);
        }
        return ops;
    }

    // Computes an exact content tree hash for the whole worktree using a disposable
    // temporary GIT_INDEX_FILE initialized from the baseline tree (preserving tracked
    // files that also match .gitignore), then applies tracked updates/deletions (add -u)
    // and non-ignored untracked additions (ls-files --others --exclude-standard).
    internal static async Task<(string TreeHash, List<string> ChangedPaths)> ComputeWorktreeTreeAsync(
        string git, string workDir, string? compareCommit = null, string? baselineCommit = null)
    {
        string? baseTree = baselineCommit;
        if (string.IsNullOrWhiteSpace(baseTree) || !IsCommitHash(baseTree))
        {
            var head = await Run(git, workDir, ["rev-parse", "--verify", "HEAD^{commit}"]);
            if (head.ExitCode == 0) baseTree = head.Output.Trim();
        }

        string tempIndex = Path.Combine(Path.GetTempPath(), $"tetra-idx-{Guid.NewGuid():N}.idx");
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = tempIndex };
        try
        {
            if (File.Exists(tempIndex)) File.Delete(tempIndex);
            if (!string.IsNullOrWhiteSpace(baseTree) && IsCommitHash(baseTree))
            {
                var readTree = await Run(git, workDir, ["read-tree", baseTree], env);
                if (readTree.ExitCode != 0)
                    throw new GitProblem("无法从基线初始化临时索引：" + readTree.Error.Trim());
                // Refresh tracked entries (preserves unchanged tracked+ignored files like keep.tmp,
                // while accurately capturing edits and intentional deletions of tracked files).
                var addTracked = await Run(git, workDir, ["add", "-u"], env);
                if (addTracked.ExitCode != 0)
                    throw new GitProblem("无法扫描已跟踪文件变动：" + addTracked.Error.Trim());
            }

            // Collect ONLY non-ignored untracked files; newly created ignored files are excluded.
            var others = await Run(git, workDir, ["ls-files", "--others", "--exclude-standard", "-z"], env);
            if (others.ExitCode != 0 || others.Truncated)
                throw new GitProblem("无法扫描新增未跟踪文件：" + others.Error.Trim());
            var untracked = others.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .ToList();
            if (untracked.Any(name => !IsValidRelativePath(name)))
                throw new GitProblem("工作区中有无法安全处理的路径，已保留现场。");
            if (untracked.Count > 0)
            {
                // 使用 --pathspec-from-file=- --pathspec-file-nul 单进程纳管任意批量新增文件，避免大项目分批起停子进程与命令行长度上限。
                var nulPayload = Encoding.UTF8.GetBytes(string.Join('\0', untracked) + "\0");
                var addNew = await RunWithStdinAsync(git, workDir, ["add", "--pathspec-from-file=-", "--pathspec-file-nul"], nulPayload, env);
                if (addNew.ExitCode != 0)
                    throw new GitProblem("无法纳入新增文件到快照：" + addNew.Error.Trim());
            }

            var write = await Run(git, workDir, ["write-tree"], env);
            if (write.ExitCode != 0)
                throw new GitProblem("无法生成工作区树指纹：" + write.Error.Trim());
            string treeHash = write.Output.Trim();
            if (!IsCommitHash(treeHash))
                throw new GitProblem("工作区树指纹格式异常。");

            var changed = new List<string>();
            if (!string.IsNullOrWhiteSpace(compareCommit) && IsCommitHash(compareCommit))
            {
                var diffNames = await Run(git, workDir, ["diff-tree", "-r", "--name-only", "-z", compareCommit, treeHash]);
                if (diffNames.ExitCode == 0)
                {
                    changed.AddRange(diffNames.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries));
                }
            }
            return (treeHash, changed);
        }
        finally
        {
            try { if (File.Exists(tempIndex)) File.Delete(tempIndex); } catch { }
        }
    }

    private static async Task<object> DevPreflight(string git, string root, string checkout)
    {
        var headRes = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0)
        {
            return new
            {
                ok = true,
                isGit = true,
                clean = false,
                canIsolate = false,
                root,
                checkout,
                branch = (string?)null,
                headCommit = (string?)null,
                reasons = new[] { "当前 Git 仓库还没有初始提交，无法创建隔离工作树。" },
                stagedCount = 0,
                unstagedCount = 0,
                untrackedCount = 0,
                ignoredCount = 0,
                inProgressOps = Array.Empty<string>()
            };
        }
        string headCommit = headRes.Output.Trim();
        var brRes = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string? branch = brRes.ExitCode == 0 ? BranchName(brRes.Output.Trim()) : null;

        var inProgressOps = await DetectInProgressGitOpsAsync(git, checkout);
        // 先严格检测已暂存/未暂存/未跟踪变动，再独立以折叠模式统计忽略项，避免大型仓库大量散落忽略文件撑爆输出上限导致干净项目预检失败。
        var statusRes = await Require(git, checkout, StatusArgs);
        var allEntries = ParseStatus(statusRes.Output);

        int stagedCount = 0, unstagedCount = 0, untrackedCount = 0, ignoredCount = 0;
        var sampleDirty = new List<string>();
        foreach (var f in allEntries)
        {
            if (f.Index == '?' && f.Working == '?')
            {
                untrackedCount++;
                if (sampleDirty.Count < 6) sampleDirty.Add($"[未跟踪] {f.Path}");
                continue;
            }
            if (f.Index != ' ') stagedCount++;
            if (f.Working != ' ') unstagedCount++;
            if (sampleDirty.Count < 6) sampleDirty.Add($"[{f.Index}{f.Working}] {f.Path}");
        }
        var ignoredRes = await Run(git, checkout, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=normal", "--ignored=traditional", "--ignore-submodules=none"]);
        if (ignoredRes.ExitCode == 0 && ignoredRes.Output.Length > 0)
        {
            foreach (var f in ParseStatus(ignoredRes.Output))
            {
                if (f.Index == '!' && f.Working == '!') ignoredCount++;
            }
        }

        var reasons = new List<string>();
        foreach (var op in inProgressOps)
            reasons.Add($"目标工作区存在{op}，请先完成或中止后再开启隔离并行。");
        if (stagedCount > 0) reasons.Add($"存在 {stagedCount} 个已暂存文件未提交。");
        if (unstagedCount > 0) reasons.Add($"存在 {unstagedCount} 个未暂存修改。");
        if (untrackedCount > 0) reasons.Add($"存在 {untrackedCount} 个未跟踪文件。");
        if (sampleDirty.Count > 0)
            reasons.Add("示例：" + string.Join("、", sampleDirty) + "（TETRA 不会自动执行 git stash 或切换分支，请先手动提交或暂存）。");

        bool clean = inProgressOps.Count == 0 && stagedCount == 0 && unstagedCount == 0 && untrackedCount == 0;
        return new
        {
            ok = true,
            isGit = true,
            clean,
            canIsolate = clean,
            root,
            checkout,
            branch,
            headCommit,
            reasons = reasons.ToArray(),
            stagedCount,
            unstagedCount,
            untrackedCount,
            ignoredCount,
            inProgressOps = inProgressOps.ToArray()
        };
    }

    private static async Task<object> DevCreateWorktree(string git, string root, string checkout, JsonElement body)
    {
        string? batchId = Field(body, "batchId")?.Trim().ToLowerInvariant();
        string? taskKey = Field(body, "taskKey")?.Trim().ToLowerInvariant();
        string? requestedBase = Field(body, "baseCommit")?.Trim();

        if (!IsValidDevSegment(batchId) || !IsValidDevSegment(taskKey))
            return Failure("隔离批次或任务标识无效。");

        string baseCommit;
        if (IsCommitHash(requestedBase))
        {
            var verify = await Run(git, root, ["rev-parse", "--verify", requestedBase + "^{commit}"]);
            if (verify.ExitCode != 0) return Failure("指定的基线提交在当前仓库中不存在。");
            baseCommit = verify.Output.Trim();
        }
        else
        {
            var head = await Run(git, checkout, ["rev-parse", "--verify", "HEAD^{commit}"]);
            if (head.ExitCode != 0) return Failure("目标工作区没有有效提交，无法创建隔离工作树。");
            baseCommit = head.Output.Trim();
        }

        // 收集并校验所有上游 verifiedCommit（若存在依赖）
        var upstreams = new List<(string TaskId, string Title, string Commit, string RefName)>();
        if (body.TryGetProperty("upstreams", out var upEl) && upEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in upEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string tid = Field(item, "taskId") ?? "";
                string title = Field(item, "title") ?? tid;
                string commit = (Field(item, "verifiedCommit") ?? "").Trim();
                string refName = (Field(item, "verifiedRef") ?? "").Trim();
                if (!IsCommitHash(commit))
                    return Failure($"上游任务「{title}」缺少有效的成果快照提交，已停止启动下游任务。");
                var chk = await Run(git, root, ["rev-parse", "--verify", commit + "^{commit}"]);
                if (chk.ExitCode != 0)
                    return Failure($"上游任务「{title}」的成果快照已丢失，请重新验证上游任务。");
                if (!string.IsNullOrEmpty(refName))
                {
                    if (!IsDevRefName(refName))
                        return Failure($"上游任务「{title}」的临时引用名称不合法。");
                    var refChk = await Run(git, root, ["show-ref", "--verify", "--", refName]);
                    if (refChk.ExitCode != 0)
                        return Failure($"上游任务「{title}」的托管引用已不存在，请重新验证上游。");
                }
                if (!upstreams.Any(u => string.Equals(u.Commit, commit, StringComparison.OrdinalIgnoreCase)))
                    upstreams.Add((tid, title, commit, refName));
            }
        }

        string devParent = GetDevParentDirectory(root);
        if (string.IsNullOrEmpty(devParent))
            return Failure("无法确定仓库同级隔离目录。");
        string batchDir = Path.Combine(devParent, batchId!);
        string target = Path.Combine(batchDir, taskKey!);
        if (!IsSafeDevWorktreePath(root, target))
            return Failure("隔离工作树路径未通过安全边界校验。");
        if (Path.Exists(target))
            return Failure($"隔离目录已存在（{target}），已拒绝覆盖。请先清理旧批次或重新生成批次。");

        string baseRef = $"refs/tetra/dev/{batchId}/{taskKey}/base";
        bool createdWorktree = false;
        bool createdBaseRef = false;
        try
        {
            Directory.CreateDirectory(batchDir);
            await Require(git, root, ["worktree", "add", "--detach", "--", target, baseCommit]);
            createdWorktree = true;

            string inputCommit = baseCommit;
            var synthesizedFrom = new List<string>();

            // 若依赖多个上游（例如 C 依赖 A 和 B），使用 git merge-tree --write-tree 合成上游真实代码
            foreach (var up in upstreams)
            {
                if (string.Equals(inputCommit, baseCommit, StringComparison.OrdinalIgnoreCase))
                {
                    // 第一个上游：如果它是 baseCommit 的后代，直接采纳其 commit 即可，保留真实父提交链
                    var isAnc = await Run(git, root, ["merge-base", "--is-ancestor", baseCommit, up.Commit]);
                    if (isAnc.ExitCode == 0)
                    {
                        inputCommit = up.Commit;
                        synthesizedFrom.Add(up.Title);
                        continue;
                    }
                }

                // 后续上游或并行分支：执行无工作区三方合并（Git 自动基于真实父提交拓扑去重共同祖先）
                var mergeRes = await Run(git, root, ["merge-tree", "--write-tree", "--name-only", "--no-messages", inputCommit, up.Commit]);
                if (mergeRes.ExitCode != 0)
                {
                    var conflictLines = mergeRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Skip(1)
                        .Select(l => l.Trim())
                        .Where(l => l.Length > 0 && !l.StartsWith("CONFLICT", StringComparison.Ordinal))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    // 回滚半成品 Worktree
                    await CleanupSingleDevWorktreeQuietAsync(git, root, target, null);
                    return new
                    {
                        ok = false,
                        conflicted = true,
                        conflicts = conflictLines,
                        conflictUpstream = up.Title,
                        status = $"加载上游「{up.Title}」的成果时发生文件冲突" +
                            (conflictLines.Length > 0 ? $"（涉及：{string.Join("、", conflictLines.Take(6))}）" : "") +
                            "，已暂停当前任务，请先解决冲突后再继续。"
                    };
                }
                string mergedTree = mergeRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                if (!IsCommitHash(mergedTree))
                    throw new GitProblem("上游合成返回的树哈希无效。");

                var commitTree = await Require(git, root, [
                    "-c", "user.name=TETRA Dev", "-c", "user.email=tetra-dev@local",
                    "commit-tree", mergedTree, "-p", inputCommit, "-p", up.Commit,
                    "-m", $"tetra-dev-input: {taskKey} <- {up.Title}"
                ]);
                inputCommit = commitTree.Output.Trim();
                synthesizedFrom.Add(up.Title);
            }

            if (!string.Equals(inputCommit, baseCommit, StringComparison.OrdinalIgnoreCase))
            {
                await Require(git, target, ["checkout", "--detach", "--force", inputCommit]);
            }

            await Require(git, root, ["update-ref", baseRef, inputCommit]);
            createdBaseRef = true;

            // 二次核对 Git worktree 注册表与归属
            var registered = await Worktrees(git, root);
            bool found = registered.Any(w => WindowsPath.Equals(w.Path, target) && !w.Primary && !w.Prunable && !w.Bare);
            if (!found)
                throw new GitProblem("新建的隔离工作树未能通过 Git 注册校验。");

            var (inputTree, _) = await ComputeWorktreeTreeAsync(git, target, null, inputCommit);
            return new
            {
                ok = true,
                batchId,
                taskKey,
                workDir = Path.GetFullPath(target),
                baseCommit,
                inputCommit,
                inputRef = baseRef,
                inputTree,
                synthesizedFrom = synthesizedFrom.ToArray(),
                status = synthesizedFrom.Count > 0
                    ? $"已创建隔离工作树并加载 {synthesizedFrom.Count} 项上游成果。"
                    : "已创建干净隔离工作树。"
            };
        }
        catch (Exception ex)
        {
            if (createdWorktree || createdBaseRef)
                await CleanupSingleDevWorktreeQuietAsync(git, root, target, createdBaseRef ? baseRef : null);
            return Failure("创建隔离工作树失败：" + ex.Message);
        }
    }

    private static async Task CleanupSingleDevWorktreeQuietAsync(string git, string root, string target, string? refName)
    {
        try
        {
            if (!Directory.Exists(target) || !IsSafeDevWorktreePath(root, target)) return;
            var status = await Require(git, target, [.. StatusArgs, "--ignored=matching"]);
            if (status.Output.Length != 0) return;
            var head = (await Require(git, target, ["rev-parse", "HEAD"])).Output.Trim();
            if ((await Run(git, root, ["worktree", "remove", "--", target])).ExitCode != 0) return;
            if (IsDevRefName(refName))
                await Run(git, root, ["update-ref", "-d", refName!, head]);
        }
        catch { }
    }

    private static async Task<object> DevSnapshot(string git, string root, List<Worktree> worktrees, JsonElement body)
    {
        string? batchId = Field(body, "batchId")?.Trim().ToLowerInvariant();
        string? taskKey = Field(body, "taskKey")?.Trim().ToLowerInvariant();
        string? workDir = Field(body, "workDir");
        string? inputCommit = Field(body, "inputCommit")?.Trim();
        string? expectedTree = Field(body, "expectedTree")?.Trim();
        bool commitSnapshot = !(body.TryGetProperty("commit", out var cEl) && cEl.ValueKind == JsonValueKind.False);

        if (!IsValidDevSegment(batchId) || !IsValidDevSegment(taskKey))
            return Failure("快照参数无效。");
        if (!IsSafeDevWorktreePath(root, workDir) || !Directory.Exists(workDir))
            return Failure("隔离工作树目录无效或已被外部移除。");

        var reg = worktrees.Find(w => WindowsPath.Equals(w.Path, workDir) && !w.Primary && !w.Prunable && !w.Bare);
        if (reg is null)
            return Failure("该目录不再是当前仓库已注册的隔离工作树。");

        var (treeHash, changedPaths) = await ComputeWorktreeTreeAsync(git, reg.Path, inputCommit, inputCommit);
        if (!string.IsNullOrEmpty(expectedTree) && !string.Equals(expectedTree, treeHash, StringComparison.OrdinalIgnoreCase))
        {
            return new
            {
                ok = false,
                drifted = true,
                currentTree = treeHash,
                expectedTree,
                status = "检测到隔离工作区在验证期间发生外部修改，原有测试与审查证明已失效，请重新验证。"
            };
        }

        if (!commitSnapshot)
        {
            return new
            {
                ok = true,
                currentTree = treeHash,
                hasChanges = changedPaths.Count > 0,
                changedFiles = changedPaths.ToArray()
            };
        }

        if (!IsCommitHash(inputCommit))
            return Failure("缺少有效的任务输入基线提交。");

        var commitArgs = new List<string>
        {
            "-c", "user.name=TETRA Dev", "-c", "user.email=tetra-dev@local",
            "commit-tree", treeHash, "-p", inputCommit,
            "-m", $"tetra-dev-verified: {batchId}/{taskKey}"
        };
        var commitRes = await Require(git, root, [.. commitArgs]);
        string verifiedCommit = commitRes.Output.Trim();
        string verifiedRef = $"refs/tetra/dev/{batchId}/{taskKey}/verified";
        await Require(git, root, ["update-ref", verifiedRef, verifiedCommit]);

        return new
        {
            ok = true,
            verifiedCommit,
            verifiedRef,
            verifiedTree = treeHash,
            hasChanges = changedPaths.Count > 0,
            changedFiles = changedPaths.ToArray(),
            status = "已记录任务验收快照。"
        };
    }

    private static async Task<object> DevInspect(string git, string root, List<Worktree> worktrees, JsonElement body)
    {
        if (!body.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            return Failure("缺少待检查的隔离任务清单。");

        var results = new List<object>();
        foreach (var item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string taskId = Field(item, "taskId") ?? "";
            string? workDir = Field(item, "workDir");
            string? inputRef = Field(item, "inputRef");
            string? verifiedCommit = Field(item, "verifiedCommit")?.Trim();
            string? verifiedRef = Field(item, "verifiedRef")?.Trim();
            string? verifiedTree = Field(item, "verifiedTree")?.Trim();

            bool safePath = IsSafeDevWorktreePath(root, workDir);
            bool dirExists = safePath && Directory.Exists(workDir!);
            var reg = dirExists
                ? worktrees.Find(w => WindowsPath.Equals(w.Path, workDir) && !w.Primary && !w.Prunable && !w.Bare)
                : null;
            bool registered = reg is not null;

            bool inputRefOk = true;
            if (!string.IsNullOrEmpty(inputRef))
                inputRefOk = IsDevRefName(inputRef) && (await Run(git, root, ["show-ref", "--verify", "--", inputRef])).ExitCode == 0;

            bool verifiedCommitOk = true;
            string? commitTree = null;
            if (!string.IsNullOrEmpty(verifiedCommit))
            {
                if (!IsCommitHash(verifiedCommit))
                {
                    verifiedCommitOk = false;
                }
                else
                {
                    var ct = await Run(git, root, ["rev-parse", "--verify", verifiedCommit + "^{tree}"]);
                    verifiedCommitOk = ct.ExitCode == 0;
                    if (verifiedCommitOk) commitTree = ct.Output.Trim();
                }
            }

            bool verifiedRefOk = true;
            if (!string.IsNullOrEmpty(verifiedRef))
            {
                if (!IsDevRefName(verifiedRef))
                {
                    verifiedRefOk = false;
                }
                else
                {
                    var refRes = await Run(git, root, ["show-ref", "--verify", "--hash", "--", verifiedRef]);
                    if (refRes.ExitCode != 0) verifiedRefOk = false;
                    else if (!string.IsNullOrEmpty(verifiedCommit))
                        verifiedRefOk = string.Equals(refRes.Output.Trim(), verifiedCommit, StringComparison.OrdinalIgnoreCase);
                }
            }

            bool commitMatchesTree = true;
            if (!string.IsNullOrEmpty(verifiedTree) && !string.IsNullOrEmpty(commitTree))
                commitMatchesTree = string.Equals(commitTree, verifiedTree, StringComparison.OrdinalIgnoreCase);

            string? currentTree = null;
            bool modifiedSinceVerified = false;
            if (registered)
            {
                try
                {
                    (currentTree, _) = await ComputeWorktreeTreeAsync(git, reg!.Path);
                    if (!string.IsNullOrEmpty(verifiedTree))
                        modifiedSinceVerified = !string.Equals(currentTree, verifiedTree, StringComparison.OrdinalIgnoreCase);
                }
                catch { registered = false; }
            }

            bool snapshotValid = verifiedCommitOk && verifiedRefOk && commitMatchesTree;
            results.Add(new
            {
                taskId,
                workDir,
                safePath,
                dirExists,
                registered,
                inputRefOk,
                verifiedCommitOk,
                verifiedRefOk,
                snapshotValid,
                currentTree,
                modifiedSinceVerified,
                healthy = safePath && dirExists && registered && inputRefOk && snapshotValid && !modifiedSinceVerified
            });
        }
        return new { ok = true, items = results };
    }

    private sealed record CleanupTarget(string Path, string InputRef, string InputCommit, string VerifiedRef,
        string VerifiedCommit, string VerifiedTree);

    // A tree assembled with a temporary index does not represent staged-only edits.
    // Check the real index, working files, and both task refs independently on every pass.
    private static async Task<string?> CleanupBlocker(string git, string root, CleanupTarget t, Worktree? registration)
    {
        if (registration is null || registration.Primary || registration.Bare || registration.Locked ||
            registration.Prunable || registration.Branch is not null || !Directory.Exists(t.Path))
            return "工作树未登记、已锁定、属于本地分支或登记异常";
        if (!IsSafeDevWorktreePath(root, t.Path) ||
            new[] { t.Path, Path.GetDirectoryName(t.Path)!, GetDevParentDirectory(root), Path.Combine(t.Path, ".git") }
                .Any(path => !Path.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)))
            return "隔离目录缺失或包含链接，无法确认归属";

        var origin = await Require(git, root, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        var facts = (await Require(git, t.Path, ["rev-parse", "--path-format=absolute", "--git-common-dir",
            "--show-toplevel", "--absolute-git-dir", "HEAD", t.InputRef, t.VerifiedRef, t.VerifiedRef + "^{tree}"]))
            .Output.TrimEnd().Split('\n', StringSplitOptions.TrimEntries);
        if (facts.Length != 7 || !WindowsPath.Equals(Path.GetFullPath(origin.Output.Trim()), Path.GetFullPath(facts[0])) ||
            !WindowsPath.Equals(t.Path, Path.GetFullPath(facts[1])) || facts[3] != t.InputCommit ||
            facts[4] != t.InputCommit || facts[5] != t.VerifiedCommit || facts[6] != t.VerifiedTree)
            return "仓库、HEAD、输入引用或验收引用已变化";
        if (File.Exists(Path.Combine(facts[2], "index.lock")) ||
            (await DetectInProgressGitOpsAsync(git, t.Path)).Count > 0)
            return "正在执行 Git 操作或暂存区被锁定";
        var status = await Require(git, t.Path, [.. StatusArgs, "--ignored=matching"]);
        if (ParseStatus(status.Output).Any(f => f.Index == '!') ||
            (await Require(git, t.Path, ["ls-files", "--others", "--ignored", "--exclude-standard", "-z"])).Output.Length != 0)
            return "存在未纳入快照的忽略文件";
        var (tree, _) = await ComputeWorktreeTreeAsync(git, t.Path, baselineCommit: t.InputCommit);
        if (tree != t.VerifiedTree) return "工作区与已采纳快照不一致";
        var index = await Run(git, t.Path, ["diff-index", "--cached", "--quiet", "--no-ext-diff", "HEAD", "--"]);
        if (index.ExitCode != 0 || index.Truncated) return "暂存区有独立改动或无法核验";
        return null;
    }

    private static async Task<object> DevCleanup(string git, string root, List<Worktree> worktrees, JsonElement body)
    {
        bool dryRun = body.TryGetProperty("dryRun", out var flag) && flag.ValueKind == JsonValueKind.True;
        string? filter = Field(body, "batchId");
        if (!string.IsNullOrEmpty(filter) && !IsValidDevSegment(filter)) return Failure("批次标识无效。");

        HashSet<string> ReadSet(string key, bool paths)
        {
            var values = new HashSet<string>(paths ? WindowsPath : StringComparer.Ordinal);
            if (body.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var el in arr.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String && el.GetString() is string s)
                    {
                        if (!paths) values.Add(s);
                        else if (Path.IsPathFullyQualified(s)) values.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s)));
                    }
            return values;
        }
        var keep = ReadSet("keepPaths", true);
        var confirmed = ReadSet("expectedTargets", true);
        var confirmedRefs = ReadSet("expectedRefs", false);
        var targets = new Dictionary<string, CleanupTarget>(WindowsPath);
        if (body.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var spec in targetsEl.EnumerateArray())
            {
                if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("adopted", out var adopted) ||
                    adopted.ValueKind != JsonValueKind.True) continue;
                string? batch = Field(spec, "batchId"), task = Field(spec, "taskKey"), dir = Field(spec, "workDir");
                string? input = Field(spec, "inputCommit"), verified = Field(spec, "verifiedCommit"), tree = Field(spec, "verifiedTree");
                if (!IsValidDevSegment(batch) || !IsValidDevSegment(task) || !IsSafeDevWorktreePath(root, dir) ||
                    !IsCommitHash(input) || !IsCommitHash(verified) || !IsCommitHash(tree)) continue;
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                string prefix = $"refs/tetra/dev/{batch}/{task}/";
                if (!WindowsPath.Equals(path, Path.Combine(GetDevParentDirectory(root), batch!, task!)) ||
                    Field(spec, "inputRef") != prefix + "base" || Field(spec, "verifiedRef") != prefix + "verified") continue;
                if (!targets.TryAdd(path, new(path, prefix + "base", input!, prefix + "verified", verified!, tree!)))
                    keep.Add(path);
            }
        }

        var listed = new List<string>();
        var refs = new List<string>();
        var kept = new List<(string Path, string Reason)>();
        var removedWorktrees = new List<string>();
        var removedRefs = new List<string>();
        foreach (var reg in worktrees.Where(w => !w.Primary && !w.Bare && IsSafeDevWorktreePath(root, w.Path)))
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reg.Path));
            if (!string.IsNullOrEmpty(filter) && !WindowsPath.Equals(filter, Path.GetFileName(Path.GetDirectoryName(path)))) continue;
            if (keep.Contains(path) || !targets.TryGetValue(path, out var t))
            {
                kept.Add((path, "未采纳、已标记保护或缺少完整的任务归属记录"));
                continue;
            }
            if (!dryRun && (!confirmed.Contains(path) || !confirmedRefs.Contains(t.InputRef) || !confirmedRefs.Contains(t.VerifiedRef)))
            {
                kept.Add((path, "不在已确认的目录与引用清单内"));
                continue;
            }

            try
            {
                var current = dryRun ? reg : (await Worktrees(git, root)).Find(w => WindowsPath.Equals(w.Path, path));
                var reason = await CleanupBlocker(git, root, t, current);
                if (reason is not null) { kept.Add((path, reason)); continue; }
                if (dryRun)
                {
                    listed.Add(path);
                    refs.Add(t.InputRef);
                    refs.Add(t.VerifiedRef);
                    continue;
                }

                // The accepted files are intentionally uncommitted here. Never fall back to directory
                // deletion or prune other registrations if Git refuses this exact worktree.
                var rm = await Run(git, root, ["worktree", "remove", "--force", "--", path]);
                if (rm.ExitCode != 0 || Directory.Exists(path))
                {
                    kept.Add((path, "Git 未完成移除，已保留引用"));
                    continue;
                }
                removedWorktrees.Add(path);
                foreach (var (reference, oid) in new[] { (t.InputRef, t.InputCommit), (t.VerifiedRef, t.VerifiedCommit) })
                {
                    var drop = await Run(git, root, ["update-ref", "-d", reference, oid]);
                    if (drop.ExitCode == 0) removedRefs.Add(reference);
                    else kept.Add((reference, "引用已变化或被锁定，未移除"));
                }
            }
            catch (Exception ex) { kept.Add((path, "校验或清理未完成，保留现场供核对。" + ex.Message)); }
        }
        if (dryRun)
            return new { ok = true, dryRun, worktrees = listed, refs,
                keptWorktrees = kept.Select(k => new { path = k.Path, reason = k.Reason }).ToArray(),
                status = $"可清理 {listed.Count} 个已采纳工作树，已保护 {kept.Count} 项。" };
        return new { ok = true, dryRun, removedWorktrees, removedRefs,
            skipped = kept.Select(k => $"{k.Path}（{k.Reason}）").ToArray(),
            status = $"已安全清理 {removedWorktrees.Count} 个已采纳隔离工作树与 {removedRefs.Count} 条临时引用，保留 {kept.Count} 项。" };
    }
}
