using System.Diagnostics;
using System.Text.Json;

internal static class DevIntegrationChecks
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
        string outer = Path.Combine(Path.GetTempPath(), "tetra-p03-" + Guid.NewGuid().ToString("N")[..8]);
        string repo = Path.Combine(outer, "集成测试 [中文 空格]");
        Directory.CreateDirectory(repo);
        var bridge = new GitProjectBridge();

        try
        {
            RunGit(repo, "init", "--initial-branch=main");
            RunGit(repo, "config", "user.email", "qa@local");
            RunGit(repo, "config", "user.name", "QA");
            RunGit(repo, "config", "core.autocrlf", "true");
            File.WriteAllText(Path.Combine(repo, ".gitattributes"),
                "old-name.txt text eol=crlf\nnew-name.txt text eol=crlf\ndrop-me.txt text eol=lf\n" +
                "clamp.cjs text eol=crlf\nduration.cjs text eol=lf\nicon.bin -text\n");
            File.WriteAllText(Path.Combine(repo, "old-name.txt"), "rename me\r\nline2\r\n");
            File.WriteAllText(Path.Combine(repo, "drop-me.txt"), "will be deleted\n");
            File.WriteAllText(Path.Combine(repo, "shared.txt"), "line1\n");
            File.WriteAllText(Path.Combine(repo, "verify.cjs"), """
                const clamp = require('./clamp.cjs');
                const fmt = require('./duration.cjs');
                const sum = require('./summary.cjs');
                if (clamp(120, 0, 100) !== 100) process.exit(11);
                if (fmt(65) !== '01:05') process.exit(12);
                if (sum(65, 130) !== '01:05 / 02:10 (50%)') process.exit(13);
                console.log('JOINT_VERIFY_PASS');
                """);
            RunGit(repo, "add", ".");
            RunGit(repo, "commit", "-m", "base");
            string baseHead = RunGit(repo, "rev-parse", "HEAD");

            // 1. A、B 并行隔离开发 + C 依赖 A、B 接力（涵盖新增、修改、删除、重命名、二进制文件）
            string batchId = "bint01";
            var wtA = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId, taskKey = "t1-a", baseCommit = baseHead });
            var wtB = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId, taskKey = "t2-b", baseCommit = baseHead });
            string dirA = wtA.GetProperty("workDir").GetString()!;
            string dirB = wtB.GetProperty("workDir").GetString()!;

            File.WriteAllText(Path.Combine(dirA, "clamp.cjs"), "module.exports = (v, lo, hi) => Math.min(hi, Math.max(lo, v));\n");
            File.Delete(Path.Combine(dirA, "drop-me.txt"));
            File.WriteAllBytes(Path.Combine(dirA, "icon.bin"), new byte[] { 0x00, 0x01, 0x89, 0x50, 0x4E, 0x47, 0x00 });
            var snapA = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId, taskKey = "t1-a", workDir = dirA, inputCommit = baseHead, commit = true });

            File.WriteAllText(Path.Combine(dirB, "duration.cjs"), "module.exports = s => `${String(Math.floor(s/60)).padStart(2,'0')}:${String(s%60).padStart(2,'0')}`;\n");
            File.Move(Path.Combine(dirB, "old-name.txt"), Path.Combine(dirB, "new-name.txt"));
            var snapB = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId, taskKey = "t2-b", workDir = dirB, inputCommit = baseHead, commit = true });

            var wtC = Call(bridge, "gitDevCreateWorktree", new
            {
                folder = repo, checkout = repo, batchId, taskKey = "t3-c", baseCommit = baseHead,
                upstreams = new[]
                {
                    new { taskId = "a", title = "A", verifiedCommit = snapA.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapA.GetProperty("verifiedRef").GetString()! },
                    new { taskId = "b", title = "B", verifiedCommit = snapB.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapB.GetProperty("verifiedRef").GetString()! }
                }
            });
            string dirC = wtC.GetProperty("workDir").GetString()!;
            string inC = wtC.GetProperty("inputCommit").GetString()!;
            File.WriteAllText(Path.Combine(dirC, "summary.cjs"),
                "const clamp = require('./clamp.cjs'); const fmt = require('./duration.cjs'); module.exports = (cur, tot) => `${fmt(cur)} / ${fmt(tot)} (${Math.round(clamp(cur/tot,0,1)*100)}%)`;\n");
            var snapC = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId, taskKey = "t3-c", workDir = dirC, inputCommit = inC, commit = true });

            var taskList = new object[]
            {
                new { taskId = "a", title = "A", inputCommit = baseHead, verifiedCommit = snapA.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapA.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                new { taskId = "b", title = "B", inputCommit = baseHead, verifiedCommit = snapB.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapB.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                new { taskId = "c", title = "C", inputCommit = inC, verifiedCommit = snapC.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapC.GetProperty("verifiedRef").GetString()!, depends = new[] { "a", "b" } }
            };

            // 2. 部分选择跳过必需前置依赖必须被拦截
            var partialBad = Call(bridge, "gitDevPreview", new { folder = repo, checkout = repo, baseCommit = baseHead, tasks = taskList, selectedTaskIds = new[] { "c" } });
            Require(!partialBad.GetProperty("ok").GetBoolean() && partialBad.GetProperty("missingDependencies").GetArrayLength() == 2,
                "跳步选择 C 缺少前置 A/B 未被拦截");

            // 3. 完整预览：核对无冲突、含新增/删除/重命名/二进制文件，且单任务增量与整体汇总均准确
            var preview = Call(bridge, "gitDevPreview", new { folder = repo, checkout = repo, baseCommit = baseHead, tasks = taskList, selectedTaskIds = new[] { "a", "b", "c" } });
            Require(preview.GetProperty("ok").GetBoolean() && !preview.GetProperty("conflicted").GetBoolean(), "无冲突汇总预览失败: " + preview);
            string intId = preview.GetProperty("integrationId").GetString()!;
            string intCommit = preview.GetProperty("integrationCommit").GetString()!;
            string intTree = preview.GetProperty("integrationTree").GetString()!;
            string snapHash = preview.GetProperty("snapshotHash").GetString()!;
            var overallFiles = preview.GetProperty("overall").GetProperty("files").EnumerateArray().ToList();
            Require(overallFiles.Any(f => f.GetProperty("path").GetString() == "clamp.cjs" && f.GetProperty("status").GetString() == "A"), "缺少新增 clamp.cjs");
            Require(overallFiles.Any(f => f.GetProperty("path").GetString() == "drop-me.txt" && f.GetProperty("status").GetString() == "D"), "缺少删除 drop-me.txt");
            Require(overallFiles.Any(f => f.GetProperty("path").GetString() == "new-name.txt" && f.GetProperty("status").GetString() == "R"), "缺少重命名 new-name.txt");
            Require(overallFiles.Any(f => f.GetProperty("path").GetString() == "icon.bin" && f.GetProperty("binary").GetBoolean()), "缺少二进制 icon.bin 标记");

            // 4. 联合测试失败拦截 + 联合测试通过验证
            var badTest = Call(bridge, "gitDevIntegrationTest", new { folder = repo, integrationId = intId, integrationCommit = intCommit, command = "node -e \"process.exit(17)\"", timeoutSeconds = 15 });
            Require(!badTest.GetProperty("ok").GetBoolean() && badTest.GetProperty("exitCode").GetInt32() == 17, "失败的联合测试未正确返回失败");
            var adoptBlocked = Call(bridge, "gitDevAdopt", new
            {
                folder = repo, checkout = repo, integrationCommit = intCommit, integrationTree = intTree,
                snapshotHash = snapHash, baseCommit = baseHead, expectedBranch = "main",
                selectedTaskIds = new[] { "a", "b", "c" }, integrationTestPassed = false
            });
            Require(!adoptBlocked.GetProperty("ok").GetBoolean(), "联合测试未通过时不应允许采纳");

            var okTest = Call(bridge, "gitDevIntegrationTest", new { folder = repo, integrationId = intId, integrationCommit = intCommit, command = "node verify.cjs", timeoutSeconds = 20 });
            Require(okTest.GetProperty("ok").GetBoolean() && okTest.GetProperty("output").GetString()!.Contains("JOINT_VERIFY_PASS"), "联合测试应通过: " + okTest);

            // 5. 采纳前漂移检测：目标工作区若出现脏文件，采纳必须立即中止
            string driftFile = Path.Combine(repo, "drift.txt");
            File.WriteAllText(driftFile, "sudden change");
            var driftedAdopt = Call(bridge, "gitDevAdopt", new
            {
                folder = repo, checkout = repo, integrationCommit = intCommit, integrationTree = intTree,
                snapshotHash = snapHash, baseCommit = baseHead, expectedBranch = "main",
                selectedTaskIds = new[] { "a", "b", "c" }, integrationTestPassed = true
            });
            Require(!driftedAdopt.GetProperty("ok").GetBoolean() && driftedAdopt.GetProperty("drifted").GetBoolean(), "目标工作区漂移未中止采纳");
            File.Delete(driftFile);

            // 6. 正式采纳：仅写入目标工作区（含二进制文件、重命名、删除），不自动 commit/push
            var casePlan = Call(bridge, "gitDevAdoptPrepare", new
            {
                folder = repo, checkout = repo, integrationCommit = intCommit, integrationTree = intTree,
                snapshotHash = snapHash, baseCommit = baseHead, expectedBranch = "main",
                selectedTaskIds = new[] { "a", "b", "c" }, integrationTestPassed = true
            });
            Require(casePlan.GetProperty("ok").GetBoolean(), "换行与二进制预检失败 " + casePlan);
            var plan = casePlan.GetProperty("plannedFiles");
            string Inspect() => Call(bridge, "gitDevInspectAdoption", new
            {
                folder = repo, checkout = repo, baseCommit = baseHead, expectedBranch = "main", adoptedFiles = plan
            }).GetProperty("overall").GetString()!;
            Require(Inspect() == "none_written", "尚未写入时不应误报");
            File.WriteAllBytes(Path.Combine(repo, "icon.bin"), [0x00, 0x01, 0x89, 0x50, 0x4E, 0x47, 0x00]);
            Require(Inspect() == "partial_written", "二进制部分写入未被识别");
            // A failed new adoption must never discard an unrelated previous adoption reference.
            string priorRef = "refs/tetra/dev/adoptions/latest";
            RunGit(repo, "update-ref", priorRef, baseHead);
            var partial = Call(bridge, "gitDevRollback", new
            {
                expectedFolder = repo, adoptionId = casePlan.GetProperty("adoptionId").GetString(),
                folder = repo, checkout = repo, baseCommit = baseHead, expectedBranch = "main", adoptedFiles = plan
            });
            Require(partial.GetProperty("fullyReverted").GetBoolean() && partial.GetProperty("remainingFiles").GetArrayLength() == 0
                && Inspect() == "none_written" && RunGit(repo, "rev-parse", priorRef) == baseHead,
                "回滚部分写入不应留下未触及路径 " + partial);
            RunGit(repo, "config", "core.autocrlf", "false");
            var stalePlan = Call(bridge, "gitDevAdopt", new
            {
                adoptionId = casePlan.GetProperty("adoptionId").GetString(), plannedFiles = plan,
                folder = repo, checkout = repo, integrationCommit = intCommit, integrationTree = intTree,
                snapshotHash = snapHash, baseCommit = baseHead, expectedBranch = "main",
                selectedTaskIds = new[] { "a", "b", "c" }, integrationTestPassed = true
            });
            Require(!stalePlan.GetProperty("ok").GetBoolean() && Inspect() == "none_written",
                "预检后改变换行规则仍写入了原计划 " + stalePlan);
            RunGit(repo, "config", "core.autocrlf", "true");
            var adopted = Call(bridge, "gitDevAdopt", new
            {
                adoptionId = casePlan.GetProperty("adoptionId").GetString(), plannedFiles = plan,
                folder = repo, checkout = repo, integrationCommit = intCommit, integrationTree = intTree,
                snapshotHash = snapHash, baseCommit = baseHead, expectedBranch = "main",
                selectedTaskIds = new[] { "a", "b", "c" }, integrationTestPassed = true
            });
            Require(adopted.GetProperty("ok").GetBoolean(), "正式采纳失败: " + adopted);
            Require(Inspect() == "all_written", "Windows 写盘结果与预写日志不符");
            string clampPath = Path.Combine(repo, "clamp.cjs"), raw = File.ReadAllText(clampPath);
            Require(raw.EndsWith("\r\n") && !File.ReadAllText(Path.Combine(repo, "duration.cjs")).Contains('\r'),
                "未按 .gitattributes 写入 CRLF 与 LF");
            File.WriteAllText(clampPath, raw.Replace("\r\n", "\n"));
            Require(Inspect() == "drifted", "手工改变行尾不能当作已写入的原始字节");
            File.WriteAllText(clampPath, raw);
            Require(RunGit(repo, "rev-parse", "HEAD") == baseHead, "采纳不得自动创建新提交");
            Require(RunGit(repo, "branch", "--show-current") == "main", "采纳不得切换分支");
            Require(File.Exists(Path.Combine(repo, "clamp.cjs")) && File.Exists(Path.Combine(repo, "duration.cjs")) &&
                File.Exists(Path.Combine(repo, "summary.cjs")) && File.Exists(Path.Combine(repo, "new-name.txt")) &&
                !File.Exists(Path.Combine(repo, "drop-me.txt")) && File.ReadAllBytes(Path.Combine(repo, "icon.bin")).Length == 7,
                "采纳后目标工作区文件结果不完整");

            // 7a. 切到同 HEAD 的其他分支时，回滚必须拒绝
            RunGit(repo, "switch", "-c", "personal-branch");
            var wrongBranchRoll = Call(bridge, "gitDevRollback", new
            {
                folder = repo, checkout = repo, baseCommit = baseHead,
                adoptedFiles = adopted.GetProperty("adoptedFiles")
            });
            Require(!wrongBranchRoll.GetProperty("ok").GetBoolean(), "切换到同 HEAD 其他分支后不应允许回滚");
            RunGit(repo, "switch", "main");
            RunGit(repo, "branch", "-D", "personal-branch");

            // 7b. 暂存区保护：用户暂存 shared.txt 修改后再把磁盘改回采纳内容，回滚不得覆盖暂存区
            // (先对一个已存在的修改文件验证：把 old-name.txt 删除改回不合适，改对 clamp.cjs 暂存新内容测试)
            File.WriteAllText(Path.Combine(repo, "clamp.cjs"), "// user staged clamp\n");
            RunGit(repo, "add", "clamp.cjs");
            // 把磁盘改回采纳时的 clamp.cjs 内容，制造“磁盘与采纳一致但暂存区含用户改动”陷阱
            File.WriteAllText(Path.Combine(repo, "clamp.cjs"), "module.exports = (v, lo, hi) => Math.min(hi, Math.max(lo, v));\n");
            File.WriteAllText(Path.Combine(repo, "user-keep.txt"), "do not touch\n");
            var rolled = Call(bridge, "gitDevRollback", new
            {
                folder = repo, checkout = repo, baseCommit = baseHead,
                adoptedFiles = adopted.GetProperty("adoptedFiles")
            });
            Require(rolled.GetProperty("ok").GetBoolean() && !rolled.GetProperty("fullyReverted").GetBoolean(), "安全回滚状态异常: " + rolled);
            Require(rolled.GetProperty("preservedUserEdits").GetArrayLength() == 1, "未保护用户在暂存区修改的 clamp.cjs");
            Require(RunGit(repo, "show", ":clamp.cjs").Contains("user staged clamp"), "暂存区内容被回滚覆盖");
            Require(File.Exists(Path.Combine(repo, "user-keep.txt")), "用户无关未跟踪文件被误删");
            Require(File.ReadAllText(Path.Combine(repo, "old-name.txt")) == "rename me\r\nline2\r\n"
                && File.ReadAllText(Path.Combine(repo, "drop-me.txt")) == "will be deleted\n", "回滚改变原始行尾");
            Require(!File.Exists(Path.Combine(repo, "duration.cjs")) && !File.Exists(Path.Combine(repo, "summary.cjs")) &&
                File.Exists(Path.Combine(repo, "drop-me.txt")) && File.Exists(Path.Combine(repo, "old-name.txt")) &&
                !File.Exists(Path.Combine(repo, "new-name.txt")), "未手工改动的本批文件未准确回滚");

            // 清理测试中用户手工暂存的文件
            RunGit(repo, "rm", "--cached", "-f", "clamp.cjs");
            File.Delete(Path.Combine(repo, "clamp.cjs"));
            File.Delete(Path.Combine(repo, "user-keep.txt"));

            // 8. 多任务与连续冲突检测 + 解决前两项后自动合成后续 Z + 连续第 2 个冲突 W + 取消保留现场
            var wtX = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId = "bcfl01", taskKey = "t1-x", baseCommit = baseHead });
            var wtY = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId = "bcfl01", taskKey = "t2-y", baseCommit = baseHead });
            var wtZ = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId = "bcfl01", taskKey = "t3-z", baseCommit = baseHead });
            var wtW = Call(bridge, "gitDevCreateWorktree", new { folder = repo, checkout = repo, batchId = "bcfl01", taskKey = "t4-w", baseCommit = baseHead });
            File.WriteAllText(Path.Combine(wtX.GetProperty("workDir").GetString()!, "shared.txt"), "side-X\n");
            File.WriteAllText(Path.Combine(wtY.GetProperty("workDir").GetString()!, "shared.txt"), "side-Y\n");
            File.WriteAllText(Path.Combine(wtZ.GetProperty("workDir").GetString()!, "needed.txt"), "from-Z\n");
            File.WriteAllText(Path.Combine(wtZ.GetProperty("workDir").GetString()!, "second.txt"), "from-Z-2\n");
            File.WriteAllText(Path.Combine(wtW.GetProperty("workDir").GetString()!, "second.txt"), "from-W-2\n");
            var snapX = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId = "bcfl01", taskKey = "t1-x", workDir = wtX.GetProperty("workDir").GetString()!, inputCommit = baseHead, commit = true });
            var snapY = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId = "bcfl01", taskKey = "t2-y", workDir = wtY.GetProperty("workDir").GetString()!, inputCommit = baseHead, commit = true });
            var snapZ = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId = "bcfl01", taskKey = "t3-z", workDir = wtZ.GetProperty("workDir").GetString()!, inputCommit = baseHead, commit = true });
            var snapW = Call(bridge, "gitDevSnapshot", new { folder = repo, batchId = "bcfl01", taskKey = "t4-w", workDir = wtW.GetProperty("workDir").GetString()!, inputCommit = baseHead, commit = true });

            // 8a. 三任务 X/Y 冲突 + Z 独立：解决 X/Y 后自动合成 Z，最终快照必须同时含 shared.txt 和 needed.txt
            var cPreview3 = Call(bridge, "gitDevPreview", new
            {
                folder = repo, checkout = repo, baseCommit = baseHead,
                tasks = new[]
                {
                    new { taskId = "x", title = "X", inputCommit = baseHead, verifiedCommit = snapX.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapX.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                    new { taskId = "y", title = "Y", inputCommit = baseHead, verifiedCommit = snapY.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapY.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                    new { taskId = "z", title = "Z", inputCommit = baseHead, verifiedCommit = snapZ.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapZ.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() }
                },
                selectedTaskIds = new[] { "x", "y", "z" }
            });
            Require(cPreview3.GetProperty("ok").GetBoolean() && cPreview3.GetProperty("conflicted").GetBoolean() &&
                cPreview3.GetProperty("remainingCount").GetInt32() == 1, "三任务冲突预览未记录剩余任务 Z");

            var cWt = Call(bridge, "gitDevConflictWorktree", new
            {
                folder = repo, action = "create",
                leftCommit = cPreview3.GetProperty("conflictLeftCommit").GetString()!,
                rightCommit = cPreview3.GetProperty("conflictRightCommit").GetString()!
            });
            Require(cWt.GetProperty("ok").GetBoolean(), "创建冲突解决工作树失败");
            string cDir = cWt.GetProperty("workDir").GetString()!;
            string cId = cWt.GetProperty("conflictId").GetString()!;

            // 未清理冲突标记直接复检必须被拒绝
            var stillConflicted = Call(bridge, "gitDevConflictWorktree", new
            {
                folder = repo, action = "recheck", conflictId = cId, workDir = cDir,
                baseCommit = baseHead, leftCommit = cWt.GetProperty("leftCommit").GetString()!, rightCommit = cWt.GetProperty("rightCommit").GetString()!,
                selectedTaskIds = new[] { "x", "y", "z" }
            });
            Require(!stillConflicted.GetProperty("ok").GetBoolean(), "未清理冲突标记时必须阻断复检通过");

            // 手动解决 X/Y 后复检，应自动继续合成 Z 并要求人工解决只读审查
            File.WriteAllText(Path.Combine(cDir, "shared.txt"), "side-X + side-Y resolved\n");
            var resolved3 = Call(bridge, "gitDevConflictWorktree", new
            {
                folder = repo, action = "recheck", conflictId = cId, workDir = cDir,
                baseCommit = baseHead, leftCommit = cWt.GetProperty("leftCommit").GetString()!, rightCommit = cWt.GetProperty("rightCommit").GetString()!,
                selectedTaskIds = new[] { "x", "y", "z" }
            });
            Require(resolved3.GetProperty("ok").GetBoolean() && !resolved3.GetProperty("conflicted").GetBoolean() &&
                resolved3.GetProperty("requiresReview").GetBoolean(), "三任务冲突解决复检失败: " + resolved3);
            Require(RunGit(repo, "ls-tree", "--name-only", resolved3.GetProperty("integrationCommit").GetString()!, "needed.txt") == "needed.txt",
                "解决 X/Y 冲突后漏掉了后续任务 Z 的 needed.txt");

            // 8b. 四任务连续冲突：X/Y 冲突解决后自动合并 Z，再遇到 W 与 Z 冲突 second.txt，最后取消时保留现场目录
            var cPreview4 = Call(bridge, "gitDevPreview", new
            {
                folder = repo, checkout = repo, baseCommit = baseHead,
                tasks = new[]
                {
                    new { taskId = "x", title = "X", inputCommit = baseHead, verifiedCommit = snapX.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapX.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                    new { taskId = "y", title = "Y", inputCommit = baseHead, verifiedCommit = snapY.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapY.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                    new { taskId = "z", title = "Z", inputCommit = baseHead, verifiedCommit = snapZ.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapZ.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() },
                    new { taskId = "w", title = "W", inputCommit = baseHead, verifiedCommit = snapW.GetProperty("verifiedCommit").GetString()!, verifiedRef = snapW.GetProperty("verifiedRef").GetString()!, depends = Array.Empty<string>() }
                },
                selectedTaskIds = new[] { "x", "y", "z", "w" }
            });
            var cWt4 = Call(bridge, "gitDevConflictWorktree", new
            {
                folder = repo, action = "create",
                leftCommit = cPreview4.GetProperty("conflictLeftCommit").GetString()!,
                rightCommit = cPreview4.GetProperty("conflictRightCommit").GetString()!
            });
            string cDir4 = cWt4.GetProperty("workDir").GetString()!;
            var privateNote = Path.Combine(cDir4, "resolution.local");
            var excludes = Path.Combine(repo, ".git", "info", "exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(excludes)!);
            File.AppendAllText(excludes, "\nresolution.local\n");
            File.WriteAllText(privateNote, "private notes");
            File.WriteAllText(Path.Combine(cDir4, "shared.txt"), "resolved-4\n");
            var step2Conflict = Call(bridge, "gitDevConflictWorktree", new
            {
                folder = repo, action = "recheck", conflictId = cWt4.GetProperty("conflictId").GetString()!, workDir = cDir4,
                baseCommit = baseHead, leftCommit = cWt4.GetProperty("leftCommit").GetString()!, rightCommit = cWt4.GetProperty("rightCommit").GetString()!,
                selectedTaskIds = new[] { "x", "y", "z", "w" }
            });
            Require(File.Exists(privateNote) && File.ReadAllText(privateNote) == "private notes",
                "复检删除了冲突工作树的个人笔记");
            Require(step2Conflict.GetProperty("ok").GetBoolean() && step2Conflict.GetProperty("conflicted").GetBoolean() &&
                step2Conflict.GetProperty("conflicts")[0].GetProperty("path").GetString() == "second.txt",
                "连续第二个冲突 second.txt 未被检测");

            var cWt4b = Call(bridge, "gitDevConflictWorktree", new
            {
                folder = repo, action = "create",
                leftCommit = step2Conflict.GetProperty("conflictLeftCommit").GetString()!,
                rightCommit = step2Conflict.GetProperty("conflictRightCommit").GetString()!
            });
            string cDir4b = cWt4b.GetProperty("workDir").GetString()!;
            var cancelled = Call(bridge, "gitDevConflictWorktree", new { folder = repo, action = "cancel", workDir = cDir4b });
            Require(cancelled.GetProperty("ok").GetBoolean() && Directory.Exists(cDir4b), "取消冲突解决后未保留冲突目录现场");

            // 8c. 两阶段 WAL 预检 (0 磁盘写入) + 未完成采纳核验 (none_written / all_written)
            var prep = Call(bridge, "gitDevAdoptPrepare", new
            {
                folder = repo, checkout = repo,
                integrationCommit = resolved3.GetProperty("integrationCommit").GetString()!,
                integrationTree = resolved3.GetProperty("integrationTree").GetString()!,
                snapshotHash = resolved3.GetProperty("snapshotHash").GetString()!,
                baseCommit = baseHead, expectedBranch = "main",
                selectedTaskIds = new[] { "x", "y", "z" }, integrationTestPassed = true
            });
            Require(prep.GetProperty("ok").GetBoolean() && !File.Exists(Path.Combine(repo, "needed.txt")),
                "gitDevAdoptPrepare 失败或提前写入了目标磁盘");
            var inspNone = Call(bridge, "gitDevInspectAdoption", new
            {
                folder = repo, checkout = repo, baseCommit = baseHead, expectedBranch = "main",
                adoptedFiles = prep.GetProperty("plannedFiles")
            });
            Require(inspNone.GetProperty("ok").GetBoolean() && inspNone.GetProperty("overall").GetString() == "none_written",
                "未写入状态的 WAL 核验不正确: " + inspNone);

            // 9. 清理已采纳干净工作树正例
            object Target(string taskKey, JsonElement wt, JsonElement snapshot) => new
            {
                workDir = wt.GetProperty("workDir"), batchId, taskKey, adopted = true,
                inputRef = wt.GetProperty("inputRef"), inputCommit = wt.GetProperty("inputCommit"),
                verifiedRef = snapshot.GetProperty("verifiedRef"), verifiedCommit = snapshot.GetProperty("verifiedCommit"),
                verifiedTree = snapshot.GetProperty("verifiedTree")
            };
            var cleanTargets = new[] { Target("t1-a", wtA, snapA), Target("t2-b", wtB, snapB), Target("t3-c", wtC, snapC) };
            var cleanPreview = Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = true, targets = cleanTargets });
            Require(cleanPreview.GetProperty("worktrees").GetArrayLength() == 3 &&
                cleanPreview.GetProperty("refs").GetArrayLength() == 6, "预览必须精确绑定三棵已采纳工作树的六条引用");
            var cleanup = Call(bridge, "gitDevCleanup", new { folder = repo, dryRun = false, targets = cleanTargets,
                expectedTargets = cleanPreview.GetProperty("worktrees"), expectedRefs = cleanPreview.GetProperty("refs") });
            Require(cleanup.GetProperty("ok").GetBoolean() && !Directory.Exists(dirA) && !Directory.Exists(dirB) && !Directory.Exists(dirC), "已采纳工作树正例清理失败");
            Require(RunGit(repo, "for-each-ref", $"refs/tetra/dev/{batchId}/") == "", "已清理批次的临时引用未清除");
        }
        finally
        {
            try
            {
                string devParent = GitProjectBridge.GetDevParentDirectory(repo);
                if (Directory.Exists(devParent))
                {
                    foreach (var f in Directory.EnumerateFiles(devParent, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(devParent, true);
                }
            }
            catch { }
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
