using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal static class SoakEngineProgram
{
    private static readonly JsonSerializerOptions JsonPretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string RunGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {e}");
        return o.Trim();
    }

    private static JsonElement ToJson(object obj)
    {
        var raw = JsonSerializer.Serialize(obj, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static int CountTetraTempEntries(string tempDir)
    {
        if (!Directory.Exists(tempDir)) return 0;
        int count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(tempDir))
        {
            string name = Path.GetFileName(entry);
            if (name.StartsWith("tetra-", StringComparison.OrdinalIgnoreCase)) count++;
        }
        return count;
    }

    // Classify complete Git records, never a substring in a parent folder.
    // A task tree or an unrecognised checkout both fail the isolated soak.
    private sealed record WorktreeAudit(int RootCount, int ExpectedConflicts,
        List<string> Conflicts, List<string> Leaks, List<string> Unexpected)
    {
        public int FinalWorktrees => RootCount + Conflicts.Count + Leaks.Count + Unexpected.Count;
        public int PreservedConflictWorktrees => Conflicts.Count;
        public int LeakedTaskWorktrees => Leaks.Count;
        public bool Ok => RootCount == 1 && Conflicts.Count == ExpectedConflicts &&
                          Leaks.Count == 0 && Unexpected.Count == 0;
    }

    private static WorktreeAudit AuditTrees(string repo, int expectedConflicts)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        string raw = RunGit(root, "--no-optional-locks", "worktree", "list", "--porcelain", "-z");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<string>();
        var tasks = new List<string>();
        var other = new List<string>();
        int roots = 0;
        foreach (string row in raw.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = row.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || !fields[0].StartsWith("worktree ", StringComparison.Ordinal) ||
                !Path.IsPathFullyQualified(fields[0][9..]))
                throw new InvalidDataException("Invalid Git worktree record");
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fields[0][9..]));
            if (!seen.Add(path)) throw new InvalidDataException("Duplicate Git worktree");
            if (string.Equals(root, path, StringComparison.OrdinalIgnoreCase)) { roots++; continue; }
            string rel = Path.GetRelativePath(root + "-tetra-dev", path).Replace('\\', '/');
            string[] parts = rel.Split('/');
            if (parts.Length >= 2 && System.Text.RegularExpressions.Regex.IsMatch(parts[0], @"^soak-r[0-9]{3,}$"))
                tasks.Add(rel);
            else if (parts.Length == 2 && parts[0] == "conflicts" &&
                     parts[1].StartsWith("cfl-", StringComparison.Ordinal) && parts[1].Length > 4 &&
                     File.Exists(Path.Combine(path, ".git")) && !fields.Any(x => x.StartsWith("prunable")))
                conflicts.Add(rel);
            else other.Add(rel);
        }
        return new WorktreeAudit(roots, expectedConflicts, conflicts, tasks, other);
    }

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--audit")
        {
            var audit = AuditTrees(args[1], int.Parse(args[2]));
            using var output = new FileStream(args[3], FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(output, audit, JsonPretty);
            return audit.Ok ? 0 : 1;
        }
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: TETRA.Tests <workDir> <rounds> <reportPath>");
            return 2;
        }
        string workDir = Path.GetFullPath(args[0]);
        int rounds = int.Parse(args[1]);
        string reportPath = Path.GetFullPath(args[2]);

        string isolatedTemp = Path.Combine(workDir, "temp");
        string dataDir = Path.Combine(workDir, "data");
        string repoDir = Path.Combine(workDir, "soak-repo");
        Directory.CreateDirectory(isolatedTemp);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(repoDir);

        // Route Path.GetTempPath() to isolated temp dir so we can measure EXACT temp leaks!
        Environment.SetEnvironmentVariable("TEMP", isolatedTemp);
        Environment.SetEnvironmentVariable("TMP", isolatedTemp);
        Environment.SetEnvironmentVariable("TETRA_DATA_DIR", dataDir);

        // Initialize realistic multi-module repo (~300 files + test script)
        for (int m = 0; m < 10; m++)
        {
            string modDir = Path.Combine(repoDir, "src", $"mod-{m:D2}");
            Directory.CreateDirectory(modDir);
            for (int f = 0; f < 30; f++)
                File.WriteAllText(Path.Combine(modDir, $"file_{f:D2}.js"), $"module.exports = {m * 100 + f};\n", new UTF8Encoding(false));
        }
        File.WriteAllText(Path.Combine(repoDir, "shared.txt"), "line1\nline2\nline3\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(repoDir, "verify.cjs"),
            "'use strict';\nconst fs=require('node:fs');\nconst wait=Number(process.env.SOAK_WAIT_MS||0);\nconst ok=()=>console.log('SOAK_TEST_OK');\nif(wait>0)setTimeout(ok,wait);else ok();\n",
            new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(repoDir, ".gitignore"), "*.tmp\nbuild/\n", new UTF8Encoding(false));

        RunGit(repoDir, "init", "-b", "main");
        RunGit(repoDir, "config", "core.autocrlf", "false");
        RunGit(repoDir, "config", "user.name", "TETRA Soak");
        RunGit(repoDir, "config", "user.email", "tetra-soak@local.invalid");
        RunGit(repoDir, "add", "-A");
        RunGit(repoDir, "commit", "-m", "init soak repo");
        string baseCommit = RunGit(repoDir, "rev-parse", "HEAD");

        var gitBridge = new GitProjectBridge();
        var testBridge = new WorkflowTestBridge();
        var dataStore = new AppDataStore(dataDir);
        var handoffs = new List<object>();
        // Persist initial workspace.json so WorkflowTestBridge.PrepareAsync can verify project folder
        string initialWs = JsonSerializer.Serialize(new
        {
            activeId = "soak-proj",
            projects = new[] { new { id = "soak-proj", name = "Soak Repo", folder = repoDir } },
            handoffs
        });
        dataStore.SaveWorkspaceJson(initialWs);
        var samples = new List<object>();
        var errors = new List<string>();
        var totalSw = Stopwatch.StartNew();

        int totalSubprocessTests = 0;
        int totalConflictsResolved = 0;
        int totalCancelledTests = 0;

        for (int r = 1; r <= rounds; r++)
        {
            var rSw = Stopwatch.StartNew();
            string batchId = $"soak-r{r:D3}";
            bool isConflictRound = (r % 5 == 0);
            try
            {
                // 1. Preflight
                var pre = ToJson(await gitBridge.Handle("gitDevPreflight", ToJson(new { folder = repoDir })));
                if (!pre.GetProperty("canIsolate").GetBoolean())
                    throw new Exception($"R{r} preflight failed: {pre}");

                // 2. Create 3 worktrees (A & B parallel; C depends on A+B unless conflict round where A & B collide on shared.txt)
                var tasksOut = new List<(string Id, string Key, string WorkDir, string InputCommit, string VerifiedCommit, string VerifiedRef, string VerifiedTree)>();
                for (int t = 1; t <= 2; t++)
                {
                    string tk = $"task-{t:D2}";
                    var cr = ToJson(await gitBridge.Handle("gitDevCreateWorktree", ToJson(new
                    {
                        folder = repoDir, batchId, taskKey = tk, baseCommit, depends = Array.Empty<object>()
                    })));
                    if (!cr.GetProperty("ok").GetBoolean()) throw new Exception($"R{r} create {tk} failed: {cr}");
                    string wt = cr.GetProperty("workDir").GetString()!;
                    string inp = cr.GetProperty("inputCommit").GetString()!;

                    if (isConflictRound)
                    {
                        File.WriteAllText(Path.Combine(wt, "shared.txt"), $"line1\nround-{r}-from-{tk}\nline3\n", new UTF8Encoding(false));
                    }
                    else
                    {
                        File.WriteAllText(Path.Combine(wt, "src", $"mod-{t:D2}", $"r{r:D3}_{tk}.js"), $"module.exports = '{batchId}-{tk}';\n", new UTF8Encoding(false));
                    }

                    // Run real WorkflowTestBridge test in worktree!
                    string curWs = dataStore.LoadWorkspaceJson()!;
                    var prepTest = await testBridge.PrepareAsync(ToJson(new
                    {
                        projectId = "soak-proj", folder = wt, command = "node verify.cjs",
                        timeoutSeconds = 20, taskId = $"r{r}-{tk}", runId = $"run-{r}-{tk}", stage = "task", taskKey = tk, taskTitle = $"R{r} {tk}"
                    }), curWs);
                    if (!prepTest.Ok || string.IsNullOrEmpty(prepTest.Ticket))
                        throw new Exception($"R{r} testPrepare {tk} failed: {prepTest.Status}");
                    string ticket = prepTest.Ticket;
                    var runTest = await testBridge.RunAsync(ToJson(new { ticket, taskId = $"r{r}-{tk}", runId = $"run-{r}-{tk}" }));
                    testBridge.Release(ticket);
                    totalSubprocessTests++;
                    if (!runTest.Ok) throw new Exception($"R{r} test {tk} failed: {runTest.Status}");

                    var sn = ToJson(await gitBridge.Handle("gitDevSnapshot", ToJson(new
                    {
                        folder = repoDir, workDir = wt, batchId, taskKey = tk, inputCommit = inp, title = $"R{r} {tk}"
                    })));
                    if (!sn.GetProperty("ok").GetBoolean()) throw new Exception($"R{r} snap {tk} failed: {sn}");
                    tasksOut.Add(($"r{r}-{tk}", tk, wt, inp,
                        sn.GetProperty("verifiedCommit").GetString()!,
                        sn.GetProperty("verifiedRef").GetString()!,
                        sn.GetProperty("verifiedTree").GetString()!));
                }

                // Every 6th round: also exercise real mid-flight test cancellation (child process job cleanup!)
                if (r % 6 == 0)
                {
                    string curWs = dataStore.LoadWorkspaceJson()!;
                    var prepCancel = await testBridge.PrepareAsync(ToJson(new
                    {
                        projectId = "soak-proj", folder = tasksOut[0].WorkDir,
                        command = "node -e \"setTimeout(()=>console.log('SHOULD_NOT_FINISH'), 15000)\"",
                        timeoutSeconds = 20, taskId = $"r{r}-cancel", runId = $"run-{r}-cancel", stage = "task"
                    }), curWs);
                    string cTicket = prepCancel.Ticket!;
                    var runCancelTask = testBridge.RunAsync(ToJson(new { ticket = cTicket, taskId = $"r{r}-cancel", runId = $"run-{r}-cancel" }));
                    await Task.Delay(250);
                    testBridge.Release(cTicket);
                    var cancelRes = await runCancelTask;
                    totalCancelledTests++;
                    if (!cancelRes.Cancelled)
                        throw new Exception($"R{r} cancel failed to cancel: {cancelRes.Status}");
                }

                // Task 3
                if (!isConflictRound)
                {
                    var cr3 = ToJson(await gitBridge.Handle("gitDevCreateWorktree", ToJson(new
                    {
                        folder = repoDir, batchId, taskKey = "task-03", baseCommit,
                        depends = tasksOut.Select(x => new { taskId = x.Id, title = x.Id, inputCommit = x.InputCommit, verifiedCommit = x.VerifiedCommit, verifiedRef = x.VerifiedRef }).ToArray()
                    })));
                    if (!cr3.GetProperty("ok").GetBoolean()) throw new Exception($"R{r} create t3 failed: {cr3}");
                    string wt3 = cr3.GetProperty("workDir").GetString()!;
                    string inp3 = cr3.GetProperty("inputCommit").GetString()!;
                    File.WriteAllText(Path.Combine(wt3, "src", "mod-03", $"r{r:D3}_t3.js"), $"module.exports = '{batchId}-t3';\n", new UTF8Encoding(false));
                    var sn3 = ToJson(await gitBridge.Handle("gitDevSnapshot", ToJson(new
                    {
                        folder = repoDir, workDir = wt3, batchId, taskKey = "task-03", inputCommit = inp3, title = $"R{r} t3"
                    })));
                    tasksOut.Add(($"r{r}-t3", "task-03", wt3, inp3,
                        sn3.GetProperty("verifiedCommit").GetString()!,
                        sn3.GetProperty("verifiedRef").GetString()!,
                        sn3.GetProperty("verifiedTree").GetString()!));
                }

                var specs = tasksOut.Select((x, idx) => new
                {
                    taskId = x.Id, title = x.Id, inputCommit = x.InputCommit,
                    verifiedCommit = x.VerifiedCommit, verifiedRef = x.VerifiedRef,
                    depends = (!isConflictRound && idx == 2) ? new[] { tasksOut[0].Id, tasksOut[1].Id } : Array.Empty<string>()
                }).ToArray();

                // 3. Preview (or resolve conflict if conflict round)
                string intId, intCommit, intTree, snapHash;
                var prev = ToJson(await gitBridge.Handle("gitDevPreview", ToJson(new { folder = repoDir, baseCommit, tasks = specs })));
                if (isConflictRound)
                {
                    if (!prev.GetProperty("conflicted").GetBoolean()) throw new Exception($"R{r} expected conflict!");
                    var cw = ToJson(await gitBridge.Handle("gitDevConflictWorktree", ToJson(new
                    {
                        folder = repoDir, action = "create",
                        leftCommit = prev.GetProperty("conflictLeftCommit").GetString(),
                        rightCommit = prev.GetProperty("conflictRightCommit").GetString()
                    })));
                    string cDir = cw.GetProperty("workDir").GetString()!;
                    File.WriteAllText(Path.Combine(cDir, "shared.txt"), $"line1\nresolved-round-{r}\nline3\n", new UTF8Encoding(false));
                    var rc = ToJson(await gitBridge.Handle("gitDevConflictWorktree", ToJson(new
                    {
                        folder = repoDir, action = "recheck",
                        conflictId = cw.GetProperty("conflictId").GetString(),
                        workDir = cDir,
                        leftCommit = prev.GetProperty("conflictLeftCommit").GetString(),
                        rightCommit = prev.GetProperty("conflictRightCommit").GetString(),
                        baseCommit, selectedTaskIds = tasksOut.Select(x => x.Id).ToArray()
                    })));
                    if (!rc.GetProperty("ok").GetBoolean() || rc.GetProperty("conflicted").GetBoolean())
                        throw new Exception($"R{r} conflict recheck failed: {rc}");
                    intId = rc.GetProperty("integrationId").GetString()!;
                    intCommit = rc.GetProperty("integrationCommit").GetString()!;
                    intTree = rc.GetProperty("integrationTree").GetString()!;
                    snapHash = rc.GetProperty("snapshotHash").GetString()!;
                    totalConflictsResolved++;
                }
                else
                {
                    if (!prev.GetProperty("ok").GetBoolean() || prev.GetProperty("conflicted").GetBoolean())
                        throw new Exception($"R{r} preview failed: {prev}");
                    intId = prev.GetProperty("integrationId").GetString()!;
                    intCommit = prev.GetProperty("integrationCommit").GetString()!;
                    intTree = prev.GetProperty("integrationTree").GetString()!;
                    snapHash = prev.GetProperty("snapshotHash").GetString()!;
                }

                // 4. Integration test + WAL adopt + safe rollback + safe cleanup
                var jt = ToJson(await gitBridge.Handle("gitDevIntegrationTest", ToJson(new
                {
                    folder = repoDir, integrationId = intId, integrationCommit = intCommit,
                    command = "node verify.cjs", timeoutSeconds = 20
                })));
                totalSubprocessTests++;
                if (!jt.GetProperty("ok").GetBoolean()) throw new Exception($"R{r} joint test failed: {jt}");

                var prep = ToJson(await gitBridge.Handle("gitDevAdoptPrepare", ToJson(new
                {
                    folder = repoDir, checkout = repoDir, integrationCommit = intCommit, integrationTree = intTree,
                    snapshotHash = snapHash, baseCommit, expectedBranch = "main",
                    selectedTaskIds = tasksOut.Select(x => x.Id).ToArray(), integrationTestPassed = true
                })));
                if (!prep.GetProperty("ok").GetBoolean()) throw new Exception($"R{r} adoptPrepare failed: {prep}");

                var adopt = ToJson(await gitBridge.Handle("gitDevAdopt", ToJson(new
                {
                    folder = repoDir, checkout = repoDir,
                    adoptionId = prep.GetProperty("adoptionId").GetString(),
                    plannedFiles = prep.GetProperty("plannedFiles"),
                    integrationCommit = intCommit, integrationTree = intTree,
                    snapshotHash = snapHash, baseCommit, expectedBranch = "main",
                    selectedTaskIds = tasksOut.Select(x => x.Id).ToArray(), integrationTestPassed = true
                })));
                if (!adopt.GetProperty("ok").GetBoolean()) throw new Exception($"R{r} adopt failed: {adopt}");

                var rb = ToJson(await gitBridge.Handle("gitDevRollback", ToJson(new
                {
                    folder = repoDir, checkout = repoDir,
                    adoptionId = adopt.GetProperty("adoptionId").GetString(),
                    expectedBranch = "main", expectedFolder = repoDir, baseCommit,
                    adoptedFiles = adopt.GetProperty("adoptedFiles")
                })));
                if (!rb.GetProperty("ok").GetBoolean() || !rb.GetProperty("fullyReverted").GetBoolean())
                    throw new Exception($"R{r} rollback failed: {rb}");

                var cleanTargets = tasksOut.Select(x => new
                {
                    taskId = x.Id, batchId, taskKey = x.Key, workDir = x.WorkDir,
                    inputCommit = x.InputCommit, inputRef = $"refs/tetra/dev/{batchId}/{x.Key}/base",
                    verifiedCommit = x.VerifiedCommit, verifiedRef = x.VerifiedRef, verifiedTree = x.VerifiedTree,
                    adopted = true
                }).ToArray();
                var clDry = ToJson(await gitBridge.Handle("gitDevCleanup", ToJson(new { folder = repoDir, dryRun = true, targets = cleanTargets })));
                var expWts = clDry.GetProperty("worktrees").EnumerateArray().Select(e => e.GetString()!).ToArray();
                var expRefs = clDry.GetProperty("refs").EnumerateArray().Select(e => e.GetString()!).ToArray();
                var clRun = ToJson(await gitBridge.Handle("gitDevCleanup", ToJson(new
                {
                    folder = repoDir, dryRun = false, targets = cleanTargets, expectedTargets = expWts, expectedRefs = expRefs
                })));
                if (!clRun.GetProperty("ok").GetBoolean() || expWts.Length != tasksOut.Count)
                    throw new Exception($"R{r} cleanup failed: expWts={expWts.Length} res={clRun}");

                // 5. Persist workspace.json with accumulating handoffs
                handoffs.Add(new
                {
                    id = $"soak-h-{r:D4}", projectId = "soak-proj", agent = (r % 2 == 0) ? "claude" : "codex",
                    task = $"长稳第 {r} 轮批次任务", receipt = $"第 {r} 轮完成，快照 {intCommit[..8]}，影响 {tasksOut.Count} 项",
                    createdAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                var wsJson = JsonSerializer.Serialize(new
                {
                    activeId = "soak-proj",
                    projects = new[] { new { id = "soak-proj", name = "Soak Repo", folder = repoDir } },
                    handoffs
                });
                var (wsOk, wsMsg) = dataStore.SaveWorkspaceJson(wsJson);
                if (!wsOk) throw new Exception($"R{r} SaveWorkspaceJson failed: {wsMsg}");
            }
            catch (Exception ex)
            {
                errors.Add($"Round {r}: {ex.Message}");
            }
            rSw.Stop();

            if (r == 1 || r % 5 == 0 || r == rounds)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var p = Process.GetCurrentProcess();
                p.Refresh();
                int intRefs = RunGit(repoDir, "for-each-ref", "--format=%(refname)", "refs/tetra/dev/integrate/")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                int allDevRefs = RunGit(repoDir, "for-each-ref", "--format=%(refname)", "refs/tetra/dev/")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                int wtCount = RunGit(repoDir, "worktree", "list", "--porcelain")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l.StartsWith("worktree "));
                int tempLeaks = CountTetraTempEntries(isolatedTemp);
                var sample = new
                {
                    round = r,
                    roundMs = rSw.ElapsedMilliseconds,
                    managedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2),
                    workingSetMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 2),
                    handles = p.HandleCount,
                    threads = p.Threads.Count,
                    integrateRefs = intRefs,
                    allDevRefs,
                    worktrees = wtCount,
                    tempLeaks,
                    wsBytes = new FileInfo(dataStore.WorkspaceFile).Length
                };
                samples.Add(sample);
                Console.WriteLine($"[SOAK R{r:D2}/{rounds}] ms={sample.roundMs} heap={sample.managedMb}MB ws={sample.workingSetMb}MB handles={sample.handles} threads={sample.threads} intRefs={intRefs} allRefs={allDevRefs} wt={wtCount} tmpLeaks={tempLeaks}");
            }
        }

        totalSw.Stop();
        int finalTempLeaks = CountTetraTempEntries(isolatedTemp);
        int finalIntRefs = RunGit(repoDir, "for-each-ref", "--format=%(refname)", "refs/tetra/dev/integrate/")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        var worktreeAudit = AuditTrees(repoDir, rounds / 5);
        int finalWorktrees = worktreeAudit.FinalWorktrees;
        int leakedTaskWorktrees = worktreeAudit.LeakedTaskWorktrees;
        int preservedConflictWorktrees = worktreeAudit.PreservedConflictWorktrees;
        bool repoClean = RunGit(repoDir, "status", "--porcelain").Length == 0;

        // Check handle/memory stability between early steady-state (R5) and final (R30)
        var sList = samples.Select(x => ToJson(x)).ToList();
        var early = sList.First(x => x.GetProperty("round").GetInt32() == Math.Min(5, rounds));
        var last = sList[^1];
        int handleDelta = last.GetProperty("handles").GetInt32() - early.GetProperty("handles").GetInt32();
        double heapDeltaMb = last.GetProperty("managedMb").GetDouble() - early.GetProperty("managedMb").GetDouble();

        bool pass = errors.Count == 0 &&
                    totalConflictsResolved == (rounds / 5) &&
                    finalTempLeaks == 0 &&
                    finalIntRefs <= 24 &&
                    worktreeAudit.Ok && leakedTaskWorktrees == 0 &&
                    preservedConflictWorktrees == (rounds / 5) &&
                    repoClean &&
                    handleDelta < 80 &&
                    heapDeltaMb < 40.0;

        var report = new
        {
            ok = pass,
            rounds,
            totalElapsedMs = totalSw.ElapsedMilliseconds,
            totalSubprocessTests,
            totalConflictsResolved,
            totalCancelledTests,
            finalTempLeaks,
            finalIntRefs,
            worktreeAudit, finalWorktrees,
            leakedTaskWorktrees,
            preservedConflictWorktrees,
            repoClean,
            handleDeltaFromR5 = handleDelta,
            heapDeltaMbFromR5 = Math.Round(heapDeltaMb, 2),
            errors,
            samples
        };
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, JsonPretty), new UTF8Encoding(false));
        Console.WriteLine($"[SOAK DONE] ok={pass} rounds={rounds} elapsed={totalSw.ElapsedMilliseconds}ms conflicts={totalConflictsResolved} handleDelta={handleDelta} heapDelta={heapDeltaMb:F2}MB tempLeaks={finalTempLeaks} intRefs={finalIntRefs} leakedTaskWt={leakedTaskWorktrees} preservedConflictWt={preservedConflictWorktrees} clean={repoClean} errors={errors.Count}");
        return pass ? 0 : 1;
    }
}
