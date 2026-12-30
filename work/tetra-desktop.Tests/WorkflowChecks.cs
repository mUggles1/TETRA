using System.Text.Json;
using System.Diagnostics;

internal static class WorkflowChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Independent()
    {
        var root=Directory.CreateTempSubdirectory("tetra-runner-").FullName;
        var bridge=new WorkflowTestBridge();
        try
        {
            var workspace=JsonSerializer.Serialize(new{projects=new[]{new{id="r",folder=root}}});
            TestPermit Prepare() => bridge.PrepareAsync(JsonSerializer.SerializeToElement(new{
                projectId="r", folder=root, command="node runner.cjs", timeoutSeconds=10}),workspace).GetAwaiter().GetResult();
            string js=Path.Combine(root,"runner.cjs");
            var permit=Prepare();
            var other=Prepare();
            Require(permit.Ok && other.Ok,"测试授权失败");
            var request=JsonSerializer.SerializeToElement(new{ticket=permit.Ticket});
            File.WriteAllText(js,"""
                console.log('START-OUT\nAPI_KEY=test_only_123\n'+'🌍'.repeat(150000)+'\nEND-OUT');
                console.error('START-ERR\n'+'例'.repeat(140000)+'\nauthorization: hidden_qa_value\nEND-ERR');
                process.exitCode=12;
                """);
            var longOutput=bridge.RunAsync(request).GetAwaiter().GetResult();
            string log=longOutput.Output;
            Require(longOutput.Truncated && longOutput.ExitCode==12 && log.Length<=6000 &&
                new[]{"START-OUT","END-OUT","START-ERR","END-ERR"}.All(log.Contains),
                "大日志未保留标准输出和错误流的开头及末尾");
            Require(!log.Contains("test_only_123") && !log.Contains("hidden_qa_value") &&
                !log.Contains('\uFFFD') && new System.Text.UTF8Encoding(false,true).GetByteCount(log)>0,
                "未隐去敏感值或截断了字符");
            File.WriteAllText(js,"""
                const child=require('node:child_process').spawn(process.execPath,['-e','setTimeout(()=>{},30000)']);
                require('node:fs').writeFileSync('child.pid',String(child.pid));
                """);
            var running=bridge.RunAsync(request);
            string pidFile=Path.Combine(root,"child.pid");
            Require(SpinWait.SpinUntil(()=>File.Exists(pidFile) && new FileInfo(pidFile).Length>0,4000),"子进程未启动");
            using var child=Process.GetProcessById(int.Parse(File.ReadAllText(pidFile)));
            Require(!bridge.RunAsync(JsonSerializer.SerializeToElement(new{ticket=other.Ticket})).Result.Ok,
                "同目录不应并发执行两次");
            bridge.Release(permit.Ticket);
            Require(running.Wait(4000) && running.Result.Cancelled && child.WaitForExit(3000),"取消后子进程仍存活");
            File.WriteAllText(js,"console.log('CAN_REUSE')");
            Require(bridge.RunAsync(JsonSerializer.SerializeToElement(new{ticket=other.Ticket})).Result.Ok,"互斥未释放");
        }
        finally
        {
            bridge.StopAll();
            Directory.Delete(root,true);
        }
    }

    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("tetra-验收-").FullName;
        var bridge = new WorkflowTestBridge();
        try
        {
            var workspace = JsonSerializer.Serialize(new {projects=new[]{new{id="p",folder=root}}});
            TestPermit Grant(string cmd, string? folder=null, int timeout=5) =>
                bridge.PrepareAsync(JsonSerializer.SerializeToElement(new {projectId="p",folder=folder??root,command=cmd,timeoutSeconds=timeout}),workspace).GetAwaiter().GetResult();
            var permit = Grant("node \"实际 测试.cjs\"");
            Require(permit.Ok, permit.Status);
            var request = JsonSerializer.SerializeToElement(new {ticket = permit.Ticket});
            TestOutcome Execute() => bridge.RunAsync(request).GetAwaiter().GetResult();
            Require(!Grant("echo A\r\necho B").Ok && !Grant(" ").Ok && !Grant("node x",timeout:0).Ok &&
                !Grant("node x",Path.GetTempPath()).Ok, "不能接受非法路径、超时或多行命令");
            Require(!bridge.RunAsync(JsonSerializer.SerializeToElement(new{ticket=permit.Ticket,command="echo bypass"})).Result.Ok, "不得用另一条命令替换原命令");
            string js = Path.Combine(root,"实际 测试.cjs");
            File.WriteAllText(js, "console.error('CODE_RED'); console.log('token=qa_test_only');process.exitCode=23");
            var red=Execute();
            Require(!red.Ok && red.Started && red.ExitCode==23 && red.Output.Contains("CODE_RED") && !red.Output.Contains("qa_test_only"),"未拦截失败或未隐去敏感值");
            File.WriteAllText(js,"console.log('绿色'+'🌟'.repeat(4500)+'DONE')");
            var green=Execute();
            Require(green.Ok && green.ExitCode==0 && green.Truncated && green.Output.Contains("绿色") && green.Output.EndsWith("DONE") && green.Output.Length<=6000,"测试输出截取失败");
            File.WriteAllText(js,"setTimeout(()=>console.log('late'),20000)");
            var pending=bridge.RunAsync(request);
            Require(!Execute().Ok && !pending.IsCompleted,"重复测试未拦截");
            Require(bridge.Release(permit.Ticket),"不能取消测试");
            Require(pending.Wait(4000) && pending.Result.Cancelled && !Execute().Ok,"取消后仍在运行或可重复使用授权");
            var slow=Grant("node \"实际 测试.cjs\"");
            request=JsonSerializer.SerializeToElement(new{ticket=slow.Ticket});
            var watch=Stopwatch.StartNew();
            var timed=Execute();
            Require(timed.TimedOut && !timed.Ok && watch.Elapsed.TotalSeconds<10, "超时未停止");
        }
        finally
        {
            bridge.StopAll();
            Directory.Delete(root,true);
        }
    }

    internal static void TaskTicketBindingAndMetadata()
    {
        var root = Directory.CreateTempSubdirectory("tetra-par-test-").FullName;
        var bridge = new WorkflowTestBridge();
        string git = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        string wtA = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-wta");
        string wtB = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-wtb");
        void RunGit(params string[] args)
        {
            var psi = new ProcessStartInfo(git)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException(p.StandardError.ReadToEnd());
        }
        try
        {
            RunGit("init", "--initial-branch=main");
            RunGit("config", "user.email", "qa@local");
            RunGit("config", "user.name", "QA");
            File.WriteAllText(Path.Combine(root, "ping.cjs"), "console.log('PID=' + process.pid);");
            RunGit("add", ".");
            RunGit("commit", "-m", "init");
            RunGit("worktree", "add", "-b", "qa-a", wtA);
            RunGit("worktree", "add", "-b", "qa-b", wtB);

            var workspace = JsonSerializer.Serialize(new { projects = new[] { new { id = "p1", folder = root } } });
            var permitA = bridge.PrepareAsync(JsonSerializer.SerializeToElement(new {
                projectId = "p1", folder = wtA, command = "node ping.cjs", timeoutSeconds = 10, taskId = "task-a", runId = "run-a"
            }), workspace).GetAwaiter().GetResult();
            var permitB = bridge.PrepareAsync(JsonSerializer.SerializeToElement(new {
                projectId = "p1", folder = wtB, command = "node ping.cjs", timeoutSeconds = 10, taskId = "task-b", runId = "run-b"
            }), workspace).GetAwaiter().GetResult();
            Require(permitA.Ok && permitB.Ok, "隔离 Worktree 测试授权失败");

            // 跨任务/跨轮次串用测试票据必须被拒绝
            var mismatchTask = bridge.RunAsync(JsonSerializer.SerializeToElement(new { ticket = permitA.Ticket, taskId = "task-b", runId = "run-a" })).GetAwaiter().GetResult();
            var mismatchRun = bridge.RunAsync(JsonSerializer.SerializeToElement(new { ticket = permitA.Ticket, taskId = "task-a", runId = "run-b" })).GetAwaiter().GetResult();
            Require(!mismatchTask.Ok && !mismatchRun.Ok, "串用 taskId/runId 测试授权未被拦截");

            // 不同隔离目录可同时并发测试，且均返回真实 PID 与 UTC 起止时间
            var tA = bridge.RunAsync(JsonSerializer.SerializeToElement(new { ticket = permitA.Ticket, taskId = "task-a", runId = "run-a" }));
            var tB = bridge.RunAsync(JsonSerializer.SerializeToElement(new { ticket = permitB.Ticket, taskId = "task-b", runId = "run-b" }));
            var results = Task.WhenAll(tA, tB).GetAwaiter().GetResult();
            Require(results[0].Ok && results[1].Ok, "隔离目录并发测试失败");
            Require(results[0].ProcessId > 0 && results[1].ProcessId > 0 && results[0].ProcessId != results[1].ProcessId, "未捕获不同真实进程 PID");
            Require(!string.IsNullOrEmpty(results[0].StartedAtUtc) && !string.IsNullOrEmpty(results[0].EndedAtUtc) &&
                results[0].TaskId == "task-a" && results[1].TaskId == "task-b", "未记录任务与 UTC 时间线元数据");
        }
        finally
        {
            bridge.StopAll();
            try { RunGit("worktree", "remove", "--force", wtA); } catch { }
            try { RunGit("worktree", "remove", "--force", wtB); } catch { }
            try { if (Directory.Exists(wtA)) Directory.Delete(wtA, true); } catch { }
            try { if (Directory.Exists(wtB)) Directory.Delete(wtB, true); } catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
