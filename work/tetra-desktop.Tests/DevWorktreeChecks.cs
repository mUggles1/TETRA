using System.Diagnostics;
using System.Text.Json;

internal static class DevWorktreeChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static string RunGit(string dir, params string[] args)
    {
        string git = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        var psi = new ProcessStartInfo(git)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} 失败: {stderr}");
        return stdout.Trim();
    }

    private static JsonElement Call(GitProjectBridge bridge, string type, object payload)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var res = bridge.Handle(type, doc.RootElement).GetAwaiter().GetResult();
        return JsonSerializer.SerializeToElement(res);
    }

    internal static void Run()
    {
        string outer = Path.Combine(Path.GetTempPath(), "tetra-p02-" + Guid.NewGuid().ToString("N")[..8]);
        // 故意包含中文、空格、方括号的仓库路径
        string repo = Path.Combine(outer, "项目 [P0-2 隔离测试]");
        string nonGit = Path.Combine(outer, "非Git目录");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(nonGit);
        var bridge = new GitProjectBridge();

        try
        {
            // 1. 非 Git 目录预检：不报错、返回 isGit=false
            var nonGitPre = Call(bridge, "gitDevPreflight", new { folder = nonGit });
            Require(nonGitPre.GetProperty("ok").GetBoolean() && !nonGitPre.GetProperty("isGit").GetBoolean(),
                "非 Git 目录预检应返回 isGit=false");

            RunGit(repo, "init", "--initial-branch=main");
            RunGit(repo, "config", "user.email", "qa@local");
            RunGit(repo, "config", "user.name", "QA");
            File.WriteAllText(Path.Combine(repo, "base.txt"), "base-line\n");
            File.WriteAllText(Path.Combine(repo, "shared.txt"), "orig\n");
            // 预先跟踪三个 .tmp 文件后再写入 *.tmp 忽略规则，测试未变/修改/删除/新增忽略文件四种情形
            File.WriteAllText(Path.Combine(repo, "keep.tmp"), "tracked-keep\n");
            File.WriteAllText(Path.Combine(repo, "mod.tmp"), "tracked-orig\n");
            File.WriteAllText(Path.Combine(repo, "del.tmp"), "tracked-del\n");
            RunGit(repo, "add", "keep.tmp", "mod.tmp", "del.tmp");
            File.WriteAllText(Path.Combine(repo, ".gitignore"), "*.tmp\n");
            RunGit(repo, "add", ".");
            RunGit(repo, "commit", "-m", "initial");
            string baseHead = RunGit(repo, "rev-parse", "HEAD");

            // 2. 脏工作区预检：未跟踪/修改均拒绝，且不自动 stash、不切分支
            File.WriteAllText(Path.Combine(repo, "dirty.txt"), "untracked");
            var dirtyPre = Call(bridge, "gitDevPreflight", new { folder = repo, checkout = repo });
            Require(dirtyPre.GetProperty("ok").GetBoolean() && !dirtyPre.GetProperty("clean").GetBoolean() &&
                dirtyPre.GetProperty("untrackedCount").GetInt32() == 1, "脏工作区未被拦截");
            Require(File.Exists(Path.Combine(repo, "dirty.txt")), "预检绝不能自动 stash 或删除未跟踪文件");
            Require(RunGit(repo, "branch", "--show-current") == "main", "预检绝不能切换用户分支");
            File.Delete(Path.Combine(repo, "dirty.txt"));

            var cleanPre = Call(bridge, "gitDevPreflight", new { folder = repo, checkout = repo });
            Require(cleanPre.GetProperty("clean").GetBoolean() && cleanPre.GetProperty("headCommit").GetString() == baseHead,
                "干净工作区预检失败");

            // 3. 创建 A 和 B 的隔离 Worktree，验证同名目录防覆盖与同名文件写入互不干扰
            string batchId = "bqa001";
            var wtA = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId, taskKey = "t1-alpha", baseCommit = baseHead });
            var wtB = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId, taskKey = "t2-beta", baseCommit = baseHead });
            Require(wtA.GetProperty("ok").GetBoolean() && wtB.GetProperty("ok").GetBoolean(), "创建 A/B 隔离工作树失败");

            // 同名目录重复创建必须拒绝
            var dupA = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId, taskKey = "t1-alpha", baseCommit = baseHead });
            Require(!dupA.GetProperty("ok").GetBoolean(), "同名隔离目录重复创建未被拒绝");

            string dirA = wtA.GetProperty("workDir").GetString()!;
            string dirB = wtB.GetProperty("workDir").GetString()!;
            string inA = wtA.GetProperty("inputCommit").GetString()!;
            string inB = wtB.GetProperty("inputCommit").GetString()!;

            // A 写 clamp.cjs + 修改已跟踪忽略文件 mod.tmp + 删除 del.tmp + 产生新忽略文件 scratch.tmp（不得入快照）
            File.WriteAllText(Path.Combine(dirA, "clamp.cjs"), "module.exports = (v, min, max) => Math.min(max, Math.max(min, v));\n");
            File.WriteAllText(Path.Combine(dirA, "mod.tmp"), "tracked-modified\n");
            File.Delete(Path.Combine(dirA, "del.tmp"));
            File.WriteAllText(Path.Combine(dirA, "scratch.tmp"), "new-ignored-must-not-enter-snapshot\n");
            File.WriteAllText(Path.Combine(dirB, "duration.cjs"), "module.exports = s => `${Math.floor(s/60)}:${String(s%60).padStart(2,'0')}`;\n");
            Require(!File.Exists(Path.Combine(repo, "clamp.cjs")) && !File.Exists(Path.Combine(repo, "duration.cjs")),
                "隔离写入泄漏到了主工作区");

            var snapA = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId, taskKey = "t1-alpha", workDir = dirA, inputCommit = inA, commit = true });
            var snapB = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId, taskKey = "t2-beta", workDir = dirB, inputCommit = inB, commit = true });
            Require(snapA.GetProperty("ok").GetBoolean() && snapB.GetProperty("ok").GetBoolean(), "生成 A/B 验收快照失败");
            string verCommitA = snapA.GetProperty("verifiedCommit").GetString()!;
            string verRefA = snapA.GetProperty("verifiedRef").GetString()!;
            string verTreeA = snapA.GetProperty("verifiedTree").GetString()!;
            string verCommitB = snapB.GetProperty("verifiedCommit").GetString()!;
            string verRefB = snapB.GetProperty("verifiedRef").GetString()!;
            string verTreeB = snapB.GetProperty("verifiedTree").GetString()!;

            // 验证快照正确保留未修改的已跟踪忽略文件 keep.tmp、记录 mod.tmp 修改与 del.tmp 删除，且排除新忽略文件 scratch.tmp
            var treeAEntries = RunGit(repo, "ls-tree", "--name-only", verCommitA).Split('\n').Select(s => s.Trim()).ToHashSet();
            Require(treeAEntries.Contains("keep.tmp") && treeAEntries.Contains("mod.tmp") && !treeAEntries.Contains("del.tmp") && !treeAEntries.Contains("scratch.tmp"),
                "快照处理已跟踪/新产生忽略文件行为错误: " + string.Join(",", treeAEntries));
            string diffA = RunGit(repo, "diff", "--name-status", baseHead, verCommitA);
            Require(!diffA.Contains("keep.tmp") && diffA.Contains("M\tmod.tmp") && diffA.Contains("D\tdel.tmp") && diffA.Contains("A\tclamp.cjs"),
                "快照 diff 不准确: " + diffA);

            // 4. 上游缺失快照时拒绝创建 C
            var badC = Call(bridge, "gitDevCreateWorktree", new
            {
                folder = repo, checkout = repo, batchId, taskKey = "t3-bad", baseCommit = baseHead,
                upstreams = new[] { new { taskId = "a", title = "A", verifiedCommit = new string('f', 40), verifiedRef = verRefA } }
            });
            Require(!badC.GetProperty("ok").GetBoolean(), "上游快照缺失时应拒绝创建下游隔离目录");

            // 5. 创建 C 依赖 A 和 B：验证 C 目录真实包含 A 的 clamp.cjs 与 B 的 duration.cjs
            var wtC = Call(bridge, "gitDevCreateWorktree", new
            {
                folder = repo, checkout = repo, batchId, taskKey = "t3-gamma", baseCommit = baseHead,
                upstreams = new[]
                {
                    new { taskId = "a", title = "A", verifiedCommit = verCommitA, verifiedRef = verRefA },
                    new { taskId = "b", title = "B", verifiedCommit = verCommitB, verifiedRef = verRefB }
                }
            });
            Require(wtC.GetProperty("ok").GetBoolean(), "合成 A+B 到 C 的隔离工作树失败: " + wtC);
            string dirC = wtC.GetProperty("workDir").GetString()!;
            Require(File.Exists(Path.Combine(dirC, "clamp.cjs")) && File.Exists(Path.Combine(dirC, "duration.cjs")),
                "C 的隔离目录未加载 A 和 B 的真实文件");
            Require(!File.Exists(Path.Combine(repo, "clamp.cjs")) && RunGit(repo, "status", "--porcelain") == "",
                "主工作区在 C 创建后仍应保持完全干净");

            // 6. 上游冲突检测：创建冲突组 X & Y 改同一文件同一行，再合成 Z 应明确报冲突且不留半成品
            var wtX = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId = "bconf01", taskKey = "t1-x", baseCommit = baseHead });
            var wtY = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId = "bconf01", taskKey = "t2-y", baseCommit = baseHead });
            string dirX = wtX.GetProperty("workDir").GetString()!;
            string dirY = wtY.GetProperty("workDir").GetString()!;
            File.WriteAllText(Path.Combine(dirX, "shared.txt"), "from-X\n");
            File.WriteAllText(Path.Combine(dirY, "shared.txt"), "from-Y\n");
            var snapX = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId = "bconf01", taskKey = "t1-x", workDir = dirX, inputCommit = baseHead, commit = true });
            var snapY = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId = "bconf01", taskKey = "t2-y", workDir = dirY, inputCommit = baseHead, commit = true });
            var wtZ = Call(bridge, "gitDevCreateWorktree", new
            {
                folder = repo, checkout = repo, batchId = "bconf01", taskKey = "t3-z", baseCommit = baseHead,
                upstreams = new[]
                {
                    new { taskId = "x", title = "X", verifiedCommit = snapX.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapX.GetProperty("verifiedRef").GetString()! },
                    new { taskId = "y", title = "Y", verifiedCommit = snapY.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapY.GetProperty("verifiedRef").GetString()! }
                }
            });
            Require(!wtZ.GetProperty("ok").GetBoolean() && wtZ.GetProperty("conflicted").GetBoolean(),
                "上游同名同位置冲突未被拦截");
            string expectedZDir = Path.Combine(GitProjectBridge.GetDevParentDirectory(repo), "bconf01", "t3-z");
            Require(!Directory.Exists(expectedZDir), "冲突失败后的半成品 Worktree 未回滚清理");

            // 7. 外部文件改动侦测：在 dirA 写入外部改动，expectedTree 与 gitDevInspect 均须立即告警
            File.AppendAllText(Path.Combine(dirA, "clamp.cjs"), "// external tamper\n");
            var drifted = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId, taskKey = "t1-alpha", workDir = dirA, inputCommit = inA, expectedTree = verTreeA, commit = true });
            Require(!drifted.GetProperty("ok").GetBoolean() && drifted.GetProperty("drifted").GetBoolean(),
                "外部修改隔离目录后未使原验证失效");
            var inspected = Call(bridge, "gitDevInspect", new
            {
                folder = repo,
                items = new[]
                {
                    new { taskId = "a", workDir = dirA, inputRef = wtA.GetProperty("inputRef").GetString()!, verifiedRef = verRefA, verifiedTree = verTreeA }
                }
            });
            Require(inspected.GetProperty("ok").GetBoolean() &&
                inspected.GetProperty("items")[0].GetProperty("modifiedSinceVerified").GetBoolean(),
                "gitDevInspect 未侦测到外部修改");

            // 8. 严格安全清理验证：
            //    (a) 未登记目录 notes/book、未采纳工作树、含外部改动或含忽略文件(scratch.tmp)的工作树全部绝不清理且保留引用；
            //    (b) 真实可清理正例：已采纳、无外部改动、无忽略文件的 dirB 可在精确确认后成功清理目录与对应引用。
            string unregisteredDir = Path.Combine(GitProjectBridge.GetDevParentDirectory(repo), "notes", "book");
            Directory.CreateDirectory(unregisteredDir);
            string unregisteredFile = Path.Combine(unregisteredDir, "keep-me.txt");
            File.WriteAllText(unregisteredFile, "user unregistered data\n");

            // 未传 targets 时一律拒绝清理未采纳现场与未登记目录
            var dryNone = Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = true, keepPaths = Array.Empty<string>() });
            Require(dryNone.GetProperty("ok").GetBoolean() && dryNone.GetProperty("worktrees").GetArrayLength() == 0,
                "未确认采纳的工作树或未登记目录不得出现在清理预览");
            Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = false, force = true, keepPaths = Array.Empty<string>() });
            Require(File.Exists(unregisteredFile) && Directory.Exists(dirA) && Directory.Exists(dirB),
                "未采纳工作树或未登记目录被误删");

            // 真实正例：将 dirA（含外部改动+忽略文件）和 dirB（干净且匹配 verifiedTree）均标 adopted=true
            // 预期仅 dirB 通过实时校验允许清理，dirA 与未登记 notes/book 仍被保护，且 dirA 的临时引用保留
            var targets = new object[]
            {
                new { workDir = dirA, batchId, taskKey = "t1-alpha", adopted = true, verifiedTree = verTreeA,
                    inputCommit = inA, inputRef = wtA.GetProperty("inputRef").GetString(), verifiedCommit = verCommitA, verifiedRef = verRefA },
                new { workDir = dirB, batchId, taskKey = "t2-beta", adopted = true, verifiedTree = verTreeB,
                    inputCommit = inB, inputRef = wtB.GetProperty("inputRef").GetString(), verifiedCommit = verCommitB, verifiedRef = verRefB }
            };
            var dryPositive = Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = true, targets, keepPaths = Array.Empty<string>() });
            var previewPaths = dryPositive.GetProperty("worktrees").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Require(previewPaths.Length == 1 && StringComparer.OrdinalIgnoreCase.Equals(previewPaths[0], dirB),
                "正例预览应仅包含干净已采纳的 dirB，实际: " + string.Join(",", previewPaths));

            var confirmedRefs = dryPositive.GetProperty("refs");
            JsonElement Confirm() => Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = false, targets,
                expectedTargets = previewPaths, expectedRefs = confirmedRefs, keepPaths = Array.Empty<string>() });
            void MustKeep(string reason)
            {
                var result = Confirm();
                Require(result.GetProperty("ok").GetBoolean() && result.GetProperty("removedWorktrees").GetArrayLength() == 0 &&
                    Directory.Exists(dirB) && RunGit(repo, "for-each-ref", $"refs/tetra/dev/{batchId}/t2-beta/").Split('\n').Length == 2,
                    "预览后变化必须保留工作树及引用 " + reason);
            }
            string emptySibling = Path.Combine(GitProjectBridge.GetDevParentDirectory(repo), "personal-empty");
            Directory.CreateDirectory(emptySibling);
            string baseFile = Path.Combine(dirB, "base.txt");
            var originalBytes = File.ReadAllBytes(baseFile);
            File.AppendAllText(baseFile, "private staging only\n");
            RunGit(dirB, "add", "--", "base.txt");
            string stagedOid = RunGit(dirB, "rev-parse", ":base.txt");
            File.WriteAllBytes(baseFile, originalBytes);
            MustKeep("staged");
            Require(RunGit(dirB, "rev-parse", ":base.txt") == stagedOid, "真实暂存区被修改");
            RunGit(dirB, "restore", "--staged", "--", "base.txt");
            RunGit(dirB, "switch", "-c", "personal-work");
            MustKeep("branch");
            RunGit(dirB, "switch", "--detach", inB);
            RunGit(repo, "update-ref", verRefB, inB, verCommitB);
            MustKeep("ref");
            Require(RunGit(repo, "rev-parse", verRefB) == inB, "不得删除或回写已变化的引用");
            RunGit(repo, "update-ref", verRefB, verCommitB, inB);
            RunGit(repo, "worktree", "lock", "--reason", "fixture", dirB);
            MustKeep("lock");
            RunGit(repo, "worktree", "unlock", dirB);
            var unconfirmed = Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = false, targets, expectedTargets = previewPaths });
            Require(unconfirmed.GetProperty("removedWorktrees").GetArrayLength() == 0, "未确认引用时不得移除");
            var cleanPositive = Confirm();
            Require(Directory.Exists(emptySibling), "预览外的空目录被删除");
            Require(cleanPositive.GetProperty("ok").GetBoolean() && !Directory.Exists(dirB) && Directory.Exists(dirA) && File.Exists(unregisteredFile),
                "正例安全清理未精准移除 dirB 或误删了受保护目录");
            Require(RunGit(repo, "for-each-ref", $"refs/tetra/dev/{batchId}/t2-beta/") == "", "已清理 dirB 的对应临时引用未删除");
            Require(RunGit(repo, "for-each-ref", $"refs/tetra/dev/{batchId}/t1-alpha/") != "", "受保护 dirA 的对应临时引用被误删");
            Require(RunGit(repo, "branch", "--show-current") == "main" && RunGit(repo, "rev-parse", "HEAD") == baseHead,
                "主工作区分支或 HEAD 被意外修改");
        }
        finally
        {
            try
            {
                if (Directory.Exists(outer))
                {
                    foreach (var f in Directory.EnumerateFiles(outer, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(outer, true);
                }
            }
            catch { }
        }
    }
}
