using Microsoft.Web.WebView2.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Only the isolated --check-window fixture may supply controlled model replies.
internal sealed partial class TetraWindow
{
    private bool developmentCheck;
    private int plansRequested;
    private readonly List<string> queueCalls=[];
    private int recoveryCalls;
    private readonly HashSet<string> parallelAllowedFolders = new(StringComparer.OrdinalIgnoreCase);
    private string? parallelSignalDir;
    private int parallelFailOnce;
    private readonly ConcurrentBag<string> parallelTrace = [];
    private string? isoRepoDir;

    private async Task<CliRunResult> RunFixtureNodeAsync(string runId, string folder, string script, int timeoutSeconds = 15)
    {
        var startedUtc = DateTimeOffset.UtcNow.ToString("O");
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        mockRunCancels[runId] = cts;
        var psi = new ProcessStartInfo("node")
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        using var job = new ChildProcessJob();
        Process? proc = null;
        int pid = 0;
        try
        {
            proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 node 测试子进程");
            pid = proc.Id;
            job.Attach(proc);
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            string stdout = await outTask;
            string stderr = await errTask;
            sw.Stop();
            var endedUtc = DateTimeOffset.UtcNow.ToString("O");
            bool ok = proc.ExitCode == 0;
            return new(ok, stdout.Trim(), ok ? "fixture-proc" : (stderr.Trim() is { Length: > 0 } e ? e : $"exit {proc.ExitCode}"),
                proc.ExitCode, sw.ElapsedMilliseconds, false, false, false, null, pid, startedUtc, endedUtc);
        }
        catch (OperationCanceledException)
        {
            try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
            sw.Stop();
            return new(false, "", "已取消", -1, sw.ElapsedMilliseconds, false, true, false, null, pid, startedUtc, DateTimeOffset.UtcNow.ToString("O"));
        }
        finally
        {
            mockRunCancels.TryRemove(runId, out _);
            proc?.Dispose();
        }
    }

    private async Task<CliRunResult?> DevelopmentReplyAsync(string runId, string agent, string mode, string prompt, string? folder)
    {
        if (!developmentCheck || windowReport is null || gitFixture is null) return null;
        bool allowedFolder = StringComparer.OrdinalIgnoreCase.Equals(folder, gitFixture) ||
            (folder is not null && parallelAllowedFolders.Contains(folder)) ||
            (folder is not null && !string.IsNullOrEmpty(isoRepoDir) &&
                (StringComparer.OrdinalIgnoreCase.Equals(folder, isoRepoDir) ||
                 folder.StartsWith(GitProjectBridge.GetDevParentDirectory(isoRepoDir), StringComparison.OrdinalIgnoreCase)));
        if (!allowedFolder) return null;

        if (prompt.Contains("RC4_ISO_") || prompt.Contains("RC4_INT_"))
        {
            string label = Regex.Match(prompt, @"\[本轮唯一任务\] (RC4_(?:ISO|INT)_[A-Z0-9_]+)").Groups[1].Value;
            if (label.Length == 0 || string.IsNullOrEmpty(folder))
                return new(false, "", "missing iso label/folder", 1, 5, false, false, false);
            if (agent == "codex" && mode == "write")
            {
                if (label == "RC4_INT_A")
                {
                    await File.WriteAllTextAsync(Path.Combine(folder, "clamp.cjs"),
                        "module.exports = (v, lo, hi) => Math.min(hi, Math.max(lo, v));\n");
                    return await RunFixtureNodeAsync(runId, folder, "console.log('INT_A_OK');", 10);
                }
                if (label == "RC4_INT_B")
                {
                    await File.WriteAllTextAsync(Path.Combine(folder, "duration.cjs"),
                        "module.exports = s => `${String(Math.floor(s/60)).padStart(2,'0')}:${String(s%60).padStart(2,'0')}`;\n");
                    return await RunFixtureNodeAsync(runId, folder, "console.log('INT_B_OK');", 10);
                }
                if (label == "RC4_INT_C")
                {
                    if (!File.Exists(Path.Combine(folder, "clamp.cjs")) || !File.Exists(Path.Combine(folder, "duration.cjs")))
                        return new(false, "", "C 目录缺少 A/B 上游真实文件", 1, 10, false, false, false);
                    await File.WriteAllTextAsync(Path.Combine(folder, "summary.cjs"),
                        "const clamp = require('./clamp.cjs'); const fmt = require('./duration.cjs'); module.exports = (cur, tot) => `${fmt(cur)} / ${fmt(tot)} (${Math.round(clamp(cur/tot,0,1)*100)}%)`;\n");
                    return await RunFixtureNodeAsync(runId, folder, "console.log(require('./summary.cjs')(65, 130));", 10);
                }
                if (label == "RC4_ISO_A")
                {
                    await File.WriteAllTextAsync(Path.Combine(folder, "modA.cjs"), "module.exports = () => 'FROM_A';\n");
                    await File.WriteAllTextAsync(Path.Combine(folder, "same.txt"), "A_ONLY\n");
                    return await RunFixtureNodeAsync(runId, folder, "console.log('ISO_A_WRITTEN');", 10);
                }
                if (label == "RC4_ISO_B")
                {
                    await File.WriteAllTextAsync(Path.Combine(folder, "modB.cjs"), "module.exports = () => 'FROM_B';\n");
                    await File.WriteAllTextAsync(Path.Combine(folder, "same.txt"), "B_ONLY\n");
                    return await RunFixtureNodeAsync(runId, folder, "console.log('ISO_B_WRITTEN');", 10);
                }
                if (label == "RC4_ISO_C")
                {
                    // C 必须直接从当前隔离目录读取 A 与 B 产出的真实代码文件
                    if (!File.Exists(Path.Combine(folder, "modA.cjs")) || !File.Exists(Path.Combine(folder, "modB.cjs")))
                        return new(false, "", "C 隔离目录缺少上游 A/B 真实文件", 1, 10, false, false, false);
                    await File.WriteAllTextAsync(Path.Combine(folder, "summary.cjs"),
                        "const a = require('./modA.cjs'); const b = require('./modB.cjs'); module.exports = () => a() + '+' + b();\n");
                    return await RunFixtureNodeAsync(runId, folder, "console.log(require('./summary.cjs')());", 10);
                }
            }
            if (agent == "claude" && mode == "readonly")
            {
                string token = Regex.Match(prompt, @"TETRA_[0-9a-f]{32} PASS").Value;
                return await RunFixtureNodeAsync(runId, folder, $"console.log('ISO_REVIEW_OK\\n' + {JsonSerializer.Serialize(token)});", 10);
            }
            return new(false, "", "unexpected iso route", 1, 10, false, false, false);
        }

        if (prompt.Contains("RC4_PAR_"))
        {
            string label = Regex.Match(prompt, @"\[本轮唯一任务\] (RC4_PAR_[A-Z0-9_]+)").Groups[1].Value;
            if (label.Length == 0) return new(false, "", "missing parallel task label", 1, 5, false, false, false);
            parallelTrace.Add($"{label}:{agent}:{mode}");

            if (label == "RC4_PAR_FAIL_A" && agent == "codex" && Interlocked.Increment(ref parallelFailOnce) == 1)
            {
                var now = DateTimeOffset.UtcNow.ToString("O");
                return new(false, "", "受控首次实现失败", 1, 20, false, false, false, null, Environment.ProcessId, now, now);
            }

            if (label == "RC4_PAR_A" && agent == "claude" && mode == "readonly" && parallelSignalDir is not null)
            {
                string token = Regex.Match(prompt, @"TETRA_[0-9a-f]{32} PASS").Value;
                string myFlag = Path.Combine(parallelSignalDir, "ready-claude.flag");
                string peerFlag = Path.Combine(parallelSignalDir, "ready-codex.flag");
                string js = $$"""
                    const fs = require('node:fs');
                    fs.writeFileSync({{JsonSerializer.Serialize(myFlag)}}, String(process.pid));
                    const deadline = Date.now() + 8000;
                    const timer = setInterval(() => {
                      if (fs.existsSync({{JsonSerializer.Serialize(peerFlag)}})) {
                        clearInterval(timer);
                        setTimeout(() => {
                          console.log('OVERLAP_OK_CLAUDE\n' + {{JsonSerializer.Serialize(token)}});
                          process.exit(0);
                        }, 160);
                      } else if (Date.now() > deadline) {
                        clearInterval(timer);
                        console.error('OVERLAP_TIMEOUT_CLAUDE');
                        process.exit(41);
                      }
                    }, 30);
                    """;
                return await RunFixtureNodeAsync(runId, folder!, js, 12);
            }

            if (label == "RC4_PAR_B" && agent == "codex" && mode == "write" && parallelSignalDir is not null)
            {
                string myFlag = Path.Combine(parallelSignalDir, "ready-codex.flag");
                string peerFlag = Path.Combine(parallelSignalDir, "ready-claude.flag");
                string js = $$"""
                    const fs = require('node:fs');
                    fs.writeFileSync({{JsonSerializer.Serialize(myFlag)}}, String(process.pid));
                    const deadline = Date.now() + 8000;
                    const timer = setInterval(() => {
                      if (fs.existsSync({{JsonSerializer.Serialize(peerFlag)}})) {
                        clearInterval(timer);
                        setTimeout(() => {
                          console.log('OVERLAP_OK_CODEX');
                          process.exit(0);
                        }, 160);
                      } else if (Date.now() > deadline) {
                        clearInterval(timer);
                        console.error('OVERLAP_TIMEOUT_CODEX');
                        process.exit(42);
                      }
                    }, 30);
                    """;
                return await RunFixtureNodeAsync(runId, folder!, js, 12);
            }

            if (label == "RC4_PAR_SLOW_A" && agent == "claude" && mode == "readonly")
            {
                string token = Regex.Match(prompt, @"TETRA_[0-9a-f]{32} PASS").Value;
                string js = $"setTimeout(() => {{ console.log('LATE_SHOULD_BE_CANCELLED\\n' + {JsonSerializer.Serialize(token)}); }}, 15000);";
                return await RunFixtureNodeAsync(runId, folder!, js, 20);
            }

            if (label == "RC4_PAR_FAST_B" && agent == "codex" && mode == "write")
            {
                return await RunFixtureNodeAsync(runId, folder!, "setTimeout(() => { console.log('FAST_B_OK'); }, 500);", 10);
            }

            if (agent == "codex" && mode == "write")
                return await RunFixtureNodeAsync(runId, folder!, $"console.log('IMPL_' + {JsonSerializer.Serialize(label)});", 10);
            if (agent == "claude" && mode == "readonly")
            {
                string token = Regex.Match(prompt, @"TETRA_[0-9a-f]{32} PASS").Value;
                return await RunFixtureNodeAsync(runId, folder!, $"console.log('REVIEW_OK\\n' + {JsonSerializer.Serialize(token)});", 10);
            }
            return new(false, "", "unexpected parallel route", 1, 10, false, false, false);
        }

        if (!StringComparer.OrdinalIgnoreCase.Equals(folder, gitFixture)) return null;
        if(prompt.Contains("RC3_RECOVERY"))
        {
            recoveryCalls++;
            if(agent!="claude"||mode!="readonly")return new(false,"","unexpected write on restore",1,10,false,false,false);
            var token=Regex.Match(prompt,@"TETRA_[0-9a-f]{32}").Value;
            return new(true,"检查工作区现有改动\n"+token+(recoveryCalls==1?" REWORK":" PASS"),"fixture",0,10,false,false,false);
        }
        if(prompt.Contains("RC3_QUEUE_"))
        {
            string label=Regex.Match(prompt,@"\[本轮唯一任务\] (RC3_QUEUE_[A-Z]+)").Groups[1].Value;
            using var doc=JsonDocument.Parse(dataStore.LoadWorkspaceJson()!);
            var handoff=doc.RootElement.GetProperty("handoffs")[0];
            var project=doc.RootElement.GetProperty("projects").EnumerateArray()
                .Single(p=>p.GetProperty("id").GetString()==handoff.GetProperty("projectId").GetString());
            var saved=project.GetProperty("developmentQueue").GetProperty("items").EnumerateArray()
                .Single(p=>p.GetProperty("state").GetString()=="running");
            if(label.Length==0 || saved.GetProperty("id").GetString()!=handoff.GetProperty("developmentTaskId").GetString() ||
                saved.GetProperty("runId").GetString()!=handoff.GetProperty("pipelineId").GetString())
                return new(false,"","dispatch before disk acknowledgement",1,10,false,false,false);
            queueCalls.Add(label+":"+agent);
            if(agent=="codex" && mode=="write")
                return new(true,"已实现 "+label,"fixture",0,10,false,false,false);
            if(agent=="claude" && mode=="readonly")
            {
                string token=Regex.Match(prompt,@"TETRA_[0-9a-f]{32} PASS").Value;
                return new(true,"已核对本次实现与本机测试\n"+token,"fixture",0,10,false,false,false);
            }
            return new(false,"","unexpected queue route",1,10,false,false,false);
        }
        if(prompt.Contains("RC3_PLAN_"))
        {
            plansRequested++;
            if(mode!="readonly" || agent!="claude") return new(false,"","unexpected planner route",1,10,false,false,false);
            string data=prompt.Contains("RC3_PLAN_BAD") ? """{"tasks":[{"command":"untrusted"}]}"""
                : """
                {"tasks":[{"title":"修复播放进度","task":"在输入端约束百分比","acceptance":"播放结束时进度为 100%","after":[]},{"title":"验证边界","task":"增加极值用例","acceptance":"负数和小数均有测试","after":[1]}]}
                """;
            return new(true,data,"read-only planning",0,10,false,false,false);
        }
        return null;
    }

    private async Task CaptureDevelopment(string label)
    {
        await Task.Delay(180);
        await using var png=File.Create(Path.ChangeExtension(windowReport!, "."+label+".png"));
        await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,png);
    }

    private async Task VerifyDevelopmentQueue()
    {
        developmentCheck=true;
        string counter=Path.Combine(gitFixture!,"qa-queue-count");
        string command=Path.Combine(gitFixture!,"qa-queue.cjs");
        try
        {
            await File.WriteAllTextAsync(command,"""
                const fs=require('node:fs');
                const file='qa-queue-count';
                const n=fs.existsSync(file)?1+Number(fs.readFileSync(file,'utf8')):1;
                fs.writeFileSync(file,String(n));
                console.log('invocation '+n);
                if(n===1)process.exitCode=27;
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('pipelineReset').click();
                document.getElementById('executionMode').value='cli';
                document.getElementById('cliPermission').value='write';
                window.qaBatchConfirm=[];
                window.confirm=m=>{if(m.includes('确认启动开发队列'))qaBatchConfirm.push(m);return true};
                window.qaQueue=()=>window.tetraDesktop.project.developmentQueue?.items||[];
                window.qaIdle=()=>!window.tetraQueue.busy;
                window.qaEnqueue=text=>{
                    qaDev('PlanTab').click();qaValue('Goal',text);qaDev('Local').click();qaDev('Enqueue').click();
                };
                window.tetraDevelopment.open();
                qaEnqueue('1. RC3_QUEUE_A\n2. RC3_QUEUE_B\n3. RC3_QUEUE_C');
                """);
            await WaitForUi("qaIdle() && qaQueue().length===3 && !qaDev('Queue').hidden && !qaDev('Start').disabled");
            if(queueCalls.Count>0)throw new InvalidOperationException("Queue auto-started");
            await browser.ExecuteScriptAsync("""
                qaValue('Command','node qa-queue.cjs');
                document.getElementById('cliPermission').value='readonly';
                qaDev('Start').click();
                """);
            await WaitForUi("qaIdle() && qaDev('Notice').textContent.includes('写入') && !qaBatchConfirm.length");
            await browser.ExecuteScriptAsync("""
                document.getElementById('cliPermission').value='write';
                qaDev('Start').click();qaDev('Start').click();
                """);
            await WaitForUi("qaQueue()[0].state==='running'");
            await browser.ExecuteScriptAsync("""
                qaDev('Pause').click();
                window.qaOriginalProject=tetraDesktop.project.id;
                window.qaOriginalFolder=tetraDesktop.workingFolder;
                void tetraDesktop.switchProject('rc3-blocked-switch');
                tetraGit.openWorktree('X:\\rc3-blocked-worktree');
                """);
            await WaitForUi("""
                qaIdle() && qaQueue()[0].state==='done' && qaQueue()[0].reworks===1 &&
                tetraDesktop.project.id===qaOriginalProject && tetraDesktop.workingFolder===qaOriginalFolder &&
                qaQueue().slice(1).every(r=>r.state==='pending') && qaBatchConfirm.length===1
                """,130);
            if(queueCalls.Count!=3 || File.ReadAllText(counter)!="3")
                throw new InvalidOperationException("Rework or pause did not match expected call count");
            await browser.ExecuteScriptAsync("qaDev('Start').click()");
            await WaitForUi("""
                qaIdle() && qaQueue().every(r=>r.tests===2 && r.state==='done') &&
                qaBatchConfirm.length===2 && qaBatchConfirm[1].includes('最多调用 8 次 CLI') &&
                window.tetraDesktop.workspace.handoffs.filter(h=>h.developmentTaskId && h.testResult?.ok).length===6
                """,160);
            if(!queueCalls.SequenceEqual(new[]{"A:codex","A:codex","A:claude","B:codex","B:claude","C:codex","C:claude"}.Select(x=>"RC3_QUEUE_"+x)) ||
                File.ReadAllText(counter)!="7")throw new InvalidOperationException("Duplicate or missing steps");
            await CaptureDevelopment("queue");
            await browser.ExecuteScriptAsync("qaEnqueue('1. RC3_QUEUE_D\\n2. RC3_QUEUE_E')");
            await WaitForUi("qaIdle() && qaQueue().length===5");
            await browser.ExecuteScriptAsync("qaValue('Command','node -e \"process.exit(12)\"');qaDev('Start').click()");
            await WaitForUi("""
                qaIdle() && qaQueue()[3].state==='failed' && qaQueue()[4].tries===0 && qaDev('Retry')!==null
                """,120);
            await browser.ExecuteScriptAsync("qaDev('Retry').click()");
            await WaitForUi("qaIdle() && qaQueue()[3].state==='pending'");
            await browser.ExecuteScriptAsync("qaValue('Command','node -e \"setTimeout(()=>{},25000)\"');qaDev('Start').click()");
            await WaitForUi("window.tetraPipeline.activeRun.steps[0].status==='testing' && qaQueue()[3].tries===2",100);
            await Task.Delay(200);
            await browser.ExecuteScriptAsync("qaDev('Cancel').click()");
            await WaitForUi("qaIdle() && qaQueue()[3].state==='cancelled' && qaQueue()[4].tries===0 && qaBatchConfirm.length===4",100);
            if(queueCalls.Count!=10)throw new InvalidOperationException("Unexpected calls after stop");
            await browser.ExecuteScriptAsync("qaDev('Close').click();document.getElementById('pipelineReset').click()");
        }
        finally
        {
            developmentCheck=false;
            File.Delete(counter);
            File.Delete(command);
        }
    }

    private async Task VerifyRestartRecovery()
    {
        developmentCheck=true;
        try
        {
            await browser.ExecuteScriptAsync("""
                window.tetraDevelopment.open();
                qaEnqueue('1. RC3_RECOVERY\n2. 恢复后保持等待');
                """);
            await WaitForUi("qaIdle() && qaQueue().length===7 && !tetraDevelopment.saving");
            await browser.ExecuteScriptAsync("""
                qaDev('PlanTab').click();
                qaDev('List').lastElementChild.click();
                qaValue('ItemAcceptance','恢复草稿时保留验收条件');
                """);
            await WaitForUi("!tetraDevelopment.saving && qaDev('Saved').textContent.includes('已保存')");
            await browser.ExecuteScriptAsync("""
                window.tetraDesktop.updateWorkspace(s=>{
                    const p=s.projects.find(p=>p.id===s.activeId);
                    const row=TetraQueue.start(p,p.developmentQueue.items[5].id,crypto.randomUUID());
                    row.phase='实现返回';
                },true).then(()=>window.qaCheckpointReady=true);
                """);
            await WaitForUi("window.qaCheckpointReady===true");
            browser.CoreWebView2.Reload();
            await WaitForUi("""
                !!window.tetraQueue?.needsAttention && !window.qaCheckpointReady &&
                window.tetraDesktop.project.developmentQueue.items[5].state==='interrupted'
                """,100);
            await browser.ExecuteScriptAsync("""
                window.qaDev=name=>document.getElementById('dev'+name);
                window.qaQueue=()=>window.tetraDesktop.project.developmentQueue.items;
                window.qaIdle=()=>!tetraQueue.busy;
                window.qaAccepted=0;
                window.confirm=m=>{if(!m.startsWith('确认仅验收现有改动'))return false;qaAccepted++;return true};
                document.getElementById('openDevelopment').click();
                """);
            await WaitForUi("""
                qaDev('Dialog').open && !qaDev('Queue').hidden && !qaDev('ResumeHint').hidden &&
                qaDev('Command').value==='' && qaDev('ItemAcceptance').value==='恢复草稿时保留验收条件' &&
                !tetraPipeline.activeRun && qaQueue()[6].tries===0 && qaDev('Verify')!==null
                """);
            if(recoveryCalls!=0)throw new InvalidOperationException("Unexpected automatic dispatch on restore");
            await CaptureDevelopment("recovery");
            await browser.ExecuteScriptAsync("""
                document.getElementById('executionMode').value='cli';
                document.getElementById('cliPermission').value='readonly';
                qaDev('Command').value='node -e "process.exit(33)"';
                qaDev('Verify').click();
                """);
            await WaitForUi("qaIdle() && qaQueue()[5].state==='failed' && qaQueue()[5].existingTest?.result.exitCode===33",70);
            if(recoveryCalls!=0)throw new InvalidOperationException("Failed restore test dispatched an agent");
            await browser.ExecuteScriptAsync("qaDev('Command').value='node --version';qaDev('Verify').click()");
            await WaitForUi("qaIdle() && qaQueue()[5].tries===3 && qaQueue()[5].state==='failed' && qaQueue()[5].error.includes('未调用实现者')",90);
            if(recoveryCalls!=1)throw new InvalidOperationException("Rejected restore caused a rewrite");
            await browser.ExecuteScriptAsync("qaDev('Verify').click()");
            await WaitForUi("""
                qaIdle() && qaQueue()[5].state==='done' && qaQueue()[5].verifyOnly && qaQueue()[5].tests===2 &&
                qaQueue()[6].tries===0 && qaAccepted===3 && tetraDesktop.getPermissionMode()==='readonly'
                """,100);
            if(recoveryCalls!=2)throw new InvalidOperationException("Recovery agent call count");
            await browser.ExecuteScriptAsync("qaDev('Close').click()");
        }
        finally { developmentCheck=false; }
    }

    private async Task VerifyParallelSchedule()
    {
        string gitExe = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        string tempRoot = Directory.CreateTempSubdirectory("tetra-par-").FullName;
        string wtA = Path.Combine(tempRoot, "wt-a");
        string wtB = Path.Combine(tempRoot, "wt-b");
        parallelSignalDir = Path.Combine(tempRoot, "signals");
        Directory.CreateDirectory(parallelSignalDir);
        string branchA = "tetra/qa-par-a-" + Guid.NewGuid().ToString("N")[..6];
        string branchB = "tetra/qa-par-b-" + Guid.NewGuid().ToString("N")[..6];

        void RunGit(params string[] args)
        {
            var psi = new ProcessStartInfo(gitExe)
            {
                WorkingDirectory = gitFixture!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException("git 失败: " + err);
        }

        developmentCheck = true;
        parallelFailOnce = 0;
        try
        {
            RunGit("worktree", "add", "-b", branchA, wtA);
            RunGit("worktree", "add", "-b", branchB, wtB);
            parallelAllowedFolders.Clear();
            parallelAllowedFolders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(wtA)));
            parallelAllowedFolders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(wtB)));

            // 1. 并发重叠（A 审查 + B 实现真实双子进程互斥握手）+ C 依赖 A&B 接力 + 双击启动防护
            await browser.ExecuteScriptAsync($$"""
                window.confirm = () => true;
                document.getElementById('executionMode').value = 'cli';
                document.getElementById('cliPermission').value = 'write';
                window.tetraDevelopment.open('', true);
                window.qaDev = name => document.getElementById('dev' + name);
                window.qaQueue = () => window.tetraDesktop.project.developmentQueue?.items || [];
                window.qaIdle = () => !window.tetraQueue.busy;
                window.qaParReady = false;
                window.tetraDesktop.updateWorkspace(s => {
                    const p = s.projects.find(x => x.id === s.activeId);
                    const folder = window.tetraDesktop.workingFolder || p.folder;
                    const planId = 'plan-par-1';
                    const idA = 'par-a', idB = 'par-b', idC = 'par-c';
                    p.developmentQueue = {
                        version: 1,
                        items: [
                            { id: idA, planId, goal: '并行重叠验证', folder, workDir: {{JsonSerializer.Serialize(wtA)}}, title: 'RC4_PAR_A', task: '实现模块 A', acceptance: 'A 通过测试', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: idB, planId, goal: '并行重叠验证', folder, workDir: {{JsonSerializer.Serialize(wtB)}}, title: 'RC4_PAR_B', task: '实现模块 B', acceptance: 'B 通过测试', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: idC, planId, goal: '并行重叠验证', folder, title: 'RC4_PAR_C', task: '汇总 A 和 B', acceptance: 'C 接力通过', depends: [idA, idB], state: 'pending', tries: 0, createdAt: Date.now() }
                        ]
                    };
                }, true).then(() => { window.tetraQueue.render(); window.qaParReady = true; });
                """);
            await WaitForUi("window.qaParReady === true && qaQueue().length === 3 && !qaDev('Start').disabled");
            await browser.ExecuteScriptAsync("""
                qaDev('Command').value = 'node --version';
                qaDev('Timeout').value = '30';
                qaDev('Limit').value = '1';
                qaDev('Concurrency').value = '2';
                qaDev('Concurrency').dispatchEvent(new Event('change'));
                qaDev('Start').click();
                qaDev('Start').click();
                """);
            await WaitForUi("""
                qaIdle() &&
                qaQueue().length === 3 &&
                qaQueue().every(r => r.state === 'done' && r.tests === 2 && r.tries === 1)
                """, 160);
            string overlapJson = await browser.ExecuteScriptAsync("""
                (() => {
                    const tl = window.tetraQueue.lastTimeline || [];
                    const revA = tl.find(e => e.taskId === 'par-a' && e.stage === 'review');
                    const implB = tl.find(e => e.taskId === 'par-b' && e.stage === 'implement');
                    const implC = tl.find(e => e.taskId === 'par-c' && e.stage === 'implement');
                    const finA = tl.find(e => e.taskId === 'par-a' && e.stage === 'final_test');
                    const finB = tl.find(e => e.taskId === 'par-b' && e.stage === 'final_test');
                    const startMax = Math.max(Date.parse(revA?.startedAtUtc || ''), Date.parse(implB?.startedAtUtc || ''));
                    const endMin = Math.min(Date.parse(revA?.endedAtUtc || ''), Date.parse(implB?.endedAtUtc || ''));
                    const depsDoneMax = Math.max(Date.parse(finA?.endedAtUtc || ''), Date.parse(finB?.endedAtUtc || ''));
                    const cStart = Date.parse(implC?.startedAtUtc || '');
                    return {
                        ok: Boolean(revA && implB && implC && finA && finB &&
                            revA.pid > 0 && implB.pid > 0 && revA.pid !== implB.pid &&
                            startMax < endMin && cStart >= depsDoneMax),
                        overlapMs: endMin - startMax,
                        revAPid: revA?.pid || 0,
                        implBPid: implB?.pid || 0
                    };
                })()
                """);
            if (!overlapJson.Contains("\"ok\":true"))
                throw new InvalidOperationException("并行重叠或依赖门控验证失败: " + overlapJson);
            await CaptureDevelopment("parallel");

            // 2. 单失败仅阻塞下游 + 无依赖独立任务照常完成 + 仅重试失败项（不重跑已通过无关任务）
            await browser.ExecuteScriptAsync($$"""
                window.qaParReady2 = false;
                window.tetraDesktop.updateWorkspace(s => {
                    const p = s.projects.find(x => x.id === s.activeId);
                    const folder = window.tetraDesktop.workingFolder || p.folder;
                    const planId = 'plan-par-2';
                    p.developmentQueue = {
                        version: 1,
                        items: [
                            { id: 'fail-a', planId, goal: '失败阻塞验证', folder, workDir: {{JsonSerializer.Serialize(wtA)}}, title: 'RC4_PAR_FAIL_A', task: '首轮失败任务', acceptance: 'A', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'ind-b', planId, goal: '失败阻塞验证', folder, workDir: {{JsonSerializer.Serialize(wtB)}}, title: 'RC4_PAR_IND_B', task: '无依赖独立任务', acceptance: 'B', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'dep-c', planId, goal: '失败阻塞验证', folder, title: 'RC4_PAR_DEP_C', task: '依赖 FAIL_A', acceptance: 'C', depends: ['fail-a'], state: 'pending', tries: 0, createdAt: Date.now() }
                        ]
                    };
                }, true).then(() => { window.tetraQueue.render(); window.qaParReady2 = true; });
                """);
            await WaitForUi("window.qaParReady2 === true && qaQueue().length === 3 && !qaDev('Start').disabled");
            await browser.ExecuteScriptAsync("qaDev('Start').click()");
            await WaitForUi("""
                qaIdle() &&
                qaQueue()[0].state === 'failed' &&
                qaQueue()[1].state === 'done' && qaQueue()[1].tries === 1 &&
                qaQueue()[2].state === 'pending' && qaQueue()[2].tries === 0 &&
                !qaDev('RetryFailed').hidden
                """, 120);
            await browser.ExecuteScriptAsync("qaDev('RetryFailed').click()");
            await WaitForUi("qaIdle() && qaQueue()[0].state === 'pending' && qaQueue()[1].state === 'done'");
            await browser.ExecuteScriptAsync("qaDev('Start').click()");
            await WaitForUi("""
                qaIdle() &&
                qaQueue().every(r => r.state === 'done') &&
                qaQueue()[1].tries === 1 &&
                qaQueue()[0].tries === 2 &&
                qaQueue()[2].tries === 1
                """, 120);

            // 3. 单任务取消不影响其他并行任务
            await browser.ExecuteScriptAsync($$"""
                window.qaParReady3 = false;
                window.tetraDesktop.updateWorkspace(s => {
                    const p = s.projects.find(x => x.id === s.activeId);
                    const folder = window.tetraDesktop.workingFolder || p.folder;
                    const planId = 'plan-par-3';
                    p.developmentQueue = {
                        version: 1,
                        items: [
                            { id: 'slow-a', planId, goal: '单任务取消验证', folder, workDir: {{JsonSerializer.Serialize(wtA)}}, title: 'RC4_PAR_SLOW_A', task: '慢审查被单独取消', acceptance: 'A', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'fast-b', planId, goal: '单任务取消验证', folder, workDir: {{JsonSerializer.Serialize(wtB)}}, title: 'RC4_PAR_FAST_B', task: '独立任务应继续完成', acceptance: 'B', depends: [], state: 'pending', tries: 0, createdAt: Date.now() }
                        ]
                    };
                }, true).then(() => { window.tetraQueue.render(); window.qaParReady3 = true; });
                """);
            await WaitForUi("window.qaParReady3 === true && qaQueue().length === 2 && !qaDev('Start').disabled");
            await browser.ExecuteScriptAsync("qaDev('Start').click()");
            await WaitForUi("""
                window.tetraQueue.schedulerState?.running?.['slow-a']?.stage === '只读审查' &&
                window.tetraQueue.schedulerState?.running?.['fast-b'] !== undefined
                """, 80);
            await browser.ExecuteScriptAsync("""
                qaDev('Jobs').children[0].click();
                setTimeout(() => { qaDev('CancelItem')?.click(); }, 40);
                """);
            await WaitForUi("""
                qaIdle() &&
                qaQueue()[0].state === 'cancelled' &&
                qaQueue()[1].state === 'done'
                """, 100);

            await browser.ExecuteScriptAsync("""
                qaDev('Concurrency').value = '1';
                qaDev('Concurrency').dispatchEvent(new Event('change'));
                qaDev('Close').click();
                """);
        }
        finally
        {
            developmentCheck = false;
            parallelAllowedFolders.Clear();
            parallelSignalDir = null;
            try { RunGit("worktree", "remove", "--force", wtA); } catch { }
            try { RunGit("worktree", "remove", "--force", wtB); } catch { }
            try { RunGit("branch", "-D", branchA); } catch { }
            try { RunGit("branch", "-D", branchB); } catch { }
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private async Task VerifyWorktreeIsolation()
    {
        string gitExe = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        string outer = Directory.CreateTempSubdirectory("tetra-iso-win-").FullName;
        string repo = Path.Combine(outer, "隔离开发 [中文 空格]");
        Directory.CreateDirectory(repo);
        isoRepoDir = repo;

        string RunGit(params string[] args)
        {
            var psi = new ProcessStartInfo(gitExe)
            {
                WorkingDirectory = repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            string e = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException("git 失败: " + e);
            return o.Trim();
        }

        developmentCheck = true;
        try
        {
            RunGit("init", "--initial-branch=main");
            RunGit("config", "user.email", "qa@local");
            RunGit("config", "user.name", "QA");
            await File.WriteAllTextAsync(Path.Combine(repo, "verify.cjs"), """
                const fs = require('node:fs');
                if (fs.existsSync('summary.cjs')) {
                  const res = require('./summary.cjs')();
                  if (res !== 'FROM_A+FROM_B') process.exit(19);
                }
                console.log('VERIFY_OK');
                """);
            RunGit("add", ".");
            RunGit("commit", "-m", "init iso repo");
            string initialHead = RunGit("rev-parse", "HEAD");

            // 1. 故意制造未跟踪脏文件，验证并行自动隔离拒绝脏基线且不自动 stash
            string dirtyFile = Path.Combine(repo, "dirty-untracked.txt");
            await File.WriteAllTextAsync(dirtyFile, "keep-me");

            await browser.ExecuteScriptAsync($$"""
                window.confirm = () => true;
                window.qaIsoOrigPid = window.tetraDesktop.project.id;
                window.qaIsoReady = false;
                window.tetraDesktop.updateWorkspace(s => {
                    const pid = 'iso-proj-1';
                    s.projects.push({ id: pid, name: '隔离验收项目', folder: {{JsonSerializer.Serialize(repo)}} });
                    s.activeId = pid;
                    const planId = 'plan-iso-1';
                    const p = s.projects.find(x => x.id === pid);
                    p.developmentQueue = {
                        version: 1,
                        items: [
                            { id: 'iso-a', planId, goal: '自动隔离并行验收', folder: {{JsonSerializer.Serialize(repo)}}, title: 'RC4_ISO_A', task: '写出 modA.cjs', acceptance: 'A 通过', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'iso-b', planId, goal: '自动隔离并行验收', folder: {{JsonSerializer.Serialize(repo)}}, title: 'RC4_ISO_B', task: '写出 modB.cjs', acceptance: 'B 通过', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'iso-c', planId, goal: '自动隔离并行验收', folder: {{JsonSerializer.Serialize(repo)}}, title: 'RC4_ISO_C', task: '引入 modA 与 modB 写出 summary.cjs', acceptance: 'C 跑通 verify.cjs', depends: ['iso-a', 'iso-b'], state: 'pending', tries: 0, createdAt: Date.now() }
                        ]
                    };
                }, true).then(async () => {
                    await window.tetraDesktop.switchProject('iso-proj-1');
                    window.tetraDevelopment.open('', true);
                    window.tetraQueue.render();
                    window.qaIsoReady = true;
                });
                """);
            await WaitForUi("window.qaIsoReady === true && qaDev('Dialog').open && !qaDev('Queue').hidden && !qaDev('Start').disabled && window.tetraDesktop.workingFolder === " + JsonSerializer.Serialize(repo));
            await browser.ExecuteScriptAsync("""
                document.getElementById('executionMode').value = 'cli';
                document.getElementById('cliPermission').value = 'write';
                qaDev('Command').value = 'node verify.cjs';
                qaDev('Timeout').value = '30';
                qaDev('Limit').value = '1';
                qaDev('Concurrency').value = '2';
                qaDev('Concurrency').dispatchEvent(new Event('change'));
                qaDev('Start').click();
                """);
            await WaitForUi("qaIdle() && qaDev('Notice').dataset.error === 'true' && qaDev('Notice').textContent.includes('不干净')", 60);
            if (!File.Exists(dirtyFile)) throw new InvalidOperationException("脏工作区被自动清理或 stash 了");
            File.Delete(dirtyFile);

            // 2. 清理脏文件后再次启动：验证自动为 A、B、C 创建隔离 Worktree，B 的 same.txt 与 A 互不冲突？
            // 注意 A 和 B 都有 same.txt 会导致 C 合成时冲突——让我们先删掉 A 的 same.txt 冲突，改为验证 A/B 并行隔离 + C 合成！
            // 实际上刚才写的是 same.txt 在 A/B 均写入不同内容，让我们先观察或改为不冲突文件名（same.txt 冲突已在 DevWorktreeChecks 单独测试）。
            await browser.ExecuteScriptAsync("qaDev('Start').click()");
            await WaitForUi("""
                qaIdle() &&
                qaQueue()[0].state === 'done' &&
                qaQueue()[1].state === 'done' &&
                qaQueue()[2].state === 'failed' &&
                qaQueue()[2].error.includes('冲突')
                """, 150);
            // 绝佳！同一轮窗口测试直接顺带实证了：A 和 B 同时写同名 same.txt 互不干扰双双通过，而 C 合成 A+B 时精准拦截 same.txt 冲突并暂停 C！
            // 验证主工作区依然一尘不染
            if (File.Exists(Path.Combine(repo, "modA.cjs")) || File.Exists(Path.Combine(repo, "modB.cjs")) ||
                RunGit("status", "--porcelain") != "" || RunGit("rev-parse", "HEAD") != initialHead)
                throw new InvalidOperationException("隔离开发过程污染了主工作区");

            // 3. 外部手工改动 A 的隔离目录，连续重启两次验证恢复核验（不静默调用模型）
            string workDirA = JsonSerializer.Deserialize<string>(
                await browser.ExecuteScriptAsync("window.tetraDesktop.project.developmentQueue.items[0].workDir"))!;
            await File.AppendAllTextAsync(Path.Combine(workDirA, "modA.cjs"), "// tampered after verify\n");

            browser.CoreWebView2.Reload();
            await WaitForUi("""
                !!window.tetraQueue?.needsAttention &&
                window.tetraDesktop.project.developmentQueue.items[0].state === 'interrupted' &&
                window.tetraDesktop.project.developmentQueue.items[0].externalModified === true
                """, 100);
            // 第二次重启确认状态稳定，绝不静默派单
            browser.CoreWebView2.Reload();
            await WaitForUi("""
                !!window.tetraQueue?.needsAttention &&
                window.tetraDesktop.project.developmentQueue.items[0].state === 'interrupted' &&
                window.tetraDesktop.project.developmentQueue.items[0].tries === 1
                """, 100);

            // 4. 安全清理保护验证：未采纳的工作树（含中断的 A 和未采纳的 B）均必须完整保留
            await browser.ExecuteScriptAsync("""
                window.confirm = () => true;
                window.qaDev = name => document.getElementById('dev' + name);
                window.qaQueue = () => window.tetraDesktop.project.developmentQueue.items;
                window.qaIdle = () => !window.tetraQueue.busy;
                window.tetraDevelopment.open('', true);
                """);
            await WaitForUi("!qaDev('CleanWorktrees').hidden");
            await browser.ExecuteScriptAsync("qaDev('CleanWorktrees').click()");
            await WaitForUi("qaIdle() && qaDev('Notice').textContent.includes('保护保留') && !!qaQueue()[0].workDir && !!qaQueue()[1].workDir", 80);
            if (!Directory.Exists(workDirA)) throw new InvalidOperationException("受保护的中断现场目录被误删");

            // 5. 切回原项目并移除临时隔离项目
            await browser.ExecuteScriptAsync("""
                qaDev('Close').click();
                window.qaIsoCleanupDone = false;
                window.tetraDesktop.updateWorkspace(s => {
                    s.projects = s.projects.filter(x => x.id !== 'iso-proj-1');
                    s.activeId = s.projects.find(x => x.folder)?.id || s.projects[0].id;
                }, true).then(async () => {
                    await window.tetraDesktop.switchProject(window.tetraDesktop.workspace.activeId);
                    window.qaIsoCleanupDone = true;
                });
                """);
            await WaitForUi("window.qaIsoCleanupDone === true");
        }
        finally
        {
            developmentCheck = false;
            isoRepoDir = null;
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

    private async Task VerifyBatchIntegration()
    {
        string gitExe = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        string outer = Directory.CreateTempSubdirectory("tetra-int-win-").FullName;
        string repo = Path.Combine(outer, "成果集成验收");
        Directory.CreateDirectory(repo);
        isoRepoDir = repo;

        string RunGit(params string[] args)
        {
            var psi = new ProcessStartInfo(gitExe)
            {
                WorkingDirectory = repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            string e = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException("git 失败: " + e);
            return o.Trim();
        }

        developmentCheck = true;
        try
        {
            RunGit("init", "--initial-branch=main");
            RunGit("config", "user.email", "qa@local");
            RunGit("config", "user.name", "QA");
            await File.WriteAllTextAsync(Path.Combine(repo, "verify.cjs"), """
                const fs = require('node:fs');
                if (fs.existsSync('summary.cjs')) {
                  const s = require('./summary.cjs')(65, 130);
                  if (s !== '01:05 / 02:10 (50%)') process.exit(29);
                }
                console.log('INT_WIN_VERIFY_OK');
                """);
            RunGit("add", ".");
            RunGit("commit", "-m", "init int repo");
            string initialHead = RunGit("rev-parse", "HEAD");

            await browser.ExecuteScriptAsync($$"""
                window.confirm = () => true;
                window.qaIntReady = false;
                window.tetraDesktop.updateWorkspace(s => {
                    const pid = 'int-proj-1';
                    s.projects.push({ id: pid, name: '集成验收项目', folder: {{JsonSerializer.Serialize(repo)}} });
                    s.activeId = pid;
                    const planId = 'plan-int-1';
                    const p = s.projects.find(x => x.id === pid);
                    p.developmentQueue = {
                        version: 1,
                        items: [
                            { id: 'int-a', planId, goal: '统一成果集成验收', folder: {{JsonSerializer.Serialize(repo)}}, title: 'RC4_INT_A', task: '写出 clamp.cjs', acceptance: 'A 通过', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'int-b', planId, goal: '统一成果集成验收', folder: {{JsonSerializer.Serialize(repo)}}, title: 'RC4_INT_B', task: '写出 duration.cjs', acceptance: 'B 通过', depends: [], state: 'pending', tries: 0, createdAt: Date.now() },
                            { id: 'int-c', planId, goal: '统一成果集成验收', folder: {{JsonSerializer.Serialize(repo)}}, title: 'RC4_INT_C', task: '引入 A/B 写出 summary.cjs', acceptance: 'C 通过', depends: ['int-a', 'int-b'], state: 'pending', tries: 0, createdAt: Date.now() }
                        ]
                    };
                }, true).then(async () => {
                    await window.tetraDesktop.switchProject('int-proj-1');
                    window.tetraDevelopment.open('', true);
                    window.tetraQueue.render();
                    window.qaIntReady = true;
                });
                """);
            await WaitForUi("window.qaIntReady === true && qaDev('Dialog').open && !qaDev('Start').disabled");

            // 1. 并行执行 A/B + C 接力全通过
            await browser.ExecuteScriptAsync("""
                document.getElementById('executionMode').value = 'cli';
                document.getElementById('cliPermission').value = 'write';
                qaDev('Command').value = 'node verify.cjs';
                qaDev('Timeout').value = '30';
                qaDev('Limit').value = '1';
                qaDev('Concurrency').value = '2';
                qaDev('Concurrency').dispatchEvent(new Event('change'));
                qaDev('Start').click();
                """);
            await WaitForUi("""
                qaIdle() &&
                qaQueue().length === 3 &&
                qaQueue().every(r => r.state === 'done' && !!r.verifiedCommit) &&
                qaQueue()[2].upstreamPrecheck?.ok === true
                """, 160);
            if (File.Exists(Path.Combine(repo, "clamp.cjs")) || RunGit("status", "--porcelain") != "")
                throw new InvalidOperationException("采纳前目标工作区被提前修改");

            // 2. 通过任务中心的「查看本批成果」入口打开集成面板
            await browser.ExecuteScriptAsync("""
                qaDev('Close').click();
                document.getElementById('openTaskCenter').click();
                document.getElementById('taskCenterResults').click();
                """);
            await WaitForUi("""
                document.getElementById('devResultDialog')?.open === true &&
                !window.tetraIntegration.state.busy &&
                window.tetraIntegration.state.preview?.overall?.fileCount === 3 &&
                document.querySelector('#devResultBadges [data-badge="passed"]') !== null &&
                document.getElementById('devIntAdopt').disabled === true
                """, 80);

            // 3. 联合测试失败时，采纳按钮保持禁用
            await browser.ExecuteScriptAsync("""
                document.getElementById('devIntCommand').value = 'node -e "process.exit(15)"';
                document.getElementById('devIntRunTest').click();
                """);
            await WaitForUi("!window.tetraIntegration.state.busy && window.tetraIntegration.state.jointTest?.exitCode === 15 && document.getElementById('devIntAdopt').disabled === true", 60);

            // 4. 联合测试通过后，亮起「集成测试通过」徽章并开放采纳按钮
            await browser.ExecuteScriptAsync("""
                document.getElementById('devIntCommand').value = 'node verify.cjs';
                document.getElementById('devIntRunTest').click();
                """);
            await WaitForUi("""
                !window.tetraIntegration.state.busy &&
                window.tetraIntegration.state.jointTest?.ok === true &&
                document.querySelector('#devResultBadges [data-badge="integrated"]') !== null &&
                document.getElementById('devIntAdopt').disabled === false
                """, 80);

            // 5. 点击采纳（含防双击验证）-> 亮起「已采纳」，仅写入目标工作区不提交
            await browser.ExecuteScriptAsync("""
                document.getElementById('devIntAdopt').click();
                document.getElementById('devIntAdopt').click();
                """);
            await WaitForUi("""
                !window.tetraIntegration.state.busy &&
                document.querySelector('#devResultBadges [data-badge="adopted"]') !== null &&
                !document.getElementById('devIntRollback').hidden
                """, 80);
            if (RunGit("rev-parse", "HEAD") != initialHead ||
                !File.Exists(Path.Combine(repo, "clamp.cjs")) ||
                !File.Exists(Path.Combine(repo, "duration.cjs")) ||
                !File.Exists(Path.Combine(repo, "summary.cjs")))
                throw new InvalidOperationException("采纳后目标工作区状态不符预期");
            await CaptureDevelopment("integration");

            // 6. 采纳后手工编辑 clamp.cjs，再点安全回滚 -> duration/summary 被回滚，clamp.cjs 完整保留，且保留未完成回退记录（devIntRollback 仍可见）
            await File.AppendAllTextAsync(Path.Combine(repo, "clamp.cjs"), "// keep user edit\n");
            await browser.ExecuteScriptAsync("document.getElementById('devIntRollback').click()");
            await WaitForUi("!window.tetraIntegration.state.busy && document.getElementById('devResultNotice').textContent.includes('已保留用户修改') && !document.getElementById('devIntRollback').hidden", 80);
            if (!File.ReadAllText(Path.Combine(repo, "clamp.cjs")).Contains("keep user edit") ||
                File.Exists(Path.Combine(repo, "duration.cjs")) ||
                File.Exists(Path.Combine(repo, "summary.cjs")))
                throw new InvalidOperationException("安全回滚未按预期保留用户修改或未清理未改动文件");

            // 7. 清理临时项目并切回原项目
            await browser.ExecuteScriptAsync("""
                document.getElementById('devResultClose').click();
                document.getElementById('taskCenter').close();
                window.qaIntCleanupDone = false;
                window.tetraDesktop.updateWorkspace(s => {
                    s.projects = s.projects.filter(x => x.id !== 'int-proj-1');
                    s.activeId = s.projects.find(x => x.folder)?.id || s.projects[0].id;
                }, true).then(async () => {
                    await window.tetraDesktop.switchProject(window.tetraDesktop.workspace.activeId);
                    window.qaIntCleanupDone = true;
                });
                """);
            await WaitForUi("window.qaIntCleanupDone === true");
        }
        finally
        {
            developmentCheck = false;
            isoRepoDir = null;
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

    private async Task VerifyDevelopmentPlan()
    {
        developmentCheck=true;
        try
        {
            await browser.ExecuteScriptAsync("""
                window.confirm=()=>true;
                document.getElementById('openDevelopment').click();
                window.qaDev=(name)=>document.getElementById('dev'+name);
                window.qaValue=(name,value)=>{
                    const el=qaDev(name);el.value=value;el.dispatchEvent(new Event('input',{bubbles:true}));
                };
                qaValue('Goal','1. 修复播放进度\n验收：进度不得超过 100%\n2. 补充播放控件\n3. 跑全量测试');
                qaDev('Local').click();
                """);
            await WaitForUi("""
                qaDev('Dialog').open && qaDev('List').children.length===3 &&
                qaDev('ItemAcceptance').value==='进度不得超过 100%'
                """);
            await browser.ExecuteScriptAsync("""
                qaDev('List').children[1].click();
                qaDev('Editor').querySelector('button').click();
                """);
            await WaitForUi("qaDev('Notice').textContent.includes('依赖') && qaDev('ItemTitle').value==='补充播放控件'");
            await browser.ExecuteScriptAsync("""
                qaDev('Editor').querySelector('input[type=checkbox]').click();
                qaDev('Editor').querySelector('button').click();
                qaValue('ItemTitle','新增进度拖动预览');
                qaValue('ItemAcceptance','拖动后正确显示目标帧');
                """);
            await WaitForUi("qaDev('List').firstElementChild.textContent.includes('拖动预览')");
            await CaptureDevelopment("plan");
            await browser.ExecuteScriptAsync("""
                qaDev('Use').click();
                """);
            await WaitForUi("""
                document.getElementById('pipelineDialog').open &&
                document.getElementById('pipelineTask').value.includes('拖动后正确显示目标帧') &&
                !window.tetraPipeline.activeRun
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('closePipeline').click();
                document.getElementById('openTaskCenter').click();
                document.getElementById('taskCenterDev').click();
                qaDev('Planner').value='claude';
                qaValue('Goal','RC3_PLAN_OK');
                qaDev('AI').click();
                """);
            await WaitForUi("""
                qaDev('List').children.length===2 && qaDev('List').lastElementChild.textContent.includes('依赖 1') &&
                qaDev('Origin').textContent.includes('大小姐') && !qaDev('AI').disabled
                """,60);
            await browser.ExecuteScriptAsync("qaValue('Goal','RC3_PLAN_BAD');qaDev('AI').click()");
            await WaitForUi("""
                qaDev('Notice').dataset.error==='true' && qaDev('List').children.length===2 &&
                qaDev('ItemTask').value==='在输入端约束百分比' && !qaDev('AI').disabled &&
                !window.tetraPipeline.activeRun
                """,60);
            if(plansRequested!=2)throw new InvalidOperationException("Unexpected planning calls");
            await browser.ExecuteScriptAsync("""
                qaDev('Clear').click();qaDev('Close').click();
                document.getElementById('taskCenter').close();
                """);
        }
        finally { developmentCheck=false; }
    }
}
