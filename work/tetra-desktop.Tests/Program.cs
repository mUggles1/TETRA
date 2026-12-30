using System.Diagnostics;

if(args is ["--update-smoke"]){
    var update=await Updates.Latest("0.0.1");
    string file=Path.Combine(Directory.CreateTempSubdirectory("tetra-update-").FullName,update.Asset);
    await Updates.Download(update,file);
    using var zip=System.IO.Compression.ZipFile.OpenRead(file);
    Console.WriteLine($"Verified stable {update.Tag} {zip.Entries.Count} entries");
    return update.Newer&&zip.Entries.Any(e=>e.Name=="TETRA.exe")?0:1;
}
if(args is ["--media",var clip]){
    string folder=Directory.CreateTempSubdirectory("tetra-media-").FullName;
    string scene=Path.Combine(folder,"sample.blend");
    await MediaTools.Run("blender","--background","--factory-startup","--disable-autoexec","--python-exit-code","1",
        "--python-expr","import bpy,sys; bpy.ops.wm.save_as_mainfile(filepath=sys.argv[-1])","--",scene);
    string info=await MediaTools.Describe(scene);
    string video=await MediaTools.Describe(clip);
    string png=Path.Combine(folder,"sample.png");
    await MediaTools.Frame(clip,png,3);
    string image=await MediaTools.Describe(png);
    Console.WriteLine(info+" "+png);
    return info.Contains("objects")&&video.Contains("h264")&&image.Contains("png")&&image.Contains("1920")?0:1;
}

if (args is ["--live-routes"])
{
    var desktop = new DesktopProviderBridge();
    var cli = new CliProviderBridge();
    var routes = desktop.Inspect();
    foreach (var provider in routes)
    {
        var opened = desktop.Open(provider.Id, null);
        Console.WriteLine($"{provider.Id} desktop={opened.Ok} route={provider.Mode}");
    }
    var results = await Task.WhenAll(routes.Where(p => p.Id is "codex" or "claude").Select(async provider => {
        var response = await cli.PingAsync(provider.Id);
        Console.WriteLine($"{provider.Id} CLI={response.Ok} {response.Status} {CliProviderBridge.FailureHint(response.Detail) ?? (response.Ok ? "OK" : response.Detail[..Math.Min(100,response.Detail.Length)])}");
        return response.Ok;
    }));
    return results.All(ok=>ok) && routes.All(r=>r.Found) ? 0 : 1;
}

if (args is ["--live-pair"])
{
    var dir = Directory.CreateTempSubdirectory("tetra-live-").FullName;
    var bridge = new CliProviderBridge();
    async Task<string> Ask(string id, string question)
    {
        var r = await bridge.RunAsync(Guid.NewGuid().ToString("N"), id,
            "No tools. Reply with only the requested value. " + question,
            "readonly", dir, (_, _) => {}, timeoutSeconds: 90);
        Console.WriteLine($"{id} success={r.Ok} {r.Status} {r.DurationMs}ms");
        return r.Ok ? r.Output.Trim() : "";
    }
    var pair = await Task.WhenAll(Ask("codex","Return 17 + 29."), Ask("claude","Return 19 + 22."));
    if (pair[0] != "46" || pair[1] != "41") { return 1; }
    var review = await Ask("claude", $"A gives {pair[0]}. B gives {pair[1]}. Which equals 17+29? Reply A or B.");
    return review == "A" ? 0 : 1;

}

int passed = 0;
int failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

Test("稳定版检查拒绝降级和预发布包",()=>{
    var release=System.Text.Json.JsonSerializer.SerializeToElement(new {tag_name="v1.0.0",prerelease=false,draft=false,
        assets=new[]{new{name="TETRA-Windows-x64-v1.0.0.zip",digest="sha256:"+new string('a',64)}}});
    Assert(Updates.Parse(release,"1.0.0-rc.1").Newer,"RC 应收到稳定版");
    Assert(!Updates.Parse(release,"1.1.0").Newer,"拒绝降级");
    try{Updates.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new{tag_name="v1.1.0",draft=false,prerelease=true}),"1.0.0");throw new Exception("接受了预发布包");}
    catch(InvalidDataException){}
});

Test("DesktopProviderBridge: 草稿 URL 编码与 DSH 剪贴板交接", () =>
{
    var uris = new List<string>();
    var apps = new List<string>();
    var clips = new List<string>();
    var bridge = new DesktopProviderBridge(_ => true, _ => true, uris.Add, apps.Add, clips.Add);
    const string draft = "检查镜头 & A+B 组？";
    string encoded = Uri.EscapeDataString(draft);

    var r1 = bridge.Open("gemini", draft);
    Assert(r1.Ok && r1.Mode == "draft" && uris[^1] == "antigravity://open?prompt=" + encoded, "gemini 路由错误");
    var r2 = bridge.Open("codex", draft);
    Assert(r2.Ok && r2.Mode == "draft" && uris[^1] == "codex://threads/new?prompt=" + encoded, "codex 路由错误");
    var r3 = bridge.Open("claude", draft);
    Assert(r3.Ok && r3.Mode == "draft" && uris[^1] == "claude://code/new?q=" + encoded, "claude 路由错误");
    var r4 = bridge.Open("dsh", draft);
    Assert(r4.Ok && r4.Mode == "clipboard" && uris[^1] == "dsh://open" && clips.Single() == draft, "dsh 剪贴板回退错误");
});

Test("DesktopProviderBridge: 协议缺失回退 AppsFolder 与边界守卫", () =>
{
    var uris = new List<string>();
    var apps = new List<string>();
    var clips = new List<string>();
    var fallback = new DesktopProviderBridge(_ => false, _ => true, uris.Add, apps.Add, clips.Add);
    var reply = fallback.Open("gemini", "任务 A");
    Assert(reply.Ok && reply.Mode == "clipboard" && apps.Single() == "electron.app.Antigravity" && clips.Single() == "任务 A", "AppsFolder 回退错误");

    var openOnly = fallback.Open("claude", "   ");
    Assert(openOnly.Ok && openOnly.Mode == "open" && apps[^1] == "AnthropicPBC.Claude_fnn82j28hfe8t!Claude", "空草稿打开行为错误");

    Assert(!fallback.Open("unknown", "hi").Ok, "未知成员应被拒绝");
    Assert(!fallback.Open("gemini", new string('x', 4001)).Ok, "超过 4000 字应被拒绝");
    Assert(!new DisabledCliBridge().Open("gemini", "hi").Ok, "DisabledCliBridge 应保持禁用");

    var uriBridge = new DesktopProviderBridge(_ => true, _ => true, uris.Add, apps.Add, clips.Add);
    var longReply = uriBridge.Open("gemini", new string('a', 1800));
    Assert(longReply.Ok && longReply.Mode == "clipboard", "超长文本应平滑降级为剪贴板模式");
});

Test("GitProjectBridge.ParseStatus: 解析暂存、未暂存、未跟踪与中文路径", () =>
{
    string raw = "M  src/a.cs\0 M 镜头.md\0MM both/file.txt\0?? 新增 [草稿].txt\0BAD\0";
    var files = GitProjectBridge.ParseStatus(raw);
    Assert(files.Count == 4, $"期望 4 条，实际 {files.Count}");
    Assert(files[0] == new GitProjectBridge.ChangedFile("src/a.cs", 'M', ' '), "第 1 条不匹配");
    Assert(files[1] == new GitProjectBridge.ChangedFile("镜头.md", ' ', 'M'), "第 2 条不匹配");
    Assert(files[2] == new GitProjectBridge.ChangedFile("both/file.txt", 'M', 'M'), "第 3 条不匹配");
    Assert(files[3] == new GitProjectBridge.ChangedFile("新增 [草稿].txt", '?', '?'), "第 4 条不匹配");
});

Test("GitProjectBridge.ParseWorktrees: 主工作区、Detached、locked、prunable、bare", () =>
{
    string raw =
        "worktree C:/repo\0HEAD 111\0branch refs/heads/main\0\0" +
        "worktree C:/repo-wt\0HEAD 222\0detached\0locked reason\0\0" +
        "worktree C:/repo-gone\0HEAD 333\0branch refs/heads/feat\0prunable gitdir file points to non-existent location\0\0";
    var list = GitProjectBridge.ParseWorktrees(raw);
    Assert(list.Count == 3, $"期望 3 个 worktree，实际 {list.Count}");
    Assert(list[0].Primary && list[0].Branch == "main" && !list[0].Locked, "主工作区解析错误");
    Assert(!list[1].Primary && list[1].Branch is null && list[1].Locked, "detached+locked 解析错误");
    Assert(!list[2].Primary && list[2].Branch == "feat" && list[2].Prunable, "prunable 解析错误");
});

Test("GitProjectBridge: BranchName 与相对路径安全校验", () =>
{
    Assert(GitProjectBridge.BranchName("refs/heads/feature/a") == "feature/a", "refs/heads 剥离失败");
    Assert(GitProjectBridge.BranchName("main") == "main", "普通分支名应保留");

    Assert(GitProjectBridge.IsValidRelativePath("dir/镜头.md"), "合法相对路径被误拒");
    Assert(!GitProjectBridge.IsValidRelativePath(""), "空路径应被拒绝");
    Assert(!GitProjectBridge.IsValidRelativePath("../secret.txt"), "路径穿越应被拒绝");
    Assert(!GitProjectBridge.IsValidRelativePath("a/./b"), "点段应被拒绝");
    Assert(!GitProjectBridge.IsValidRelativePath(@"a\b.txt"), "反斜杠应被拒绝");
    Assert(!GitProjectBridge.IsValidRelativePath("C:/Windows/win.ini"), "绝对路径与冒号应被拒绝");
    Assert(!GitProjectBridge.IsValidRelativePath("a//b.txt"), "空路径段应被拒绝");
});

Test("GitProjectBridge.FindGit: 定位本机 git.exe", () =>
{
    string? git = GitProjectBridge.FindGit();
    Assert(git is not null && File.Exists(git), "未能找到本机 git.exe");
});

Test("AppLog: 按天写入日志文件且不抛异常", () =>
{
    string tempDir = Path.Combine(Path.GetTempPath(), "tetra-log-test-" + Guid.NewGuid().ToString("N"));
    Environment.SetEnvironmentVariable("TETRA_LOG_DIR", tempDir);
    try
    {
        AppLog.Info("Test", "unit test log entry");
        AppLog.Error("Test", "sample error", new InvalidOperationException("boom"));
        string logFile = Path.Combine(tempDir, $"tetra-{DateTime.Now:yyyyMMdd}.log");
        Assert(File.Exists(logFile), "日志文件未生成");
        string text = File.ReadAllText(logFile);
        Assert(text.Contains("unit test log entry") && text.Contains("InvalidOperationException: boom"), "日志内容不完整");
    }
    finally
    {
        Environment.SetEnvironmentVariable("TETRA_LOG_DIR", null);
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
});

Test("AppDataStore: workspace.json 原子读写与导出导入校验", () =>
{
    string tempDir = Path.Combine(Path.GetTempPath(), "tetra-store-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new AppDataStore(tempDir);
        Assert(store.LoadWorkspaceJson() is null, "初始应返回 null");

        string sample = """{"projects":[{"id":"p1","name":"测试项目"}],"activeId":"missing","handoffs":[{"id":"h1","projectId":"p1","agent":"codex","task":"任务1"}]}""";
        var saved = store.SaveWorkspaceJson(sample);
        Assert(saved.Ok, "保存有效工作区失败: " + saved.Status);

        string? loaded = store.LoadWorkspaceJson();
        Assert(loaded is not null && loaded.Contains("\"activeId\":\"p1\""), "非法 activeId 应自动归一化为首个项目");

        Assert(store.SaveWorkspaceJson(sample.Replace("任务1", "任务2")).Ok, "第二次保存失败");
        File.WriteAllText(store.WorkspaceFile, "{");
        var reopened = new AppDataStore(tempDir);
        Assert(reopened.LoadWorkspaceJson() == loaded && reopened.UsedBackup, "损坏后无法读取上一有效版本");
        Assert(reopened.SaveWorkspaceJson(sample).Ok, "恢复后无法继续保存");
        File.Delete(store.WorkspaceFile);
        Assert(reopened.LoadWorkspaceJson() == loaded && reopened.UsedBackup, "缺失主文件无法恢复");
        Assert(reopened.SaveWorkspaceJson(sample).Ok, "恢复后无法继续保存");
        string exportFile = Path.Combine(tempDir, "backup.json");
        var exported = store.ExportWorkspaceToFile(loaded!, exportFile);
        Assert(exported.Ok && File.Exists(exportFile), "导出备份失败");

        string nearLimit = loaded!.Replace("任务1", new string('中', (AppDataStore.MaxWorkspaceBytes - System.Text.Encoding.UTF8.GetByteCount(loaded)) / 3));
        Assert(store.SaveWorkspaceJson(nearLimit).Ok, "上限内中文工作区保存失败");
        Assert(store.ExportWorkspaceToFile(nearLimit, exportFile).Ok, "上限内备份导出失败");
        Assert(store.ImportWorkspaceFromFile(exportFile).Ok, "无法恢复临界容量备份");
        File.WriteAllText(exportFile, nearLimit + new string(' ', 1000));
        Assert(store.ImportWorkspaceFromFile(exportFile).Ok, "旧版带缩进备份恢复失败");
        string tooLarge = nearLimit.Replace("测试项目", new string('大', 100));
        Assert(!store.ExportWorkspaceToFile(tooLarge, exportFile).Ok, "超限导出应拒绝");
        Assert(!store.SaveWorkspaceJson(tooLarge).Ok, "超限写入应拒绝");

        string badFile = Path.Combine(tempDir, "bad.json");
        File.WriteAllText(badFile, """{"projects":[],"handoffs":[]}""");
        var badImport = store.ImportWorkspaceFromFile(badFile);
        Assert(!badImport.Ok, "空 projects 的备份应被拒绝");

        string newBackup = Path.Combine(tempDir, "import-v2.json");
        File.WriteAllText(newBackup, """{"projects":[{"id":"p2","name":"新项目"}],"activeId":"p2","handoffs":[]}""");
        var imported = store.ImportWorkspaceFromFile(newBackup);
        Assert(imported.Ok && imported.WorkspaceJson!.Contains("新项目"), "合法备份导入失败");
        Assert(File.Exists(Path.Combine(tempDir, "workspace.pre-import.bak.json")), "导入前应自动留存 pre-import 备份");
    }
    finally
    {
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
});

Test("AppDataStore: WebView2 首次无损复制迁移且保留旧目录", () =>
{
    string tempRoot = Path.Combine(Path.GetTempPath(), "tetra-mig-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        string legacyApp = Path.Combine(tempRoot, "legacy-app");
        string legacyWeb = Path.Combine(legacyApp, "data", "webview", "Default");
        Directory.CreateDirectory(legacyWeb);
        File.WriteAllText(Path.Combine(legacyWeb, "Preferences"), "{\"migrated\":true}");

        var store = new AppDataStore(Path.Combine(tempRoot, "new-data"));
        string resolved = store.PrepareWebViewDirectory(legacyApp);
        Assert(File.Exists(Path.Combine(resolved, "Default", "Preferences")), "迁移后新目录缺少文件");
        Assert(File.Exists(Path.Combine(legacyWeb, "Preferences")), "旧目录原文件应完整保留");
    }
    finally
    {
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
    }
});

Test("AppDataStore: 窗口多屏边界校验与离屏回退", () =>
{
    var minSize = new System.Drawing.Size(760, 570);
    var screens = new[] { new System.Drawing.Rectangle(0, 0, 1920, 1040) };

    Assert(AppDataStore.IsBoundsVisibleOnScreens(new System.Drawing.Rectangle(100, 80, 1490, 890), minSize, screens), "正常窗口应通过");
    Assert(!AppDataStore.IsBoundsVisibleOnScreens(new System.Drawing.Rectangle(100, 80, 500, 400), minSize, screens), "小于最小尺寸应拒绝");
    Assert(!AppDataStore.IsBoundsVisibleOnScreens(new System.Drawing.Rectangle(2500, 100, 1200, 800), minSize, screens), "拔掉副屏后的离屏坐标应拒绝");
    Assert(!AppDataStore.IsBoundsVisibleOnScreens(new System.Drawing.Rectangle(100, -80, 1200, 800), minSize, screens), "标题栏顶出屏幕外应拒绝");
});

Test("CliProviderBridge: 结构化输出、原生会话和连接错误分类", () =>
{
    static (string Text, string? Session) Parse(string raw, bool agy)
    {
        using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw)));
        var output = new System.Text.StringBuilder();
        var reply = CliProviderBridge.ReadProviderOutputAsync(reader, output, agy, _ => { }, () => { }, default).GetAwaiter().GetResult();
        if (!reply.Completed) throw new InvalidOperationException("缺少有效回复");
        return (output.ToString(), reply.SessionId);
    }
    string dsh = """
        {"type":"session","sessionId":"session-test123"}
        {"type":"thinking","text":"ignored"}
        {"type":"text","text":"答"}
        {"type":"final","text":"答复","reason":"stop"}
        """;
    Assert(Parse(dsh, false) == ("答复", "session-test123"), "DSH 结构化回复错误");
    string agy = """{"conversation_id":"conv-12345","status":"SUCCESS","response":"OK"}""";
    Assert(Parse(agy, true) == ("OK", "conv-12345"), "agy 结构化回复错误");
    Assert(CliProviderBridge.FailureHint("User location is not supported")!.Contains("地区"), "未识别地区限制");
    Assert(CliProviderBridge.FailureHint("insufficient_quota")!.Contains("额度"), "未识别额度不足");
    Assert(CliProviderBridge.FailureHint("token has expired")!.Contains("授权"), "未识别授权过期");
    Assert(CliProviderBridge.FailureHint("all_proxy SOCKS no API key for provider route")!.Contains("凭据"), "代理警告遮盖缺少凭据");
    Assert(CliProviderBridge.FailureHint("Please sign in")!.Contains("登录"), "登录状态提示错误");
    Assert(CliProviderBridge.FailureHint("model_not_found")!.Contains("模型"), "模型状态提示错误");
});

Test("CliProviderBridge: 权限参数构造、agy 优先与本机探测", () =>
{
    var agyRead = CliProviderBridge.BuildProviderArgs("gemini", "agy", false);
    Assert(agyRead.Contains("--mode") && agyRead.Contains("plan") && agyRead.Contains("--sandbox"), "agy 只读参数错误");
    var agyWrite = CliProviderBridge.BuildProviderArgs("gemini", "agy", true);
    Assert(agyWrite.Contains("accept-edits"), "agy 写入参数错误");

    var codexRead = CliProviderBridge.BuildProviderArgs("codex", "codex", false);
    Assert(codexRead.Contains("read-only") && codexRead[^1] == "-", "codex 只读参数错误");
    var codexWrite = CliProviderBridge.BuildProviderArgs("codex", "codex", true);
    Assert(codexWrite.Contains("workspace-write"), "codex 写入参数错误");

    var claudeRead = CliProviderBridge.BuildProviderArgs("claude", "claude", false);
    Assert(claudeRead.Contains("plan"), "claude 只读参数错误");
    var claudeWrite = CliProviderBridge.BuildProviderArgs("claude", "claude", true);
    Assert(claudeWrite.Contains("acceptEdits"), "claude 写入参数错误");

    var dshWrite = CliProviderBridge.BuildProviderArgs("dsh", "dsh", true);
    Assert(dshWrite.Contains("workspace-write") && dshWrite[^1] == "-", "dsh 写入参数错误");

    // 自定义模型参数注入与防注入校验
    Assert(CliProviderBridge.IsValidModelName("claude-sonnet-4-6"), "合法模型名被拒");
    Assert(CliProviderBridge.IsValidModelName("gemini-2.5-pro"), "合法模型名被拒");
    Assert(!CliProviderBridge.IsValidModelName("--yolo"), "以横杠开头的参数注入应被拦截");
    Assert(!CliProviderBridge.IsValidModelName("gpt-4; rm -rf"), "含非法字符的模型名应被拦截");

    var codexWithModel = CliProviderBridge.BuildProviderArgs("codex", "codex", false, "o4-mini");
    int modelIdx = codexWithModel.ToList().IndexOf("--model");
    Assert(modelIdx > 0 && codexWithModel[modelIdx + 1] == "o4-mini" && codexWithModel[^1] == "-", "codex 模型参数必须放在末尾 '-' 之前");

    var agyWithModel = CliProviderBridge.BuildProviderArgs("gemini", "agy", false, "gemini-2.5-pro");
    Assert(agyWithModel.Contains("--model") && agyWithModel.Contains("gemini-2.5-pro"), "agy 模型参数注入错误");

    var claudeWithModel = CliProviderBridge.BuildProviderArgs("claude", "claude", false, "opus");
    Assert(claudeWithModel.Contains("--model") && claudeWithModel.Contains("opus"), "claude 模型参数注入错误");

    var dshWithModel = CliProviderBridge.BuildProviderArgs("dsh", "dsh", false, "deepseek-chat");
    Assert(!dshWithModel.Contains("--model"), "dsh headless 不支持 --model，应忽略模型参数");

    // 原生 Session 续聊参数构造与 Codex session id 捕获
    Assert(CliProviderBridge.IsValidSessionId("123e4567-e89b-12d3-a456-426614174000"), "合法 UUID 会话 ID 被拒");
    Assert(!CliProviderBridge.IsValidSessionId("--evil"), "非法会话 ID 注入应被拦截");

    var claudeNew = CliProviderBridge.BuildProviderArgs("claude", "claude", false, null, null, "123e4567-e89b-12d3-a456-426614174000");
    Assert(claudeNew.Contains("--session-id") && claudeNew.Contains("123e4567-e89b-12d3-a456-426614174000"), "claude 首轮 --session-id 参数错误");

    var claudeResume = CliProviderBridge.BuildProviderArgs("claude", "claude", false, "opus", "123e4567-e89b-12d3-a456-426614174000");
    Assert(claudeResume.Contains("--resume") && !claudeResume.Contains("--session-id") && claudeResume.Contains("opus"), "claude --resume 参数错误");

    var codexResume = CliProviderBridge.BuildProviderArgs("codex", "codex", true, "o4-mini", "019a263b-c81d-70c3-b324-20ad3776b277");
    Assert(codexResume.Contains("-s") && codexResume.Contains("workspace-write") && codexResume.Contains("resume") && codexResume[^2] == "019a263b-c81d-70c3-b324-20ad3776b277" && codexResume[^1] == "-", "codex exec resume 参数顺序错误");

    var agyResume = CliProviderBridge.BuildProviderArgs("gemini", "agy", false, null, "conv-abc-12345");
    Assert(agyResume.Contains("--resume") && agyResume.Contains("conv-abc-12345"), "agy --resume 参数错误");

    string? extractedCodexId = CliProviderBridge.ExtractCodexSessionId("OpenAI Codex v0.1\nsession id: 019a263b-c81d-70c3-b324-20ad3776b277\nworkdir: C:\\repo");
    Assert(extractedCodexId == "019a263b-c81d-70c3-b324-20ad3776b277", "codex stderr session id 捕获失败");

    // 确认 agy 优先、未找到时回退 gemini
    var preferAgy = new CliProviderBridge(name => name is "agy" or "gemini" ? @"C:\fake\" + name + ".exe" : null);
    string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    Assert(preferAgy.BuildInvocation("gemini", "write", "", out _) is null, "空目录写入应拒绝");
    Assert(preferAgy.BuildInvocation("gemini", "write", missing, out _) is null, "失效目录写入应拒绝");
    Assert(preferAgy.BuildInvocation("gemini", "readonly", missing, out _) is null, "失效 Worktree 应拒绝");
    Assert(preferAgy.BuildInvocation("gemini", "write", Path.GetTempPath(), out _) is not null, "有效目录应可写");
    var inv1 = preferAgy.BuildInvocation("gemini", "readonly", "", out _);
    Assert(inv1 is not null && inv1.FileName.EndsWith("agy.exe"), "应优先选择 agy.exe");

    var fallbackGemini = new CliProviderBridge(name => name == "gemini" ? @"C:\fake\gemini.exe" : null);
    var inv2 = fallbackGemini.BuildInvocation("gemini", "readonly", "", out _);
    Assert(inv2 is not null && inv2.FileName.EndsWith("gemini.exe"), "agy 缺失时应回退 gemini");

    using var localCli = new CliProviderBridge();
    var list = localCli.Inspect();
    Assert(list.Count == 4, "应返回 4 个 CLI 成员状态");
    var tooLong = localCli.RunAsync("len-test", "codex", new string('a', CliProviderBridge.MaxPromptLength + 1), "readonly", "", (_, _) => { }).GetAwaiter().GetResult();
    Assert(!tooLong.Ok && tooLong.Status.Contains("12000"), "超过 12000 字的 CLI Prompt 应被拒绝");
});

Test("GitProjectBridge: 暂存、取消暂存、本地提交、上游计数与上下文摘要", () =>
{
    var (ahead, behind) = GitProjectBridge.ParseAheadBehind("2\t5\n");
    Assert(ahead == 5 && behind == 2, "ahead/behind 解析错误");

    string repoDir = Path.Combine(Path.GetTempPath(), "tetra-git-stage-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(repoDir);
    try
    {
        string git = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        void RunGit(params string[] args)
        {
            var psi = new ProcessStartInfo(git)
            {
                WorkingDirectory = repoDir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            if (proc.ExitCode != 0) throw new InvalidOperationException(proc.StandardError.ReadToEnd());
        }
        RunGit("init", "--initial-branch=main");
        RunGit("config", "user.email", "test@local");
        RunGit("config", "user.name", "Test");
        File.WriteAllText(Path.Combine(repoDir, "notes.txt"), "hello\n");

        var bridge = new GitProjectBridge();
        string ctx = bridge.BuildProjectContextAsync(repoDir).GetAwaiter().GetResult();
        Assert(ctx.Contains("notes.txt") && ctx.Contains(repoDir), "项目上下文摘要不完整");

        // 无暂存时提交应失败
        using var emptyCommitDoc = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { folder = repoDir, message = "initial" }));
        string emptyRes = System.Text.Json.JsonSerializer.Serialize(
            bridge.Handle("gitCommit", emptyCommitDoc.RootElement).GetAwaiter().GetResult());
        Assert(emptyRes.Contains("\"ok\":false"), "无暂存改动时不应允许提交");

        // 暂存 -> 取消暂存 -> 再暂存 -> 本地提交
        using var stageDoc = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { folder = repoDir, path = "notes.txt" }));
        string stageRes = System.Text.Json.JsonSerializer.Serialize(
            bridge.Handle("gitStage", stageDoc.RootElement).GetAwaiter().GetResult());
        Assert(stageRes.Contains("\"ok\":true"), "gitStage 失败: " + stageRes);

        string unstageRes = System.Text.Json.JsonSerializer.Serialize(
            bridge.Handle("gitUnstage", stageDoc.RootElement).GetAwaiter().GetResult());
        Assert(unstageRes.Contains("\"ok\":true"), "gitUnstage 失败: " + unstageRes);

        string stageRes2 = System.Text.Json.JsonSerializer.Serialize(
            bridge.Handle("gitStage", stageDoc.RootElement).GetAwaiter().GetResult());
        Assert(stageRes2.Contains("\"ok\":true"), "二次 gitStage 失败");

        string commitRes = System.Text.Json.JsonSerializer.Serialize(
            bridge.Handle("gitCommit", emptyCommitDoc.RootElement).GetAwaiter().GetResult());
        Assert(commitRes.Contains("\"ok\":true"), "gitCommit 失败: " + commitRes);

        // 多 Worktree 并行竞技 PrepareArena 测试
        using var arenaDoc = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { folder = repoDir, agents = new[] { "codex", "claude" } }));
        string arenaRes = System.Text.Json.JsonSerializer.Serialize(
            bridge.Handle("gitPrepareArena", arenaDoc.RootElement).GetAwaiter().GetResult());
        Assert(arenaRes.Contains("\"ok\":true") && arenaRes.Contains("tetra/arena-"), "gitPrepareArena 失败: " + arenaRes);
        using var arenaParsed = System.Text.Json.JsonDocument.Parse(arenaRes);
        var slots = arenaParsed.RootElement.GetProperty("slots");
        Assert(slots.GetArrayLength() == 2, "应返回 2 个隔离竞技 Worktree");
        foreach (var slot in slots.EnumerateArray())
        {
            string wtPath = slot.GetProperty("path").GetString()!;
            Assert(Directory.Exists(wtPath), "竞技 Worktree 目录未创建: " + wtPath);
            using var rmDoc = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { folder = repoDir, checkout = wtPath }));
            string rmRes = System.Text.Json.JsonSerializer.Serialize(
                bridge.Handle("gitRemoveWorktree", rmDoc.RootElement).GetAwaiter().GetResult());
            Assert(rmRes.Contains("\"ok\":true"), "清理竞技 Worktree 失败: " + rmRes);
        }
        string arenaDir = Path.Combine(Path.GetDirectoryName(repoDir)!, Path.GetFileName(repoDir) + "-tetra-arena");
        if (Directory.Exists(arenaDir)) Directory.Delete(arenaDir, true);
    }
    finally
    {
        if (Directory.Exists(repoDir))
        {
            foreach (var f in Directory.EnumerateFiles(repoDir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(repoDir, true);
        }
    }
});

Test("AppDataStore & TrayHost: settings.json 持久化与后台通知摘要", () =>
{
    string tempDir = Path.Combine(Path.GetTempPath(), "tetra-settings-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new AppDataStore(tempDir);
        var defaults = store.LoadSettings();
        Assert(defaults.MinimizeToTray && defaults.CliTimeoutSeconds == 180, "默认设置不匹配");

        store.SaveSettings(new AppSettingsState(
            MinimizeToTray: false,
            CliTimeoutSeconds: 999,
            AgentModels: new Dictionary<string, string>
            {
                ["codex"] = "o4-mini",
                ["claude"] = "--bad-flag",
                ["unknown"] = "x"
            }));
        var loaded = store.LoadSettings();
        Assert(!loaded.MinimizeToTray, "持久化关闭状态失败");
        Assert(loaded.CliTimeoutSeconds == AppSettingsState.MaxTimeoutSeconds, "超大超时值应被钳制为 600 秒");
        Assert(loaded.GetModelFor("codex") == "o4-mini" && loaded.GetModelFor("claude") is null, "模型白名单过滤错误");

        // 向下兼容旧版仅含 minimizeToTray 的 settings.json
        File.WriteAllText(store.SettingsFile, "{\"minimizeToTray\":false}");
        var legacy = store.LoadSettings();
        Assert(!legacy.MinimizeToTray && legacy.CliTimeoutSeconds == 180, "旧版 settings.json 向下兼容失败");

        File.WriteAllText(store.SettingsFile, "{broken-json");
        Assert(store.LoadSettings().MinimizeToTray, "损坏的 settings.json 应回退默认值");
    }
    finally
    {
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }

    var okNotice = TrayHost.BuildCliNotification("codex", true, false, false, 2340, "第一行\n\n第二行结果", "完成");
    Assert(okNotice is not null && okNotice.Title == "大白龙 已完成 (2.3s)" && okNotice.Body == "第一行 第二行结果" && okNotice.Icon == System.Windows.Forms.ToolTipIcon.Info, "成功通知摘要错误");

    var cancelNotice = TrayHost.BuildCliNotification("gemini", false, true, false, 800, "", "已取消");
    Assert(cancelNotice is null, "主动取消的任务不应弹出通知");

    var timeoutNotice = TrayHost.BuildCliNotification("dsh", false, false, true, 180000, "", "超时");
    Assert(timeoutNotice is not null && timeoutNotice.Title == "大肥鱼 执行超时" && timeoutNotice.Icon == System.Windows.Forms.ToolTipIcon.Warning, "超时通知错误");

    var failNotice = TrayHost.BuildCliNotification("claude", false, false, false, 1200, "", "CLI 报错");
    Assert(failNotice is not null && failNotice.Title == "大小姐 执行失败" && failNotice.Body == "CLI 报错" && failNotice.Icon == System.Windows.Forms.ToolTipIcon.Error, "失败通知错误");

    string clipped = TrayHost.CompactExcerpt(new string('测', 120), 20);
    Assert(clipped.Length == 20 && clipped.EndsWith("…"), "超长摘要裁剪错误");
});

Test("AgentUsageBridge: 4 成员用量解析器与去重统计", () =>
{
    Assert(AgentUsageBridge.FormatCount(1_250_000) == "1.25M" && AgentUsageBridge.FormatCount(12_400) == "12.4K", "数字缩写格式错误");

    // 1. agy usage --json 解析
    string agyJson = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.682,"reset_time":"2026-12-18T06:15:18Z"},
            {"id":"gemini-5h","window":"5h","remaining_fraction":0.534,"reset_time":"2026-12-13T09:12:55Z"}
          ]}
        ]}}}
        """;
    var agy = AgentUsageBridge.ParseAgyUsageJson(agyJson);
    Assert(agy.Ok && agy.Quotas.Count == 2 && agy.Quotas[0].Label == "5 小时剩余" && Math.Abs(agy.Quotas[0].RemainingPercent - 53.4) < 0.1, "agy 配额解析错误");

    // 2. Codex session jsonl rate_limits + token_count 解析
    string codexJsonl = """
        {"timestamp":"2026-12-13T06:03:16Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":100000,"cached_input_tokens":80000,"output_tokens":5000,"reasoning_output_tokens":1200,"total_tokens":105000},"last_token_usage":{"total_tokens":20000},"model_context_window":200000},"rate_limits":{"limit_id":"codex","primary":{"used_percent":40.0,"window_minutes":300,"resets_at":1797155365},"secondary":{"used_percent":25.0,"window_minutes":10080,"resets_at":1797652848},"plan_type":"plus"}}}
        """;
    var codex = AgentUsageBridge.ParseCodexSessionJsonl(codexJsonl);
    Assert(codex is not null && codex.Ok && codex.PlanLabel == "Plan: plus" && codex.Quotas.Count == 2 && codex.Quotas[0].RemainingPercent == 60.0 && codex.Metrics.Count == 4, "codex 用量解析错误");

    // 3. DSH session cache 解析
    string dshJson = """
        {"version":1,"record":{"rows":{"tokenUsage":{"ver":2,"val":{"totals":{"uncachedInputTokens":25000,"outputTokens":7000,"cacheReadTokens":200000,"cacheWriteTokens":0}}},"modelSelection":{"ver":3,"val":{"lastUsed":{"model":"deepseek-v4-pro"}}}}}}
        """;
    var dsh = AgentUsageBridge.ParseDshSessionJson(dshJson);
    Assert(dsh is not null && dsh.Value.UncachedInput == 25000 && dsh.Value.Output == 7000 && dsh.Value.CacheRead == 200000 && dsh.Value.Model == "deepseek-v4-pro", "dsh 缓存解析错误");

    // 4. Claude jsonl 解析与同 message.id 去重
    string nowIso = DateTimeOffset.UtcNow.ToString("O");
    string claudeJsonl = (
        """{"timestamp":"__TS__","message":{"id":"msg_1","model":"claude-sonnet-5","usage":{"input_tokens":100,"output_tokens":500,"cache_read_input_tokens":1000,"cache_creation_input_tokens":200,"output_tokens_details":{"thinking_tokens":150}}}}""" + "\n" +
        """{"timestamp":"__TS__","message":{"id":"msg_1","model":"claude-sonnet-5","usage":{"input_tokens":100,"output_tokens":500,"cache_read_input_tokens":1000,"cache_creation_input_tokens":200}}}"""
    ).Replace("__TS__", nowIso);
    var acc = new AgentUsageBridge.ClaudeUsageAccumulator(DateTimeOffset.UtcNow.ToLocalTime().Date);
    acc.IngestJsonl(claudeJsonl);
    var claude = acc.BuildReport();
    Assert(claude.Ok && acc.TurnCount == 1 && acc.OutputTokens == 500 && acc.ThinkingTokens == 150 && claude.LatestModel == "claude-sonnet-5", "claude 去重统计错误");
    Assert(claude.DailySeries is { Count: 7 } && claude.DailySeries[^1].Tokens == 1800, "claude 7 日趋势聚合错误");

    // 5. 公开费率估算函数校验
    double claudeCost = AgentUsageBridge.EstimateCostUsd("claude", "claude-sonnet-5", 1_000_000, 1_000_000, 0, 1_000_000);
    Assert(Math.Abs(claudeCost - 18.3) < 0.01, $"claude 费用估算不符: {claudeCost}");
    double dshCost = AgentUsageBridge.EstimateCostUsd("dsh", "deepseek-v4-pro", 1_000_000, 0, 0, 1_000_000);
    Assert(Math.Abs(dshCost - 0.70) < 0.01, $"dsh 费用估算不符: {dshCost}");
});

Test("SingleInstanceGuard: 同名互斥锁拦截重复实例且释放后可重获", () =>
{
    string testMutex = @"Local\TETRA-Test-Mutex-" + Guid.NewGuid().ToString("N");
    using (var first = SingleInstanceGuard.TryAcquire(testMutex))
    {
        Assert(first.IsPrimary, "首次获取互斥锁应成功");
        // 在独立线程中模拟第二个进程尝试获取同一互斥锁（同线程 Mutex 可重入，必须跨线程验证）
        bool secondIsPrimary = true;
        var thread = new System.Threading.Thread(() =>
        {
            using var second = SingleInstanceGuard.TryAcquire(testMutex);
            secondIsPrimary = second.IsPrimary;
        });
        thread.Start();
        thread.Join();
        Assert(!secondIsPrimary, "已有实例持有锁时，第二个实例应被拦截");
    }

    using var afterRelease = SingleInstanceGuard.TryAcquire(testMutex);
    Assert(afterRelease.IsPrimary, "前序实例释放锁后应允许重新启动");
});

Test("RulesMcpBridge: 规则同步备份与 MCP 脱敏解析（零密钥泄漏）", () =>
{
    string tempDir = Path.Combine(Path.GetTempPath(), "tetra-rules-test-" + Guid.NewGuid().ToString("N"));
    string projDir = Path.Combine(tempDir, "repo");
    string backupDir = Path.Combine(tempDir, "backups");
    Directory.CreateDirectory(projDir);
    try
    {
        File.WriteAllText(Path.Combine(projDir, "CLAUDE.md"), "旧版规则");
        var bridge = new RulesMcpBridge(tempDir, backupDir);
        var before = bridge.InspectRules(projDir);
        Assert(before.Ok && !before.AllSynced && before.SourceFile == "CLAUDE.md", "初始规则探测错误");

        var synced = bridge.SyncRules(projDir, "# 统一规则\n使用简体中文", ["AGENTS.md", "CLAUDE.md", "GEMINI.md", "../evil.md"]);
        Assert(synced.Ok && synced.AllSynced && synced.Files.Count(f => f.Exists) == 3, "三文件同步失败");
        Assert(!File.Exists(Path.Combine(tempDir, "evil.md")), "路径穿越文件名必须被白名单拦截");
        Assert(Directory.Exists(backupDir) && Directory.EnumerateFiles(backupDir, "CLAUDE.md", SearchOption.AllDirectories).Any(), "覆盖前未留存原文件备份");

        // MCP JSON 与 Codex TOML 脱敏解析：确认 API_KEY 与 URL query 绝不出现在结果中
        string sampleJson = """
            {"mcpServers":{"ctx":{"url":"https://mcp.example.com/sse?api_key=TOP_SECRET_123","headers":{"Authorization":"Bearer TOP_SECRET_123"}},"localTool":{"command":"C:\\Program Files\\nodejs\\node.exe","args":["--token","SECRET_ARG"],"env":{"API_KEY":"SECRET_ENV"},"disabled":true}}}
            """;
        var jsonServers = RulesMcpBridge.ParseMcpJsonText(sampleJson, "test");
        Assert(jsonServers.Count == 2, "JSON MCP 解析数量错误");
        string dumpedJson = System.Text.Json.JsonSerializer.Serialize(jsonServers);
        Assert(!dumpedJson.Contains("SECRET"), "JSON MCP 脱敏失败，泄漏了敏感字样");
        Assert(jsonServers.Any(s => s.Name == "ctx" && s.EndpointSummary == "https://mcp.example.com"), "URL 脱敏主机名错误");
        Assert(jsonServers.Any(s => s.Name == "localTool" && !s.Enabled && s.EndpointSummary == "node.exe"), "stdio 命令基名或停用状态解析错误");

        string sampleToml = """
            [mcp_servers.context7]
            url = "https://mcp.context7.com/mcp?token=SECRET_TOML"
            enabled = true

            [mcp_servers.context7.env]
            API_KEY = "SHOULD_NEVER_APPEAR"

            [mcp_servers.local_fast]
            command = "C:\\tools\\fast.exe"
            enabled = false
            """;
        var tomlServers = RulesMcpBridge.ParseCodexTomlMcp(sampleToml);
        string dumpedToml = System.Text.Json.JsonSerializer.Serialize(tomlServers);
        Assert(tomlServers.Count == 2 && !dumpedToml.Contains("SECRET") && !dumpedToml.Contains("SHOULD_NEVER_APPEAR"), "Codex TOML MCP 脱敏解析错误");
        Assert(tomlServers.Any(s => s.Name == "local_fast" && !s.Enabled && s.EndpointSummary == "fast.exe"), "Codex TOML 停用状态解析错误");
    }
    finally
    {
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
});

Test("PipelineEngine: 可配置成员次序、每步指令、自动/手动交接、完整上下文、取消与失败重试", () =>
{
    var custom = PipelineEngine.NormalizeConfig(new PipelineConfig("auto", [
        new PipelineStepSpec("s1", "dsh", "排查根因", PauseAfter: false),
        new PipelineStepSpec("bad", "unknown", "应被忽略"),
        new PipelineStepSpec("s2", "codex", "编写修复", PauseAfter: true),
        new PipelineStepSpec("s3", "claude", "审查回归", PauseAfter: false)
    ]));
    Assert(custom.Steps.Count == 3 && custom.Steps[0].Agent == "dsh" && custom.Steps[2].Agent == "claude", "自定义成员次序归一化错误");

    var run = PipelineEngine.CreateRun("修复保存竞态问题", custom, "cli", "pipe-1");
    run = PipelineEngine.MarkStepRunning(run, 0);
    Assert(run.Status == "running" && run.Steps[0].Attempts == 1, "第 1 步启动状态错误");

    // 第 1 步完成（auto 且 PauseAfter=false）-> 自动推进第 2 步
    run = PipelineEngine.CompleteStep(run, 0, "根因：旧版 revision 未重置 [CTX_1]", 420);
    Assert(run.Status == "running" && run.CurrentIndex == 1 && run.Steps[0].Status == "done", "自动交接状态错误");

    // 第 2 步失败 -> 原地重试（修改指令）应保留第 1 步完整上下文且不重跑第 1 步
    run = PipelineEngine.MarkStepRunning(run, 1);
    run = PipelineEngine.FailStep(run, 1, "模拟超时", "", 100);
    Assert(run.Status == "failed" && run.Steps[1].Status == "failed" && run.Steps[0].Status == "done", "失败状态错误");

    run = PipelineEngine.RetryStep(run, 1, "编写最小修复并补充回归单测");
    Assert(run.Status == "running" && run.Steps[1].Attempts == 2 && run.Steps[1].Instruction.Contains("回归单测"), "原地重试状态错误");
    var p2 = PipelineEngine.BuildStepPrompt(run, 1, "[项目上下文]\n分支: main");
    Assert(p2.CompleteContextPreserved && p2.IncludedPreviousSteps == 1 &&
           p2.Prompt.Contains("根因：旧版 revision 未重置 [CTX_1]") &&
           p2.Prompt.Contains("编写最小修复并补充回归单测"), "第 2 步完整上下文交接缺失");

    // 第 2 步勾选了 PauseAfter=true -> 完成后暂停等待人工确认交接
    run = PipelineEngine.CompleteStep(run, 1, "已补丁 Program.cs 与测试 [CTX_2]", 650);
    Assert(run.Status == "waiting_handoff" && run.CurrentIndex == 2, "单步手动暂停未生效");

    run = PipelineEngine.AdvanceManualHandoff(run, "请重点核对二次重载场景");
    Assert(run.Status == "running" && run.Steps[2].Status == "running", "手动交接推进失败");
    var p3 = PipelineEngine.BuildStepPrompt(run, 2);
    Assert(p3.CompleteContextPreserved && p3.IncludedPreviousSteps == 2 &&
           p3.Prompt.Contains("[CTX_1]") && p3.Prompt.Contains("[CTX_2]") &&
           p3.Prompt.Contains("请重点核对二次重载场景"), "第 3 步未完整继承全部前序上下文与人工补充");

    // 取消正在运行的第 3 步 -> 保留前两步产出，并支持从第 3 步重试完成
    run = PipelineEngine.CancelRun(run, "用户取消");
    Assert(run.Status == "cancelled" && run.Steps[2].Status == "cancelled" && run.Steps[0].Status == "done" && run.Steps[1].Status == "done", "取消后状态异常");
    run = PipelineEngine.RetryStep(run, 2);
    run = PipelineEngine.CompleteStep(run, 2, "审查通过", 310);
    Assert(run.Status == "completed" && run.Steps.All(s => s.Status == "done"), "重试恢复完成状态错误");

    // 超单次协议上限的长文本保护校验
    var longRun = PipelineEngine.CreateRun("超长上下文压力测试", custom, "cli", "pipe-long");
    longRun = PipelineEngine.CompleteStep(longRun, 0, new string('甲', 9000), 100);
    longRun = PipelineEngine.CompleteStep(longRun, 1, new string('乙', 9000), 100);
    var bounded = PipelineEngine.BuildStepPrompt(longRun, 2, maxChars: 11_600);
    Assert(!bounded.CompleteContextPreserved && bounded.Prompt.Length <= 11_600 &&
        bounded.Prompt.Contains("[已省略]") && bounded.Prompt.Contains(longRun.Steps[2].Instruction) &&
        bounded.Prompt.EndsWith("供后续交接或最终汇总使用。"), "超长上下文预算保护失效");
    var first = PipelineEngine.BuildStepPrompt(longRun, 0, new string('项', 1500));
    Assert(PipelineEngine.BuildStepPrompt(longRun, 0, new string('项', 1500), first.Prompt.Length).Prompt == first.Prompt,
        "恰好满足预算时应保留完整提示词");
    foreach (int stepIndex in new[] { 0, 2 })
    {
        try
        {
            PipelineEngine.BuildStepPrompt(longRun with { Task = new string('长', 4000) }, stepIndex, maxChars: 3900);
            throw new Exception("必需内容超限时仍生成了提示词");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("超过 3900")) { }
    }

    // 桌面 App 模式应进入 waiting_receipt 并正常推进
    var appRun = PipelineEngine.CreateRun("桌面双模式测试", new PipelineConfig("manual", [
        new PipelineStepSpec("a1", "codex", "第一步"),
        new PipelineStepSpec("a2", "claude", "第二步")
    ]), "app");
    appRun = PipelineEngine.MarkStepRunning(appRun, 0);
    Assert(appRun.Status == "waiting_receipt" && appRun.Steps[0].Status == "waiting_receipt", "桌面模式应进入待回执态");
    appRun = PipelineEngine.CompleteStep(appRun, 0, "手工回执原文");
    Assert(appRun.Status == "waiting_handoff" && appRun.CurrentIndex == 1, "桌面模式手动交接状态错误");
});

Test("ArenaBridge & GitProjectBridge: 隔离竞技统一测试、并排 Diff、安全采纳、回滚防呆与边界清理", () =>
{
    string parentDir = Path.Combine(Path.GetTempPath(), "tetra-arena-unit-" + Guid.NewGuid().ToString("N"));
    string repoDir = Path.Combine(parentDir, "demo-repo");
    Directory.CreateDirectory(repoDir);
    try
    {
        string git = GitProjectBridge.FindGit() ?? throw new InvalidOperationException("缺少 git.exe");
        string RunGit(string dir, params string[] args)
        {
            var psi = new ProcessStartInfo(git)
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0) throw new InvalidOperationException(proc.StandardError.ReadToEnd());
            return output;
        }

        RunGit(repoDir, "init", "--initial-branch=main");
        RunGit(repoDir, "config", "user.email", "arena@local");
        RunGit(repoDir, "config", "user.name", "Arena Test");
        File.WriteAllText(Path.Combine(repoDir, "app.txt"), "base-v1\n");
        RunGit(repoDir, "add", "-A");
        RunGit(repoDir, "commit", "-m", "init");

        var gitBridge = new GitProjectBridge();
        var bare=Path.Combine(repoDir,".git","test-remote.git");
        RunGit(repoDir,"init","--bare",bare);
        RunGit(repoDir,"remote","add","origin",bare);
        bool Sync(string action) {
            var data=System.Text.Json.JsonSerializer.SerializeToElement(new {folder=repoDir,branch="main",action});
            return System.Text.Json.JsonSerializer.SerializeToElement(gitBridge.Handle("gitRemote",data).GetAwaiter().GetResult()).GetProperty("ok").GetBoolean();
        }
        Assert(Sync("push") && Sync("fetch") && Sync("history"), "本地远程同步失败");
        var peer=Path.Combine(repoDir,".git","peer");
        RunGit(repoDir,"clone","-b","main",bare,peer);
        RunGit(peer,"-c","user.name=Test","-c","user.email=test@example.invalid","commit","--allow-empty","-m","advance");
        RunGit(peer,"push","origin","main");
        File.WriteAllText(Path.Combine(repoDir,"local-only.txt"),"x");
        Assert(!Sync("pull"),"不应覆盖未提交修改");
        File.Delete(Path.Combine(repoDir,"local-only.txt"));
        Assert(Sync("pull") && RunGit(peer,"rev-parse","HEAD")==RunGit(repoDir,"rev-parse","HEAD"),"快进失败");
        RunGit(repoDir,"remote","remove","origin");
        var arenaBridge = new ArenaBridge();

        // 1. 创建隔离竞技槽位并核验返回 baseCommit
        using var prepDoc = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { folder = repoDir, agents = new[] { "codex", "claude" } }));
        string prepJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitPrepareArena", prepDoc.RootElement).GetAwaiter().GetResult());
        using var prepParsed = System.Text.Json.JsonDocument.Parse(prepJson);
        Assert(prepParsed.RootElement.GetProperty("ok").GetBoolean(), "gitPrepareArena 失败: " + prepJson);
        string baseCommit = prepParsed.RootElement.GetProperty("baseCommit").GetString()!;
        Assert(GitProjectBridge.IsCommitHash(baseCommit), "baseCommit 应为合法提交哈希");

        var slotsList = new List<(string Agent, string Branch, string Path)>();
        foreach (var s in prepParsed.RootElement.GetProperty("slots").EnumerateArray())
            slotsList.Add((s.GetProperty("agent").GetString()!, s.GetProperty("branch").GetString()!, s.GetProperty("path").GetString()!));
        var codexSlot = slotsList.Single(s => s.Agent == "codex");
        var claudeSlot = slotsList.Single(s => s.Agent == "claude");

        // 2. 两槽写入差异代码（含已修改文件与新增未跟踪文件）
        File.WriteAllText(Path.Combine(codexSlot.Path, "app.txt"), "PASS_BY_CODEX\n");
        File.WriteAllText(Path.Combine(codexSlot.Path, "extra.txt"), "new-file-from-codex\n");
        File.WriteAllText(Path.Combine(claudeSlot.Path, "app.txt"), "FAIL_BY_CLAUDE\n");

        // 3. 统一测试：一过一败 + 非法路径拦截
        using var testDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            command = "findstr /C:\"PASS_BY_CODEX\" app.txt",
            slots = slotsList.Select(s => new { agent = s.Agent, branch = s.Branch, path = s.Path })
        }));
        var testRes = arenaBridge.RunUnifiedTestsAsync(testDoc.RootElement).GetAwaiter().GetResult();
        Assert(testRes.Ok && testRes.TotalCount == 2 && testRes.PassedCount == 1, "统一测试汇总结果不符");
        Assert(testRes.Results.Single(r => r.Agent == "codex").Ok, "codex 槽位应通过统一测试");
        Assert(!testRes.Results.Single(r => r.Agent == "claude").Ok, "claude 槽位应失败");

        using var evilTestDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            command = "echo hi",
            slots = new[] { new { agent = "codex", branch = "main", path = repoDir } }
        }));
        var evilTestRes = arenaBridge.RunUnifiedTestsAsync(evilTestDoc.RootElement).GetAwaiter().GetResult();
        Assert(!evilTestRes.Ok, "主工作区路径绝不允许作为竞技测试槽位");

        // 4. 并排 Diff 采集（含未跟踪新文件）
        using var diffDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            baseCommit,
            slots = slotsList.Select(s => new { agent = s.Agent, branch = s.Branch, path = s.Path })
        }));
        string diffJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaDiff", diffDoc.RootElement).GetAwaiter().GetResult());
        Assert(diffJson.Contains("\"ok\":true") && diffJson.Contains("PASS_BY_CODEX") &&
               diffJson.Contains("new-file-from-codex") && diffJson.Contains("FAIL_BY_CLAUDE"), "并排 Diff 内容不完整");

        // 5. 主工作区留存未提交改动时的安全采纳（自动 Stash 备份 + 落盘新提交）
        File.WriteAllText(Path.Combine(repoDir, "local_wip.txt"), "keep-my-wip\n");
        string stagedWip = Path.Combine(repoDir, "staged_wip.txt");
        File.WriteAllText(stagedWip, "staged version\n");
        RunGit(repoDir, "add", "staged_wip.txt");
        File.WriteAllText(stagedWip, "working version\n");
        using var snapshotJson = System.Text.Json.JsonDocument.Parse(diffJson);
        var expected = snapshotJson.RootElement.GetProperty("slots").EnumerateArray()
            .Single(el => el.GetProperty("agent").GetString() == "codex").GetProperty("snapshot").GetString();
        var checkedRequest = System.Text.Json.JsonSerializer.SerializeToElement(new {
            folder = repoDir, agent = "codex", slotPath = codexSlot.Path, baseCommit, expectedSnapshot = expected
        });
        string changed = Path.Combine(codexSlot.Path, "after-confirm.txt");
        File.WriteAllText(changed, "changed after confirmation");
        var rejected = gitBridge.Handle("gitArenaAdopt", checkedRequest).GetAwaiter().GetResult();
        Assert(!System.Text.Json.JsonSerializer.SerializeToElement(rejected).GetProperty("ok").GetBoolean(),
               "Changed candidate accepted after confirmation");
        File.Delete(changed);
        string adoptJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaAdopt", checkedRequest).GetAwaiter().GetResult());
        using var adoptParsed = System.Text.Json.JsonDocument.Parse(adoptJson);
        Assert(adoptParsed.RootElement.GetProperty("ok").GetBoolean(), "安全采纳失败: " + adoptJson);
        string preHead = adoptParsed.RootElement.GetProperty("preHead").GetString()!;
        string adoptedCommit = adoptParsed.RootElement.GetProperty("adoptedCommit").GetString()!;
        string backupStashHash = adoptParsed.RootElement.GetProperty("backupStashHash").GetString()!;
        Assert(File.ReadAllText(Path.Combine(repoDir, "app.txt")).Contains("PASS_BY_CODEX"), "采纳后主工作区文件未更新");
        Assert(File.Exists(Path.Combine(repoDir, "extra.txt")), "采纳后新增文件未落盘");
        Assert(GitProjectBridge.IsCommitHash(backupStashHash), "主工作区原有未提交改动应生成备份 Stash");

        // 6. 回滚防呆保护：采纳后主工作区有新脏改动时应拒绝回滚
        string guardFile = Path.Combine(repoDir, "after_adopt_edit.txt");
        File.WriteAllText(guardFile, "do-not-wipe\n");
        using var rbDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            preHead,
            adoptedCommit,
            backupStashHash
        }));
        string rbBlocked = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaRollback", rbDoc.RootElement).GetAwaiter().GetResult());
        Assert(rbBlocked.Contains("\"ok\":false"), "采纳后存在新改动时必须拒绝自动回滚");
        File.Delete(guardFile);

        using var missingBackup = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir, preHead, adoptedCommit, backupStashHash = new string('a', 40)
        }));
        string missing = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaRollback", missingBackup.RootElement).GetAwaiter().GetResult());
        Assert(missing.Contains("\"stashStatus\":\"missing\"") && RunGit(repoDir, "rev-parse", "HEAD").Trim() == adoptedCommit,
            "缺失备份必须拦截回滚且保留采纳提交");

        // Ignored files do not show in normal status but can obstruct stash apply.
        string localWip = Path.Combine(repoDir, "local_wip.txt");
        File.AppendAllText(Path.Combine(repoDir, ".git", "info", "exclude"), "\nlocal_wip.txt\n");
        File.WriteAllText(localWip, "new ignored file\n");
        string partial = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaRollback", rbDoc.RootElement).GetAwaiter().GetResult());
        Assert(partial.Contains("\"ok\":false") && partial.Contains("\"restoredHead\"") &&
            RunGit(repoDir, "rev-parse", "HEAD").Trim() == preHead &&
            File.ReadAllText(localWip).Contains("new ignored file") &&
            RunGit(repoDir, "stash", "list", "--format=%H").Contains(backupStashHash),
            "部分恢复不能报告成功或覆盖冲突文件：" + partial);
        // Simulate resolving the obstruction and removing partial edits in this fixture.
        RunGit(repoDir, "reset", "--hard", preHead);
        File.Delete(localWip);
        File.AppendAllText(Path.Combine(repoDir, ".git", "info", "exclude"), "!local_wip.txt\n");

        // Retry when HEAD is already at the baseline and the workspace is clean.
        string rbOk = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaRollback", rbDoc.RootElement).GetAwaiter().GetResult());
        Assert(rbOk.Contains("\"ok\":true") && rbOk.Contains("\"stashRestored\":true"), "安全回滚失败: " + rbOk);
        Assert(File.ReadAllText(Path.Combine(repoDir, "app.txt")).Contains("base-v1"), "回滚后 app.txt 未恢复");
        Assert(!File.Exists(Path.Combine(repoDir, "extra.txt")), "回滚后 extra.txt 应移除");
        Assert(File.Exists(Path.Combine(repoDir, "local_wip.txt")), "回滚后采纳前的本地未提交改动未还原");
        Assert(RunGit(repoDir, "show", ":staged_wip.txt").Contains("staged version") &&
            File.ReadAllText(stagedWip).Contains("working version") &&
            RunGit(repoDir, "stash", "list", "--format=%H").Contains(backupStashHash),
            "回滚后索引、工作区或安全备份不一致");

        // 7. 安全清理边界守卫：拦截主工作区/非竞技分支、默认保留脏槽位、确认后强制清理竞技目录与分支
        using var cleanSafeDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            force = false,
            slots = new object[]
            {
                new { agent = "codex", branch = "main", path = repoDir },
                new { agent = codexSlot.Agent, branch = codexSlot.Branch, path = codexSlot.Path },
                new { agent = claudeSlot.Agent, branch = claudeSlot.Branch, path = claudeSlot.Path }
            }
        }));
        string cleanSafeJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaCleanup", cleanSafeDoc.RootElement).GetAwaiter().GetResult());
        using var cleanSafeParsed = System.Text.Json.JsonDocument.Parse(cleanSafeJson);
        var skippedItems = cleanSafeParsed.RootElement.GetProperty("skipped").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
        Assert(skippedItems.Any(s => s.Contains("已拦截非隔离目录路径")) && skippedItems.Any(s => s.Contains("保留含未提交改动的槽位")), "默认安全清理守卫未生效: " + string.Join(" | ", skippedItems));
        Assert(Directory.Exists(codexSlot.Path) && Directory.Exists(claudeSlot.Path), "force=false 时不应静默删除脏槽位");

        using var cleanForceDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            force = true,
            slots = slotsList.Select(s => new { agent = s.Agent, branch = s.Branch, path = s.Path })
        }));
        string cleanForceJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaCleanup", cleanForceDoc.RootElement).GetAwaiter().GetResult());
        Assert(cleanForceJson.Contains("\"ok\":true") && !Directory.Exists(codexSlot.Path) && !Directory.Exists(claudeSlot.Path), "确认强制清理竞技 Worktree 失败: " + cleanForceJson);
        Assert(Directory.Exists(repoDir) && File.Exists(Path.Combine(repoDir, "local_wip.txt")), "清理竞技目录绝不能影响主工作区");

        // 8. 仅应用到工作区暂不提交模式（autoCommit=false）：不移动 HEAD 但把改动落盘主工作区
        File.Delete(Path.Combine(repoDir, "local_wip.txt"));
        RunGit(repoDir, "reset", "--hard", preHead);
        using var prepNoCommitDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            arenaId = "a-nocommit",
            agents = new[] { "codex" }
        }));
        string prepNcJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitPrepareArena", prepNoCommitDoc.RootElement).GetAwaiter().GetResult());
        using var prepNcParsed = System.Text.Json.JsonDocument.Parse(prepNcJson);
        Assert(prepNcParsed.RootElement.GetProperty("ok").GetBoolean(), "创建非提交模式竞技槽位失败: " + prepNcJson);
        var ncSlotEl = prepNcParsed.RootElement.GetProperty("slots")[0];
        string ncSlotPath = ncSlotEl.GetProperty("path").GetString()!;
        string ncSlotBranch = ncSlotEl.GetProperty("branch").GetString()!;
        File.WriteAllText(Path.Combine(ncSlotPath, "app.txt"), "APPLIED_NO_COMMIT\n");
        using var adoptNcDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            agent = "codex",
            slotPath = ncSlotPath,
            baseCommit = preHead,
            autoCommit = false
        }));
        string adoptNcJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaAdopt", adoptNcDoc.RootElement).GetAwaiter().GetResult());
        using var adoptNcParsed = System.Text.Json.JsonDocument.Parse(adoptNcJson);
        Assert(adoptNcParsed.RootElement.GetProperty("ok").GetBoolean(), "非自动提交模式采纳失败: " + adoptNcJson);
        Assert(adoptNcParsed.RootElement.GetProperty("autoCommit").GetBoolean() == false, "应标记 autoCommit=false");
        Assert(string.IsNullOrEmpty(adoptNcParsed.RootElement.GetProperty("adoptedCommit").GetString()), "非自动提交模式不应产生新 commit");
        Assert(RunGit(repoDir, "rev-parse", "HEAD").Trim() == preHead, "非自动提交模式不应推进 HEAD");
        Assert(File.ReadAllText(Path.Combine(repoDir, "app.txt")).Contains("APPLIED_NO_COMMIT"), "非自动提交模式未将改动应用到主工作区");

        using var cleanNcDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = repoDir,
            force = true,
            slots = new[] { new { agent = "codex", branch = ncSlotBranch, path = ncSlotPath } }
        }));
        string cleanNcJson = System.Text.Json.JsonSerializer.Serialize(gitBridge.Handle("gitArenaCleanup", cleanNcDoc.RootElement).GetAwaiter().GetResult());
        Assert(cleanNcJson.Contains("\"ok\":true"), "清理非提交模式槽位失败: " + cleanNcJson);
    }
    finally
    {
        if (Directory.Exists(parentDir))
        {
            foreach (var f in Directory.EnumerateFiles(parentDir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(parentDir, true);
        }
    }
});

Test("AppDataStore: 个性化配置统一持久化与备份导出导入兼容", () =>
{
    string tempRoot = Path.Combine(Path.GetTempPath(), "tetra-prefs-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new AppDataStore(tempRoot);
        var prefs = new AppSettingsState(
            MinimizeToTray: true,
            CliTimeoutSeconds: 240,
            AgentModels: new Dictionary<string, string> { ["codex"] = "gpt-5" },
            RosterProfiles: new Dictionary<string, RosterProfileOverride>
            {
                ["gemini"] = new("星际统帅", "星尘猫娘", "沉稳果断", "统筹", "出发喵"),
                ["unknown"] = new("非法成员")
            },
            CustomCommands:
            [
                new("doc", "生成文档", "@哈基米 整理文档："),
                new("/doc", "重复命令应去重", "@哈基米 重复："),
                new("/qa", "质量检查", "@大小姐 检查边界：")
            ],
            UiPreferences: new UiPreferencesState("app", false, true)
        );
        store.SaveSettings(prefs);
        var loaded = store.LoadSettings();
        Assert(loaded.CliTimeoutSeconds == 240, "超时设置未持久化");
        Assert(loaded.RosterProfiles is not null && loaded.RosterProfiles.Count == 1 && loaded.RosterProfiles["gemini"].Role == "星际统帅",
            "人设配置规范化或持久化失败");
        Assert(loaded.CustomCommands is not null && loaded.CustomCommands.Count == 2 && loaded.CustomCommands[0].Cmd == "/doc",
            "自定义命令规范化、补斜杠或去重失败");
        Assert(loaded.UiPreferences is { ExecutionMode: "app", IncludeHistory: false, ShowConstellations: true },
            "UI 偏好设置未持久化");

        string sampleWs = """{"projects":[{"id":"p1","name":"测试项目"}],"activeId":"p1","handoffs":[]}""";
        string exportPath = Path.Combine(tempRoot, "backup-with-prefs.json");
        var exp = store.ExportWorkspaceToFile(sampleWs, exportPath, loaded);
        Assert(exp.Ok && File.Exists(exportPath), "带个性化配置的备份导出失败: " + exp.Status);

        var imp = store.ImportWorkspaceWithPreferencesFromFile(exportPath);
        Assert(imp.Ok && imp.ImportedPreferences is not null, "导入备份未提取出 preferences: " + imp.Status);
        Assert(imp.ImportedPreferences!.RosterProfiles?["gemini"].Role == "星际统帅", "导入的自定义人设不匹配");
        Assert(imp.ImportedPreferences!.CustomCommands?.Count == 2, "导入的自定义命令数量不匹配");
        Assert(imp.ImportedPreferences!.UiPreferences?.ShowConstellations == true, "导入的星图偏好不匹配");

        // 同时验证大白龙小卫星 Dot 本地桌面草稿交接（走本机 ChatGPT / Codex 桌面端，不改变主成员列表数量）
        string? dotUri = null;
        var dotBridge = new DesktopProviderBridge(
            scheme => scheme == "codex",
            appId => appId == "OpenAI.Codex_2p2nqsd0c76g0!App",
            u => dotUri = u,
            _ => { },
            _ => { });
        Assert(dotBridge.Inspect().Count == 4, "Dot 卫星不应改变 4 位主成员列表");
        var dotReply = dotBridge.Open("dot", "整理今日重点");
        Assert(dotReply.Ok && dotReply.Mode == "draft" && dotUri is not null && dotUri.StartsWith("codex://threads/new?prompt=", StringComparison.Ordinal),
            "Dot 本地桌面草稿交接失败: " + dotReply.Status);

        // 兼容旧版不含 preferences 的备份文件
        string legacyPath = Path.Combine(tempRoot, "backup-legacy.json");
        File.WriteAllText(legacyPath, sampleWs);
        var legacyImp = store.ImportWorkspaceWithPreferencesFromFile(legacyPath);
        Assert(legacyImp.Ok && legacyImp.ImportedPreferences is null, "旧版备份应正常导入且 preferences 为空");
    }
    finally
    {
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
    }
});

Test("WorkflowTestBridge: 实际退出码、项目授权、取消、并发、超时与日志脱敏", WorkflowChecks.Run);
Test("WorkflowTestBridge: 任务/轮次票据防串用、多 Worktree 并发与 PID/UTC 时间线", WorkflowChecks.TaskTicketBindingAndMetadata);
Test("GitDevelopmentWorktree: 中文空格括号路径、脏区拒绝、A+B 合成 C、冲突拦截、外部改动失效与安全清理", DevWorktreeChecks.Run);
Test("GitDevelopmentIntegration: 依赖合成、跳步拦阻、联合测试门禁、漂移检测、仅写工作区采纳、冲突解决与保护用户改动的回滚", DevIntegrationChecks.Run);
Test("ProjectTestRunner: 超长双流、末行错误、敏感值、跨授权互斥与子进程退出", WorkflowChecks.Independent);
Test("ChildProcessJob: 关闭任务句柄立即结束受管进程", () =>
{
    using var job=new ChildProcessJob();
    using var child=Process.Start(new ProcessStartInfo("node.exe")
    {
        UseShellExecute=false,CreateNoWindow=true,Arguments="-e \"setTimeout(()=>{},30000)\""
    })!;
    try
    {
        job.Attach(child);
        Assert(!child.WaitForExit(200),"子进程未按预期启动");
        job.Dispose();
        Assert(child.WaitForExit(4000),"任务句柄关闭后仍然存在活动进程");
    }
    finally { if(!child.HasExited)child.Kill(true); }
});

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
