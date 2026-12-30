using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

internal sealed partial class GitProjectBridge
{
    private static async Task<object> PrepareArena(string git, string root, string checkout, JsonElement body)
    {
        var agents = new List<string>();
        if (body.TryGetProperty("agents", out var agentsEl) && agentsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in agentsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                string id = (item.GetString() ?? "").Trim().ToLowerInvariant();
                if (id is ("gemini" or "codex" or "dsh" or "claude") && !agents.Contains(id, StringComparer.Ordinal))
                    agents.Add(id);
            }
        }
        if (agents.Count == 0)
            return Failure("缺少有效的竞技成员列表。");

        var headCheck = await Run(git, checkout, ["rev-parse", "--verify", "HEAD"]);
        if (headCheck.ExitCode != 0)
            return Failure("当前 Git 仓库还没有初始提交，无法创建隔离竞技 Worktree。");

        string? rootParent = Path.GetDirectoryName(root.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(rootParent) || !Directory.Exists(rootParent))
            return Failure("无法确定仓库同级目录来存放隔离竞技 Worktree。");

        string repoName = Path.GetFileName(root.TrimEnd('\\', '/'));
        string arenaParent = Path.Combine(rootParent, repoName + "-tetra-arena");
        Directory.CreateDirectory(arenaParent);

        string stamp = DateTime.Now.ToString("MMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
        var created = new List<(string Agent, string Branch, string Path)>();
        try
        {
            foreach (string agent in agents)
            {
                string branch = $"tetra/arena-{stamp}-{agent}";
                string target = Path.Combine(arenaParent, $"{stamp}-{agent}");
                await Require(git, checkout, ["worktree", "add", "--no-track", "-b", branch, "--", target, "HEAD"]);
                created.Add((agent, branch, target));
            }
        }
        catch (Exception ex)
        {
            // 中途失败回滚本次已创建的半成品隔离 Worktree 与临时分支
            foreach (var slot in created)
            {
                try { await Run(git, root, ["worktree", "remove", "--force", "--", slot.Path]); } catch { }
                try { await Run(git, root, ["branch", "-D", "--", slot.Branch]); } catch { }
            }
            return Failure("创建隔离竞技 Worktree 失败：" + ex.Message);
        }

        var current = await Run(git, checkout, ["symbolic-ref", "--quiet", "HEAD"]);
        string? baseBranch = current.ExitCode == 0 ? BranchName(current.Output.Trim()) : null;
        string baseCommit = headCheck.Output.Trim();
        return new
        {
            ok = true,
            arenaId = stamp,
            baseBranch,
            baseCommit,
            slots = created.Select(item => new { agent = item.Agent, branch = item.Branch, path = item.Path }).ToArray(),
            status = $"已为 {created.Count} 位成员创建独立隔离 Worktree。"
        };
    }

    internal static bool IsArenaBranchName([NotNullWhen(true)] string? branch) =>
        !string.IsNullOrWhiteSpace(branch) && ArenaBranchRegex.IsMatch(branch.Trim());

    internal static bool IsCommitHash([NotNullWhen(true)] string? hash) =>
        !string.IsNullOrWhiteSpace(hash) && CommitHashRegex.IsMatch(hash.Trim());

    internal static string GetArenaParentDirectory(string root)
    {
        string trimmed = Path.GetFullPath(root).TrimEnd('\\', '/');
        string? rootParent = Path.GetDirectoryName(trimmed);
        string repoName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(rootParent) ? "" : Path.GetFullPath(Path.Combine(rootParent, repoName + "-tetra-arena"));
    }

    internal static bool IsSafeArenaWorktreePath(string root, [NotNullWhen(true)] string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath)) return false;
        string fullRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
        string fullCand = Path.GetFullPath(candidatePath).TrimEnd('\\', '/');
        if (WindowsPath.Equals(fullRoot, fullCand)) return false;
        string arenaParent = GetArenaParentDirectory(fullRoot).TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(arenaParent)) return false;
        string? candParent = Path.GetDirectoryName(fullCand)?.TrimEnd('\\', '/');
        return candParent is not null && WindowsPath.Equals(candParent, arenaParent);
    }

    internal static async Task<string?> ResolveRepoRootAsync(string git, string folder)
    {
        var top = await Run(git, folder, ["rev-parse", "--show-toplevel"]);
        return top.ExitCode == 0 ? Path.GetFullPath(top.Output.TrimEnd('\r', '\n')) : null;
    }

    internal static Task<List<Worktree>> ListWorktreesAsync(string git, string root) => Worktrees(git, root);

    private static async Task<string> ResolveArenaBaseCommitAsync(string git, string root, string slotPath, string? requestedBaseCommit, string? baseBranch)
    {
        if (IsCommitHash(requestedBaseCommit))
        {
            var verify = await Run(git, root, ["rev-parse", "--verify", requestedBaseCommit!.Trim() + "^{commit}"]);
            if (verify.ExitCode == 0) return verify.Output.Trim();
        }
        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            var mb = await Run(git, slotPath, ["merge-base", "refs/heads/" + baseBranch.Trim(), "HEAD"]);
            if (mb.ExitCode == 0) return mb.Output.Trim();
        }
        var rootHead = await Run(git, root, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (rootHead.ExitCode == 0)
        {
            var mb = await Run(git, slotPath, ["merge-base", rootHead.Output.Trim(), "HEAD"]);
            if (mb.ExitCode == 0) return mb.Output.Trim();
            return rootHead.Output.Trim();
        }
        throw new GitProblem("无法确定隔离竞技的基线提交。");
    }

    private sealed record SlotDiffSummary(
        string Agent,
        string Branch,
        string Path,
        bool HasChanges,
        int TotalAdditions,
        int TotalDeletions,
        bool Truncated,
        IReadOnlyList<object> Files,
        string Patch)
    {
        public string Snapshot => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Patch)));
    }

    private static async Task<SlotDiffSummary> CollectSlotDiffAsync(string git, string root, string slotPath, string agent, string branch, string baseCommit, string? filterFile = null)
    {
        if (filterFile is not null && !IsValidRelativePath(filterFile))
            throw new GitProblem("筛选的文件路径无效。");

        var trackedArgs = new List<string>(DiffArgs) { baseCommit };
        if (filterFile is not null) { trackedArgs.Add("--"); trackedArgs.Add(filterFile); }
        var trackedPatchRes = await Run(git, slotPath, [.. trackedArgs]);
        if (trackedPatchRes.ExitCode != 0)
            throw new GitProblem($"读取 {agent} 差异失败：{trackedPatchRes.Error.Trim()}");

        var trackedNameArgs = new List<string>(DiffArgs) { "--name-status", "-z", baseCommit };
        if (filterFile is not null) { trackedNameArgs.Add("--"); trackedNameArgs.Add(filterFile); }
        var trackedNamesRes = await Run(git, slotPath, [.. trackedNameArgs]);

        var trackedNumArgs = new List<string>(DiffArgs) { "--numstat", "-z", baseCommit };
        if (filterFile is not null) { trackedNumArgs.Add("--"); trackedNumArgs.Add(filterFile); }
        var trackedNumRes = await Run(git, slotPath, [.. trackedNumArgs]);

        var statusMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (trackedNamesRes.ExitCode == 0)
        {
            var parts = trackedNamesRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < parts.Length; i += 2)
                statusMap[parts[i + 1]] = parts[i][..1];
        }

        var files = new List<object>();
        int totalAdd = 0, totalDel = 0;
        if (trackedNumRes.ExitCode == 0)
        {
            foreach (string entry in trackedNumRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var cols = entry.Split('\t');
                if (cols.Length < 3) continue;
                int add = int.TryParse(cols[0], out int a) ? a : 0;
                int del = int.TryParse(cols[1], out int d) ? d : 0;
                string fpath = cols[2];
                totalAdd += add;
                totalDel += del;
                files.Add(new { path = fpath, status = statusMap.GetValueOrDefault(fpath, "M"), additions = add, deletions = del });
            }
        }

        var patchBuilder = new StringBuilder();
        if (!string.IsNullOrEmpty(trackedPatchRes.Output))
            patchBuilder.Append(trackedPatchRes.Output);
        bool truncated = trackedPatchRes.Truncated;

        // 同时采集未跟踪的新增文件，确保竞技成员新建的未提交文件也能进入并排 Diff 与采纳补丁
        var untrackedRes = await Run(git, slotPath, ["ls-files", "--others", "--exclude-standard", "-z"]);
        if (untrackedRes.ExitCode == 0)
        {
            var untrackedPaths = untrackedRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(IsValidRelativePath)
                .Where(p => filterFile is null || string.Equals(p, filterFile, StringComparison.Ordinal))
                .ToList();
            foreach (string rel in untrackedPaths)
            {
                var uDiff = await Run(git, slotPath, [.. DiffArgs, "--no-index", "--", "/dev/null", rel]);
                // git diff --no-index 有差异时退出码为 1
                if (uDiff.ExitCode is 0 or 1 && !string.IsNullOrEmpty(uDiff.Output))
                {
                    int addLines = uDiff.Output.Split('\n').Count(l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal));
                    totalAdd += addLines;
                    files.Add(new { path = rel, status = "A", additions = addLines, deletions = 0 });
                    if (patchBuilder.Length < OutputLimit)
                    {
                        if (patchBuilder.Length > 0 && patchBuilder[^1] != '\n') patchBuilder.Append('\n');
                        int take = Math.Min(uDiff.Output.Length, OutputLimit - patchBuilder.Length);
                        patchBuilder.Append(uDiff.Output, 0, take);
                        if (take < uDiff.Output.Length || uDiff.Truncated) truncated = true;
                    }
                    else
                    {
                        truncated = true;
                    }
                }
            }
        }

        string patch = patchBuilder.ToString();
        bool hasChanges = files.Count > 0 || !string.IsNullOrWhiteSpace(patch);
        return new SlotDiffSummary(agent, branch, slotPath, hasChanges, totalAdd, totalDel, truncated, files, patch);
    }

    private static async Task<object> ArenaDiff(string git, string root, List<Worktree> worktrees, JsonElement body)
    {
        string? requestedBaseCommit = Field(body, "baseCommit");
        string? baseBranch = Field(body, "baseBranch");
        string? filterFile = Field(body, "file");
        if (string.IsNullOrWhiteSpace(filterFile)) filterFile = null;

        if (!body.TryGetProperty("slots", out var slotsEl) || slotsEl.ValueKind != JsonValueKind.Array)
            return Failure("缺少竞技槽位列表。");

        var results = new List<object>();
        foreach (var item in slotsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string agent = (Field(item, "agent") ?? "").Trim().ToLowerInvariant();
            string? path = Field(item, "path");
            if (agent is not ("gemini" or "codex" or "dsh" or "claude") || !IsSafeArenaWorktreePath(root, path) || !Directory.Exists(path))
                continue;
            var reg = worktrees.Find(w => WindowsPath.Equals(w.Path, path) && !w.Primary && !w.Prunable && !w.Bare);
            if (reg is null || !IsArenaBranchName(reg.Branch)) continue;

            string baseCommit = await ResolveArenaBaseCommitAsync(git, root, reg.Path, requestedBaseCommit, baseBranch);
            var summary = await CollectSlotDiffAsync(git, root, reg.Path, agent, reg.Branch!, baseCommit, filterFile);
            results.Add(new
            {
                agent = summary.Agent,
                branch = summary.Branch,
                path = summary.Path,
                baseCommit,
                hasChanges = summary.HasChanges,
                totalAdditions = summary.TotalAdditions,
                totalDeletions = summary.TotalDeletions,
                truncated = summary.Truncated,
                files = summary.Files,
                snapshot = summary.Snapshot,
                patch = summary.Patch
            });
        }
        return new { ok = true, slots = results };
    }

    private static async Task<object> AdoptArenaSlot(string git, string root, List<Worktree> worktrees, JsonElement body)
    {
        string agent = (Field(body, "agent") ?? "").Trim().ToLowerInvariant();
        string? slotPath = Field(body, "slotPath");
        string? requestedBaseCommit = Field(body, "baseCommit");
        string? baseBranch = Field(body, "baseBranch");
        string? customMessage = Field(body, "commitMessage")?.Trim();
        bool autoCommit = !(body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("autoCommit", out var acEl) &&
            acEl.ValueKind == JsonValueKind.False);

        if (agent is not ("gemini" or "codex" or "dsh" or "claude"))
            return Failure("无效的胜出成员标识。");
        if (!IsSafeArenaWorktreePath(root, slotPath) || !Directory.Exists(slotPath))
            return Failure("胜出槽位路径未通过隔离竞技安全校验。");
        var reg = worktrees.Find(w => WindowsPath.Equals(w.Path, slotPath) && !w.Primary && !w.Prunable && !w.Bare);
        if (reg is null || !IsArenaBranchName(reg.Branch))
            return Failure("胜出槽位不是当前仓库已注册的隔离竞技 Worktree。");

        string baseCommit = await ResolveArenaBaseCommitAsync(git, root, reg.Path, requestedBaseCommit, baseBranch);
        var diffSummary = await CollectSlotDiffAsync(git, root, reg.Path, agent, reg.Branch!, baseCommit);
        if (body.TryGetProperty("expectedSnapshot", out var expected) && expected.GetString() != diffSummary.Snapshot)
            return Failure("确认后候选代码发生变化，请重新测试并确认采纳。");
        if (!diffSummary.HasChanges || string.IsNullOrWhiteSpace(diffSummary.Patch))
            return Failure($"成员 {agent} 的竞技槽位没有可采纳的代码改动。");
        if (diffSummary.Truncated)
            return Failure("胜出槽位补丁超出安全上限，请缩小改动范围或手动合并分支。");

        var headRes = await Run(git, root, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0)
            return Failure("主工作区缺少有效的 HEAD 提交。");
        string preHead = headRes.Output.Trim();

        string? backupStashHash = null;
        string tempPatch = Path.Combine(Path.GetTempPath(), $"tetra-adopt-{Guid.NewGuid():N}.patch");
        try
        {
            await File.WriteAllTextAsync(tempPatch, diffSummary.Patch, new UTF8Encoding(false));
            var dirtyCheck = await Require(git, root, StatusArgs);
            if (dirtyCheck.Output.Length > 0)
            {
                string stashMsg = $"tetra-arena-backup-{Guid.NewGuid():N}-{agent}";
                var push = await Run(git, root, ["stash", "push", "--include-untracked", "-m", stashMsg]);
                if (push.ExitCode != 0)
                    return Failure($"创建备份 Stash 失败，请检查工作区及 Stash 列表（{stashMsg}）：{push.Error.Trim()}");
                var list = await Require(git, root, ["stash", "list", "--format=%H%x00%s"]);
                backupStashHash = list.Output.Split('\n')
                    .Select(line => line.TrimEnd('\r').Split('\0'))
                    .FirstOrDefault(parts => parts.Length == 2 && parts[1].EndsWith(": " + stashMsg, StringComparison.Ordinal))?[0];
                if (!IsCommitHash(backupStashHash))
                    return Failure($"未能确认备份 Stash（{stashMsg}），采纳已停止。请检查工作区和 Stash 列表。");
            }

            async Task<object> StopAdoption(string reason)
            {
                var restored = await RestoreBackupStashIfAnyAsync(git, root, preHead, backupStashHash);
                return new { ok = false, backupStashHash, stashStatus = restored.State, status = $"{reason} {restored.Message}".Trim() };
            }

            var clean = await Require(git, root, StatusArgs);
            if (clean.Output.Length > 0)
                return await StopAdoption("采纳期间工作区出现改动：" + clean.Output.Replace('\0', ' ').Trim());

            // Apply against the clean index/worktree. Without --3way Git rejects a
            // nonmatching patch instead of leaving merge conflict entries.
            var applyArgs = autoCommit ? new[] { "apply", "--index", tempPatch } : new[] { "apply", tempPatch };
            var applyRes = await Run(git, root, applyArgs);
            if (applyRes.ExitCode != 0)
                return await StopAdoption("应用竞技补丁失败，请检查是否有部分应用的改动：" + applyRes.Error.Trim());

            if (!autoCommit)
            {
                return new
                {
                    ok = true,
                    agent,
                    branch = reg.Branch,
                    preHead,
                    adoptedCommit = "",
                    autoCommit = false,
                    backupStashHash,
                    changedFiles = diffSummary.Files.Count,
                    status = $"已将 {PipelineEngine.AgentName(agent)} 的方案应用到主工作区（未自动提交，影响 {diffSummary.Files.Count} 个文件）。" +
                        (backupStashHash is null ? " 可打开 Git 面板审阅并提交。" : $" 原有改动保存在 Stash {backupStashHash}。")
                };
            }

            // --index already stages the patch. Avoid staging unrelated untracked files.
            var staged = await Run(git, root, ["diff", "--cached", "--quiet"]);
            if (staged.ExitCode != 1)
                return await StopAdoption("补丁没有可提交的暂存改动，或无法检查索引。");

            string commitMsg = string.IsNullOrWhiteSpace(customMessage)
                ? $"chore(arena): adopt {agent} ({reg.Branch})"
                : customMessage;
            var commitRes = await Run(git, root, ["commit", "-m", commitMsg]);
            if (commitRes.ExitCode != 0)
            {
                // 若临时仓库未配置 user.name/email，仅针对本次 commit 提供兜底身份，不修改用户 git config
                commitRes = await Run(git, root, ["-c", "user.name=TETRA Arena", "-c", "user.email=tetra-arena@local", "commit", "-m", commitMsg]);
            }
            if (commitRes.ExitCode != 0)
                return await StopAdoption("创建采纳提交失败，补丁可能仍在工作区或索引中：" + commitRes.Error.Trim());

            var newHead = await Require(git, root, ["rev-parse", "--verify", "HEAD^{commit}"]);
            string adoptedCommit = newHead.Output.Trim();
            return new
            {
                ok = true,
                agent,
                branch = reg.Branch,
                preHead,
                adoptedCommit,
                autoCommit = true,
                backupStashHash,
                changedFiles = diffSummary.Files.Count,
                status = $"已确认采纳 {PipelineEngine.AgentName(agent)} 的方案（提交 {adoptedCommit[..7]}，回滚目标 {preHead[..7]}）。" +
                    (backupStashHash is null ? "" : $" 原有改动保存在 Stash {backupStashHash}，回滚时会尝试恢复。")
            };
        }
        finally
        {
            if (File.Exists(tempPatch))
            {
                try { File.Delete(tempPatch); } catch { }
            }
        }
    }

    private static async Task<object> RollbackArenaAdoption(string git, string root, JsonElement body)
    {
        string? preHead = Field(body, "preHead")?.Trim();
        string? adoptedCommit = Field(body, "adoptedCommit")?.Trim();
        string? backupStashHash = Field(body, "backupStashHash")?.Trim();

        if (!IsCommitHash(preHead) || !IsCommitHash(adoptedCommit))
            return Failure("缺少有效的回滚基线或采纳提交哈希，拒绝执行回滚。");

        var headRes = await Run(git, root, ["rev-parse", "--verify", "HEAD^{commit}"]);
        if (headRes.ExitCode != 0)
            return Failure("无法读取主工作区当前 HEAD。");
        string currentHead = headRes.Output.Trim();
        bool atBase = string.Equals(currentHead, preHead, StringComparison.OrdinalIgnoreCase);
        if (!atBase && !string.Equals(currentHead, adoptedCommit, StringComparison.OrdinalIgnoreCase))
            return Failure($"主工作区 HEAD 已变更（当前 {currentHead[..7]}），已拒绝自动回滚。");

        var parent = await Run(git, root, ["rev-parse", "--verify", adoptedCommit + "^1"]);
        if (parent.ExitCode != 0 || !string.Equals(parent.Output.Trim(), preHead, StringComparison.OrdinalIgnoreCase))
            return Failure("采纳提交与回滚基线不匹配，已拒绝自动回滚。");

        if (!string.IsNullOrEmpty(backupStashHash))
        {
            var backup = await CheckBackupStashAsync(git, root, preHead, backupStashHash);
            if (backup is not null)
                return new { ok = false, stashStatus = backup.State, status = backup.Message };
        }

        var dirty = await Require(git, root, StatusArgs);
        if (dirty.Output.Length > 0)
            return Failure("主工作区有未提交改动，请先检查 Git 状态。若上次恢复已部分应用，请手动处理冲突。");

        if (!atBase)
            await Require(git, root, ["reset", "--keep", preHead]);

        var restored = await RestoreBackupStashIfAnyAsync(git, root, preHead, backupStashHash);
        return new
        {
            ok = restored.State is "restored" or "notNeeded",
            restoredHead = preHead,
            stashRestored = restored.State == "restored",
            stashStatus = restored.State,
            status = $"HEAD 已回到 {preHead[..7]}。{restored.Message}"
        };
    }

    private sealed record StashRestore(string State, string Message);

    private static async Task<StashRestore?> CheckBackupStashAsync(string git, string root, string preHead, string hash)
    {
        if (!IsCommitHash(hash))
            return new("missing", "备份 Stash 标识无效。");
        var list = await Run(git, root, ["stash", "list", "--format=%H"]);
        if (list.ExitCode != 0)
            return new("error", "无法读取 Stash 列表：" + list.Error.Trim());
        if (!list.Output.Split('\n').Any(line => string.Equals(line.Trim(), hash, StringComparison.OrdinalIgnoreCase)))
            return new("missing", $"Stash 列表中找不到备份 {hash}，请先检查备份。");
        var parent = await Run(git, root, ["rev-parse", "--verify", hash + "^1"]);
        if (parent.ExitCode != 0 || !string.Equals(parent.Output.Trim(), preHead, StringComparison.OrdinalIgnoreCase))
            return new("error", $"备份 Stash {hash} 与采纳前基线不匹配。");
        return null;
    }

    private static async Task<StashRestore> RestoreBackupStashIfAnyAsync(string git, string root, string preHead, string? hash)
    {
        if (string.IsNullOrEmpty(hash)) return new("notNeeded", "");
        var backup = await CheckBackupStashAsync(git, root, preHead, hash);
        if (backup is not null) return backup;
        var head = await Run(git, root, ["rev-parse", "--verify", "HEAD"]);
        var work = await Run(git, root, StatusArgs);
        if (head.ExitCode != 0 || !string.Equals(head.Output.Trim(), preHead, StringComparison.OrdinalIgnoreCase) ||
            work.ExitCode != 0 || work.Output.Length > 0)
            return new("blocked", $"工作区或 HEAD 已有变动，备份 {hash} 仍在 Stash 列表中。请先检查当前改动。");

        var apply = await Run(git, root, ["stash", "apply", "--index", hash]);
        if (apply.ExitCode == 0)
            return new("restored", $"已恢复原有暂存、未暂存和未跟踪改动，备份 {hash} 仍保留在 Stash 列表中。");

        var conflicts = await Run(git, root, ["ls-files", "--unmerged"]);
        string state = conflicts.ExitCode == 0 && conflicts.Output.Length > 0 ? "conflict" : "error";
        return new(state, $"Stash {hash} 恢复失败，备份已保留。工作区可能已部分恢复，请先检查 git status，再处理冲突或重试。{apply.Error.Trim()}");
    }

    private static async Task<object> CleanupArena(string git, string root, List<Worktree> worktrees, JsonElement body)
    {
        bool force = body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("force", out var fEl) && fEl.ValueKind == JsonValueKind.True;
        if (!body.TryGetProperty("slots", out var slotsEl) || slotsEl.ValueKind != JsonValueKind.Array)
            return Failure("缺少待清理的竞技槽位列表。");

        var removedWorktrees = new List<string>();
        var removedBranches = new List<string>();
        var skipped = new List<string>();

        foreach (var item in slotsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string? path = Field(item, "path");
            string? branch = Field(item, "branch");

            // 双重安全边界校验：仅允许清理 <repo>-tetra-arena 下的隔离目录及 tetra/arena-* 分支
            if (!IsSafeArenaWorktreePath(root, path))
            {
                skipped.Add($"已拦截非隔离目录路径：{path ?? "(空)"}");
                continue;
            }
            if (!IsArenaBranchName(branch))
            {
                skipped.Add($"已拦截非竞技分支：{branch ?? "(空)"}");
                continue;
            }

            var reg = worktrees.Find(w => WindowsPath.Equals(w.Path, path));
            if (reg is { Primary: true } || reg is { Locked: true })
            {
                skipped.Add($"跳过受保护或已锁定的工作区：{path}");
                continue;
            }

            bool wtRemoved = true;
            if (Directory.Exists(path!))
            {
                if (!force)
                {
                    var changes = await Run(git, path!, [.. StatusArgs, "--ignored=matching"]);
                    if (changes.ExitCode != 0 || changes.Truncated || changes.Output.Length > 0)
                    {
                        skipped.Add($"保留含未提交改动的槽位 {branch}（如需强制清理请勾选确认）");
                        wtRemoved = false;
                    }
                }
                if (wtRemoved)
                {
                    var rmArgs = force
                        ? new[] { "worktree", "remove", "--force", "--", path! }
                        : new[] { "worktree", "remove", "--", path! };
                    var rmRes = await Run(git, root, rmArgs);
                    if (rmRes.ExitCode == 0)
                    {
                        removedWorktrees.Add(path!);
                    }
                    else
                    {
                        skipped.Add($"移除 Worktree 失败 ({branch})：{rmRes.Error.Trim()}");
                        wtRemoved = false;
                    }
                }
            }

            if (wtRemoved)
            {
                var exists = await Run(git, root, ["show-ref", "--verify", "--", "refs/heads/" + branch!]);
                if (exists.ExitCode == 0)
                {
                    var delArgs = force
                        ? new[] { "branch", "-D", "--", branch! }
                        : new[] { "branch", "--delete", "--", branch! };
                    var delRes = await Run(git, root, delArgs);
                    if (delRes.ExitCode == 0) removedBranches.Add(branch!);
                    else skipped.Add($"保留未合并分支 {branch}（如需强制清理请勾选确认）");
                }
            }
        }

        await Run(git, root, ["worktree", "prune"]);
        string arenaParent = GetArenaParentDirectory(root);
        if (!string.IsNullOrEmpty(arenaParent) && Directory.Exists(arenaParent))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(arenaParent).Any())
                    Directory.Delete(arenaParent, false);
            }
            catch { /* 忽略空父目录占用 */ }
        }

        string status = skipped.Count == 0
            ? $"已安全清理 {removedWorktrees.Count} 个竞技 Worktree 与 {removedBranches.Count} 条竞技分支。"
            : $"已清理 {removedWorktrees.Count} 个 Worktree、{removedBranches.Count} 条分支；跳过 {skipped.Count} 项。";
        return new
        {
            ok = true,
            removedWorktrees,
            removedBranches,
            skipped,
            status
        };
    }
}
