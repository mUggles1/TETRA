using System.Text.Json;
using Microsoft.Web.WebView2.Core;

internal sealed partial class TetraWindow
{
    private async void VerifyWindow(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        browser.CoreWebView2.NavigationCompleted -= VerifyWindow;
        if (!args.IsSuccess || windowReport is null)
        {
            if (windowReport is not null) File.WriteAllText(windowReport, "{\"ok\":false}");
            Close();
            return;
        }
        try
        {
            using(var desk=new CodeDesk(Directory.CreateTempSubdirectory("tetra-desk-").FullName)){
                desk.Show(this);
                await desk.CheckAsync();
                desk.Close();
            }
            await browser.ExecuteScriptAsync("document.getElementById('desktopConnections')?.click()");
            string content = "{}";
            for (int attempt = 0; attempt < 25; attempt++)
            {
                await Task.Delay(150);
                content = await browser.ExecuteScriptAsync("""
                    (() => {
                      const result = window.tetraDesktop?.latest;
                      const members = document.querySelectorAll('.node').length;
                      return {
                        ok: Boolean(result?.ok && members === 4 && document.getElementById('connections')?.open),
                        members, connections: result?.connections, cliEnabled: result?.cliEnabled
                      };
                    })()
                    """);
                using var report = JsonDocument.Parse(content);
                if (report.RootElement.ValueKind == JsonValueKind.Object &&
                    report.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean()) break;
            }
            int? captionColor = WindowFrame.ReadCaption(Handle);
            await WaitForUi("document.querySelectorAll('.route-capabilities').length === 4");
            await browser.ExecuteScriptAsync("document.querySelector('.connection-card[data-agent=dsh] .desktop-only').click()");
            await WaitForUi("document.querySelector('.ping-cli-btn[data-agent=dsh]').disabled && window.tetraDesktop.latest.desktopOnly.includes('dsh')");
            await browser.ExecuteScriptAsync("document.querySelector('.connection-card[data-agent=dsh] .desktop-only').click()");
            await WaitForUi("!window.tetraDesktop.latest.desktopOnly.includes('dsh')");
            await browser.ExecuteScriptAsync("""
                document.getElementById('resourceCenter').open=true;
                document.getElementById('costBudget').value='0.01';
                document.getElementById('refreshCosts').click();
                """);
            await WaitForUi("document.querySelectorAll('#costRows label').length===4 && window.tetraCosts.warn('claude') && !window.tetraCosts.warn('codex')");
            await browser.ExecuteScriptAsync("""
                document.getElementById('costBudget').value='';
                document.getElementById('costBudget').dispatchEvent(new Event('change'));
                document.getElementById('resourceCenter').open=false;
                """);
            // 验证桌面连接弹窗的 CLI 超时/模型保存与连通性探活（自检模式不发外部网络请求）
            await browser.ExecuteScriptAsync("""
                document.getElementById('cliTimeoutInput').value = '240';
                const codexModel = document.getElementById('modelInput-codex');
                if (codexModel && !codexModel.disabled) codexModel.value = 'o4-mini';
                document.getElementById('saveCliSettings').click();
                """);
            await WaitForUi("document.getElementById('connectionSettingsStatus')?.textContent.includes('已保存')");
            await browser.ExecuteScriptAsync("""
                const firstPing = Array.from(document.querySelectorAll('.ping-cli-btn')).find(b => !b.disabled);
                if (firstPing) firstPing.click();
                """);
            await WaitForUi("Array.from(document.querySelectorAll('.ping-badge')).some(el => el.dataset.state === 'ok')");
            WindowFrame.CaptureForVerification(this, Path.ChangeExtension(windowReport, ".native.png"));
            using var initialResult = JsonDocument.Parse(content);
            await browser.ExecuteScriptAsync("""
                document.getElementById('connections').close();
                document.addEventListener('tetra-orbit-flow', ({ detail }) => { window.qaOrbitFlow = detail; });
                """);
            await WaitForUi("!document.querySelector('.view-controls') && Boolean(document.querySelector('.node')?.style.transform)");
            await using (var orbitPreview = File.Create(Path.ChangeExtension(windowReport, ".orbit.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, orbitPreview);
            await browser.ExecuteScriptAsync("document.querySelector('[data-member=\"1\"]').click()");
            await WaitForUi("!document.getElementById('panel').hidden && document.querySelector('#panelTitle strong').textContent === '大白龙' && !document.getElementById('panelBadge').hidden && document.getElementById('panelBadge').dataset.kind === 'agent' && document.querySelectorAll('#panelBadge img').length === 1");
            await Task.Delay(760);
            await using (var focusPreview = File.Create(Path.ChangeExtension(windowReport, ".focus.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, focusPreview);
            await browser.ExecuteScriptAsync("document.getElementById('openChat').click()");
            await WaitForUi("!document.getElementById('panelBadge').hidden && document.getElementById('panelBadge').dataset.kind === 'group' && document.querySelectorAll('#panelBadge .panel-badge-mini').length === 4");
            var perf = await browser.ExecuteScriptAsync("""
                (() => {
                    const prior = window.TetraMessageSource;
                    const box = document.getElementById('messages');
                    const rows = Array.from({length:800}, (_,i)=>({from:null,text:'entry-'+i}));
                    function draw(n) {
                        window.TetraMessageSource = () => rows.slice(-n);
                        document.dispatchEvent(new Event('tetra-handoffs-changed'));
                        void box.scrollHeight;
                    }
                    try {
                        const start = performance.now();
                        draw(800);
                        const firstMs = performance.now()-start;
                        const first = box.querySelectorAll('.mine').length;
                        for(let i=0;i<9;i++) box.querySelector('.history-more')?.click();
                        const all = box.querySelectorAll('.mine').length;
                        const t = performance.now();
                        draw(800);
                        const fullMs = performance.now()-t;
                        return {first,all,firstMs,fullMs,ok:first===80 && all===800 &&
                            box.textContent.includes('entry-0') && box.textContent.includes('entry-799')};
                    } finally {
                        draw(0);
                        window.TetraMessageSource = prior;
                        document.dispatchEvent(new Event('tetra-handoffs-changed'));
                    }
                })()
                """);
            File.WriteAllText(Path.ChangeExtension(windowReport, ".perf.json"), perf);
            if (!perf.Contains("\"ok\":true")) throw new IOException("History paging failed: " + perf);
            await Task.Delay(200);
            await using (var groupPreview = File.Create(Path.ChangeExtension(windowReport, ".group.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, groupPreview);
            await browser.ExecuteScriptAsync("document.getElementById('closePanel').click()");
            await WaitForUi("document.getElementById('panel').hidden");
            // 验证右键星球弹出用量浮卡与 Esc 关闭
            await browser.ExecuteScriptAsync("""
                (() => {
                  const node = document.querySelector('[data-member="1"]');
                  const rect = node.getBoundingClientRect();
                  node.dispatchEvent(new MouseEvent('contextmenu', {
                    bubbles: true, cancelable: true, button: 2,
                    clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2
                  }));
                })()
                """);
            await WaitForUi("""
                !document.getElementById('usagePopover').hidden &&
                document.getElementById('usagePopover').textContent.includes('大白龙') &&
                document.querySelectorAll('#usagePopover .usage-quota-item').length === 2 &&
                document.querySelectorAll('#usagePopover .usage-bar-col').length === 7 &&
                document.querySelector('#usagePopover .usage-cost-pill')?.textContent.includes('$1.42')
                """);
            // 顺手验证安全语法高亮器正常产出高亮 token 节点且无 HTML 注入
            await WaitForUi("""
                (() => {
                  const frag = window.TetraHighlight?.highlight('const x = 42; // test', 'js');
                  const box = document.createElement('div');
                  if (frag) box.append(frag);
                  return box.querySelectorAll('.hl-kw').length === 1 && box.querySelectorAll('.hl-num').length === 1 && box.querySelectorAll('.hl-com').length === 1;
                })()
                """);
            await browser.ExecuteScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))");
            await WaitForUi("document.getElementById('usagePopover').hidden");
            await browser.ExecuteScriptAsync("""
                document.getElementById('workspacePicker').click();
                document.getElementById('newProject').click();
                document.getElementById('projectName').value = '星盘项目 · 联调';
                document.querySelector('#projectForm [type="submit"]').click();
                """);
            await WaitForUi("document.getElementById('activeProjectName').textContent === '星盘项目 · 联调'");
            await browser.ExecuteScriptAsync("document.getElementById('chooseProjectFolder').click()");
            await WaitForUi("!document.getElementById('openProjectFolder').hidden");
            await browser.ExecuteScriptAsync("""
                document.getElementById('closeProjects').click();
                document.getElementById('message').value = '@Codex 自动巡检';
                document.getElementById('composer').requestSubmit();
                """);
            await WaitForUi("""
                document.querySelector('#recordsList .desk-record p')?.textContent === '自动巡检' &&
                document.querySelector('#recordsList blockquote')?.textContent === 'CLI 测试回执（只读）' &&
                window.qaOrbitFlow?.from === 1 && window.qaOrbitFlow?.to === 0 &&
                !document.getElementById('resetSession').hidden
                """);
            await browser.ExecuteScriptAsync("document.getElementById('resetSession').click()");
            await WaitForUi("document.getElementById('resetSession').hidden");
            await browser.ExecuteScriptAsync("""
                document.getElementById('message').value = '@Codex @Claude 并行巡检';
                document.getElementById('composer').requestSubmit();
                """);
            await WaitForUi("""
                Array.from(document.querySelectorAll('#recordsList .desk-record p')).filter(el => el.textContent === '并行巡检').length === 2 &&
                document.querySelectorAll('#messages .msg-relay').length >= 2
                """);
            // 验证跨成员非阻塞并发派单（连续给不同成员提交不被全局锁死，完成后无忙碌态残留）
            await browser.ExecuteScriptAsync("""
                document.getElementById('message').value = '@大肥鱼 异步并发 A';
                document.getElementById('composer').requestSubmit();
                document.getElementById('message').value = '@哈基米 异步并发 B';
                document.getElementById('composer').requestSubmit();
                """);
            await WaitForUi("""
                Array.from(document.querySelectorAll('#recordsList .desk-record p')).some(el => el.textContent === '异步并发 A') &&
                Array.from(document.querySelectorAll('#recordsList .desk-record p')).some(el => el.textContent === '异步并发 B') &&
                document.querySelectorAll('.node.is-busy').length === 0 &&
                !document.querySelector('#composer .send').disabled
                """);
            await browser.ExecuteScriptAsync("""
                window.qaOldConfirm = window.confirm;
                window.confirm = () => true;
                document.getElementById('openTaskCenter').click();
                document.querySelector('#taskCenter form input').value = 'QUEUED_CLI_PROBE';
                document.querySelector('#taskCenter form').requestSubmit();
                """);
            await WaitForUi("document.querySelector('#taskCenter article[data-state=排队中]')?.textContent.includes('执行此任务')");
            await browser.ExecuteScriptAsync("Array.from(document.querySelectorAll('#taskCenter article button')).find(b=>b.textContent==='执行此任务').click()");
            await WaitForUi("Array.from(document.querySelectorAll('#taskCenter article[data-state=已完成]')).some(c=>c.textContent.includes('QUEUED_CLI_PROBE')) && !document.querySelector('#taskCenter article[data-state=排队中]')");
            await browser.ExecuteScriptAsync("document.getElementById('taskCenter').close(); window.confirm = window.qaOldConfirm;");
            // 验证 CLI 失败状态落盘、错误气泡展示、失败徽章与一键重试闭环
            await browser.ExecuteScriptAsync("""
                document.getElementById('message').value = '@大白龙 模拟失败';
                document.getElementById('composer').requestSubmit();
                """);
            await WaitForUi("""
                document.querySelector('#messages .message.is-error .msg-retry') !== null &&
                document.querySelector('#recordsList .record-state')?.dataset.state === 'failed'
                """);
            await browser.ExecuteScriptAsync("document.querySelector('#messages .message.is-error .msg-retry').click()");
            await WaitForUi("document.querySelectorAll('#recordsList .record-state[data-state=\"failed\"]').length === 2");
            await browser.ExecuteScriptAsync("document.querySelector('#messages .msg-relay').click()");
            await WaitForUi("document.getElementById('message').value.startsWith('@') && document.getElementById('message').value.includes('回执]')");
            await VerifyFunFeaturesFlow();
            await VerifyPipelineFlow();
            await browser.ExecuteScriptAsync("""
                document.getElementById('executionMode').value = 'app';
                document.getElementById('executionMode').dispatchEvent(new Event('change'));
                document.getElementById('closePanel').click();
                document.getElementById('message').value = '@Codex 镜头 A+B & 光线';
                document.getElementById('composer').requestSubmit();
                """);
            await WaitForUi("""
                document.querySelector('#recordsList .desk-record p')?.textContent === '镜头 A+B & 光线' &&
                document.querySelector('#recordsList .record-state')?.dataset.state === 'pending' &&
                window.qaOrbitFlow?.from === 0 && window.qaOrbitFlow?.to === 1
                """);
            await Task.Delay(350);
            await using (var flowPreview = File.Create(Path.ChangeExtension(windowReport, ".flow.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, flowPreview);
            await browser.ExecuteScriptAsync("""
                document.getElementById('message').value = '项目独立草稿';
                document.getElementById('openTasks').click();
                document.getElementById('openTaskCenter').click();
                document.querySelector('#taskCenter form input').value = 'TETRA_QUEUE_TEST';
                document.querySelector('#taskCenter form').requestSubmit();
                """);
        await WaitForUi("document.querySelector('#taskCenter article[data-state=排队中]')?.textContent.includes('TETRA_QUEUE_TEST')");
        await browser.ExecuteScriptAsync("document.querySelector('#taskCenter article[data-state=排队中] button:last-child').click()");
        await WaitForUi("!document.querySelector('#taskCenter article[data-state=排队中]')");
        await browser.ExecuteScriptAsync("""
                document.getElementById('taskCenter').close();
                document.querySelector('#recordsList .mark-sent').click();
                """);
            await WaitForUi("document.querySelector('#recordsList .record-state')?.dataset.state === 'sent'");
            await browser.ExecuteScriptAsync("""
                document.querySelector('#recordsList button').click();
                document.querySelector('.receipt-input').value = '已收到测试文本';
                document.querySelector('#recordsList button').click();
                """);
            await WaitForUi("""
                document.querySelector('#recordsList blockquote')?.textContent === '已收到测试文本' &&
                window.qaOrbitFlow?.from === 1 && window.qaOrbitFlow?.to === 0
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('closeProjects').click();
                document.getElementById('openChat').click();
                """);
            await WaitForUi("""
                Array.from(document.querySelectorAll('#messages .mine p')).some(el => el.textContent === '镜头 A+B & 光线') &&
                Array.from(document.querySelectorAll('#messages .message:not(.mine) p')).some(el => el.textContent === '已收到测试文本') &&
                Array.from(document.querySelectorAll('#messages .message:not(.mine) p')).some(el => el.textContent === 'CLI 测试回执（只读）')
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('orbitMode').click();
                document.getElementById('workspacePicker').click();
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('projectSelect').value = 'general';
                document.getElementById('projectSelect').dispatchEvent(new Event('change'));
                """);
            await WaitForUi("""
                document.getElementById('activeProjectName').textContent === '我的工作区' &&
                document.getElementById('message').value === '' &&
                document.querySelectorAll('#recordsList .desk-record').length === 1 &&
                document.querySelector('#recordsList .desk-record p')?.textContent === '旧版交接记录' &&
                document.querySelector('#recordsList blockquote')?.textContent === '旧回执'
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('projectSelect').selectedIndex = 1;
                document.getElementById('projectSelect').dispatchEvent(new Event('change'));
                """);
            await WaitForUi("""
                document.getElementById('message').value === '项目独立草稿' &&
                document.querySelector('#recordsList blockquote')?.textContent === '已收到测试文本' &&
                !document.getElementById('openProjectFolder').hidden
                """);
            browser.CoreWebView2.Reload();
            await WaitForUi("""
                document.getElementById('message')?.value === '' &&
                document.getElementById('activeProjectName').textContent === '星盘项目 · 联调' &&
                document.querySelector('#recordsList blockquote')?.textContent === '已收到测试文本' &&
                JSON.parse(localStorage.getItem('tetra-desktop-handoffs-v1'))[0]?.receipt === '旧回执'
                """);
            await browser.ExecuteScriptAsync("document.getElementById('workspacePicker').click()");
            // 验证交接记录搜索过滤与一键重发
            await browser.ExecuteScriptAsync("""
                document.getElementById('recordSearch').value = '镜头 A+B';
                document.getElementById('recordSearch').dispatchEvent(new Event('input'));
                """);
            await WaitForUi("document.querySelectorAll('#recordsList .desk-record').length === 1 && document.getElementById('recordsCount').textContent.includes('匹配 1 /')");
            await browser.ExecuteScriptAsync("document.querySelector('#recordsList .record-resend').click()");
            await WaitForUi("document.getElementById('projectDialog')?.open === false && document.getElementById('message').value === '@大白龙 镜头 A+B & 光线'");
            await browser.ExecuteScriptAsync("""
                document.getElementById('workspacePicker').click();
                document.getElementById('recordSearch').value = '';
                document.getElementById('recordSearch').dispatchEvent(new Event('input'));
                """);
            await WaitForUi("document.querySelectorAll('#recordsList .desk-record').length >= 3");
            await using (var png = File.Create(Path.ChangeExtension(windowReport, ".png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
            if (gitFixture is not null)
            {
                await VerifyGitPane(gitFixture);
                await using var gitPreview = File.Create(Path.ChangeExtension(windowReport, ".git.png"));
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, gitPreview);
                // 验证「规则与 MCP」面板：三份共享规则同步与 MCP 脱敏巡检渲染
                await browser.ExecuteScriptAsync("document.getElementById('projectRulesTab').click()");
                await WaitForUi("!document.getElementById('projectRules').hidden && document.querySelectorAll('#mcpGrid .mcp-card').length === 4");
                await browser.ExecuteScriptAsync("""
                    const mem=document.getElementById('projectMemory');
                    mem.open=true;
                    const pick=mem.querySelector('input[type=file]');
                    const files=new DataTransfer();
                    files.items.add(new File(['# TETRA_MEMORY_SNAPSHOT'], 'test.md'));
                    pick.files=files.files;
                    pick.dispatchEvent(new Event('change'));
                    """);
                await WaitForUi("document.querySelector('#projectMemory pre')?.textContent.includes('TETRA_MEMORY_SNAPSHOT')");
                await browser.ExecuteScriptAsync("""
                    const q=document.querySelector('#projectMemory input[type=search]');
                    q.value='NONEXISTENT';q.dispatchEvent(new Event('input'));
                    """);
                await WaitForUi("!document.querySelector('#projectMemory pre')");
                await browser.ExecuteScriptAsync("""
                    document.getElementById('projectMemory').open=false;
                    document.getElementById('rulesEditor').value = '# TETRA 共享规范\n- 全程简体中文';
                    document.getElementById('rulesSyncBtn').click();
                    """);
                await WaitForUi("document.querySelectorAll('#ruleFilesBar .rule-chip[data-state=\"synced\"]').length === 3");
                // 验证第二阶段隔离竞技完整闭环（多 Worktree 写入、统一测试、并排 Diff、指定评审、用户确认采纳、安全回滚、安全清理）
                await VerifyArenaWorkbenchFlow(gitFixture);
                await VerifyWorkflowChecks(gitFixture);
                await VerifyWorkflowLoop(gitFixture);
                await VerifyIndependentTests(gitFixture);
                await VerifyTaskCenterRefresh();
                await VerifyDevelopmentPlan();
                await VerifyDevelopmentQueue();
                await VerifyRestartRecovery();
                await VerifyParallelSchedule();
                await VerifyWorktreeIsolation();
                await VerifyBatchIntegration();
            }
            // 验证项目重命名、交接记录删除与非默认项目删除
            await browser.ExecuteScriptAsync("""
                window.confirm = () => true;
                if (!document.getElementById('projectDialog').open) document.getElementById('workspacePicker').click();
                document.getElementById('projectTasksTab').click();
                document.getElementById('newProject').click();
                document.getElementById('projectName').value = '临时项目';
                document.querySelector('#projectForm [type="submit"]').click();
                """);
            await WaitForUi("document.getElementById('activeProjectName').textContent === '临时项目' && !document.getElementById('deleteProject').hidden");
            await browser.ExecuteScriptAsync("""
                document.getElementById('renameProject').click();
                document.getElementById('projectName').value = '已改名项目';
                document.querySelector('#projectForm [type="submit"]').click();
                """);
            await WaitForUi("document.getElementById('activeProjectName').textContent === '已改名项目'");
            // A WebView reload resets its JS sequence while the native window lives on.
            browser.CoreWebView2.Reload();
            await WaitForUi("window.tetraDesktop && document.getElementById('activeProjectName').textContent === '已改名项目' && document.getElementById('workspaceCapacity').textContent.includes('MiB')");
            await browser.ExecuteScriptAsync("window.confirm = () => true; document.getElementById('openTasks').click(); document.getElementById('deleteProject').click()");
            await WaitForUi("document.getElementById('activeProjectName').textContent === '我的工作区' && document.getElementById('deleteProject').hidden");
            await browser.ExecuteScriptAsync("window.tetraDesktop.request('workspaceLoad').then(r => window.qaDeleteSaved = r.ok && r.found && !r.data.includes('已改名项目'))");
            await WaitForUi("window.qaDeleteSaved === true");
            await browser.ExecuteScriptAsync("document.querySelector('#recordsList .record-delete').click()");
            await WaitForUi("document.querySelectorAll('#recordsList .desk-record').length === 0");
            var summary = initialResult.RootElement;
            bool ready = summary.ValueKind == JsonValueKind.Object &&
                summary.TryGetProperty("ok", out var initialOk) && initialOk.GetBoolean();
            File.WriteAllText(windowReport, JsonSerializer.Serialize(new
            {
                ok = ready && darkFrameApplied,
                nativeWindow = ready,
                darkFrameApplied,
                captionColor,
                draftBridge = true,
                orbitTransfer = true,
                planetFocus = true,
                manualReceipt = true,
                projectFolder = true,
                projectIsolation = true,
                legacyMigration = true,
                savedAfterReload = true,
                handoffSidebar = true,
                funFeatures = true,
                pipelineFlow = true,
                workflowChecks = gitFixture is not null,
                workflowLoop = gitFixture is not null,
                independentTests = gitFixture is not null,
                taskCenterRefresh = gitFixture is not null,
                developmentPlan = gitFixture is not null,
                developmentQueue = gitFixture is not null,
                restartRecovery = gitFixture is not null,
                parallelSchedule = gitFixture is not null,
                worktreeIsolation = gitFixture is not null,
                batchIntegration = gitFixture is not null,
                arenaWorkbench = gitFixture is not null,
                gitView = gitFixture is not null,
                registration = summary
            }, JsonFormat));
        }
        catch (Exception ex)
        {
            AppLog.Error("VerifyWindow", "窗口自检失败", ex);
            File.WriteAllText(windowReport, JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
        }
        Close();
    }

    private async Task VerifyFunFeaturesFlow()
    {
        // 1. 验证星盘名牌不再显示「待命」，而是常驻各自职位
        await WaitForUi("""
            Array.from(document.querySelectorAll('.node small')).every(el => !el.textContent.includes('待命')) &&
            document.querySelector('[data-member="1"] small')?.textContent.includes('主力执行') &&
            document.querySelector('[data-member="2"] small')?.textContent.includes('深度分析') &&
            document.querySelector('[data-member="3"] small')?.textContent.includes('架构审查')
            """);

        // 2. 验证真实星座连线开关（顶栏按钮）
        await browser.ExecuteScriptAsync("document.getElementById('toggleSky').click()");
        await WaitForUi("window.tetraOrbitControl?.constellations === true && document.getElementById('toggleSky').classList.contains('is-active')");
        await browser.ExecuteScriptAsync("document.getElementById('toggleSky').click()");
        await WaitForUi("window.tetraOrbitControl?.constellations === false");

        // 2.5 验证大白龙专属小卫星 Dot：点击打开侧栏专属 Dot 对话页并走本地 ChatGPT 桌面草稿交接
        await WaitForUi("window.tetraOrbitControl?.projectedDot !== null && window.tetraOrbitControl.projectedDot.clickable === true");
        await browser.ExecuteScriptAsync("""
            (() => {
              const dot = window.tetraOrbitControl.projectedDot;
              const canvas = document.getElementById('orbit');
              canvas.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, isPrimary: true, button: 0, pointerId: 91, clientX: dot.x, clientY: dot.y }));
              window.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, isPrimary: true, button: 0, pointerId: 91, clientX: dot.x, clientY: dot.y }));
            })()
            """);
        await WaitForUi("""
            document.getElementById('workspace').classList.contains('is-dot-chat') &&
            document.getElementById('panelBadge')?.dataset.kind === 'dot' &&
            document.querySelector('#panelTitle strong')?.textContent === 'Dot'
            """);
        await browser.ExecuteScriptAsync("""
            (() => {
              const ed = document.getElementById('message');
              ed.value = 'Dot 本地交接测试';
              document.getElementById('composer').requestSubmit();
            })()
            """);
        await WaitForUi("""
            document.getElementById('messages').textContent.includes('Dot 本地交接测试') &&
            document.getElementById('messages').textContent.includes('交给 Dot') &&
            document.getElementById('message').value === ''
            """);
        await browser.ExecuteScriptAsync("document.getElementById('orbitMode').click()");
        await WaitForUi("!document.getElementById('workspace').classList.contains('is-dot-chat')");

        // 3. 验证「AI 娘档案与战绩」可切换页面（4 张立绘卡 + 勋章 + 编辑职位实时同步星盘）
        await browser.ExecuteScriptAsync("document.getElementById('openRoster').click()");
        await WaitForUi("""
            !document.getElementById('rosterView').hidden &&
            document.querySelectorAll('#rosterView .roster-card').length === 4 &&
            document.querySelectorAll('#rosterView .roster-portrait').length === 4 &&
            document.querySelectorAll('#rosterView .roster-badge').length >= 4
            """);
        await Task.Delay(250);
        await using (var rosterPreview = File.Create(Path.ChangeExtension(windowReport!, ".roster.png")))
            await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, rosterPreview);
        await browser.ExecuteScriptAsync("""
            document.querySelector('#rosterView .roster-card[data-agent="codex"] .roster-edit-btn').click();
            const firstInput = document.querySelector('#rosterView .roster-edit-form input');
            firstInput.value = '首席码龙';
            document.querySelector('#rosterView .roster-edit-form [type="submit"]').click();
            """);
        await WaitForUi("document.querySelector('[data-member=\"1\"] small')?.textContent.includes('首席码龙')");
        // 恢复默认职位保持页面清爽
        await browser.ExecuteScriptAsync("""
            document.querySelector('#rosterView .roster-card[data-agent="codex"] .roster-edit-btn').click();
            document.querySelector('#rosterView .roster-edit-form .roster-reset-btn').click();
            document.getElementById('orbitMode').click();
            """);
        await WaitForUi("document.querySelector('[data-member=\"1\"] small')?.textContent.includes('主力执行')");

        // 4. 验证斜杠快捷指令面板（/meteor 彩蛋 + /debate 唤起四体圆桌辩论与投票汇总）
        await browser.ExecuteScriptAsync("""
            (() => {
              const ed = document.getElementById('message');
              ed.value = '/meteor';
              ed.dispatchEvent(new Event('input'));
            })()
            """);
        await WaitForUi("!document.getElementById('slashMenu').hidden && document.querySelector('#slashMenu .slash-item[data-cmd=\"/meteor\"]') !== null");
        await browser.ExecuteScriptAsync("document.querySelector('#slashMenu .slash-item[data-cmd=\"/meteor\"]').dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))");
        await WaitForUi("document.getElementById('slashMenu').hidden && document.getElementById('message').value === ''");

        await browser.ExecuteScriptAsync("""
            (() => {
              const ed = document.getElementById('message');
              ed.value = '/debate 选型测试议题';
              ed.dispatchEvent(new Event('input'));
            })()
            """);
        await WaitForUi("!document.getElementById('slashMenu').hidden && document.querySelector('#slashMenu .slash-item[data-cmd=\"/debate\"]') !== null");
        await browser.ExecuteScriptAsync("document.querySelector('#slashMenu .slash-item[data-cmd=\"/debate\"]').dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))");
        await WaitForUi("document.getElementById('debateDialog')?.open === true && document.getElementById('debateTopic').value === '选型测试议题'");
        await browser.ExecuteScriptAsync("document.getElementById('debateStart').click()");
        await WaitForUi("""
            window.tetraDebate?.session?.status === 'completed' &&
            document.querySelectorAll('#debateBoard .debate-card').length === 4 &&
            document.getElementById('debateTally')?.textContent.includes('赞成 2') &&
            document.getElementById('debateTally')?.textContent.includes('反对 1') &&
            document.getElementById('debateTally')?.textContent.includes('保留 1') &&
            document.getElementById('debateToPipeline') !== null &&
            document.getElementById('debateToArena') !== null
            """);
        await browser.ExecuteScriptAsync("document.getElementById('closeDebate').click()");
        await WaitForUi("document.getElementById('debateDialog')?.open === false");
    }

    private async Task VerifyPipelineFlow()
    {
        // 1. 打开可配置接力流水线，配置自定义成员次序（大肥鱼 -> 大白龙 -> 大小姐）与每步指令，并在第 2 步注入单次受控失败
        await browser.ExecuteScriptAsync("""
            document.getElementById('openPipeline').click();
            document.querySelector('.pipeline-preset-btn[data-preset="debugFix"]').click();
            """);
        await WaitForUi("document.getElementById('pipelineDialog')?.open === true && document.querySelectorAll('#pipelineStepsConfig .pipeline-step-config').length === 3");

        // 调整顺序测试：下移第 1 步再上移恢复，确认排序控件生效，并设置每步指令
        await browser.ExecuteScriptAsync("""
            document.querySelector('#pipelineStepsConfig .pipeline-step-config[data-index="0"] .pipeline-move-down').click();
            document.querySelector('#pipelineStepsConfig .pipeline-step-config[data-index="1"] .pipeline-move-up').click();
            const rows = document.querySelectorAll('#pipelineStepsConfig .pipeline-step-config');
            rows[0].querySelector('.pipeline-step-instruction').value = '第1步根因分析指令';
            rows[0].querySelector('.pipeline-step-instruction').dispatchEvent(new Event('input'));
            rows[1].querySelector('.pipeline-step-instruction').value = '第2步修复指令 [MOCK_FAIL_ONCE:pipe-e2e-step2]';
            rows[1].querySelector('.pipeline-step-instruction').dispatchEvent(new Event('input'));
            rows[2].querySelector('.pipeline-step-instruction').value = '第3步审查指令';
            rows[2].querySelector('.pipeline-step-instruction').dispatchEvent(new Event('input'));
            document.getElementById('pipelineHandoffMode').value = 'auto';
            document.getElementById('pipelineHandoffMode').dispatchEvent(new Event('change'));
            document.getElementById('pipelineTask').value = '端到端验证可配置流水线';
            document.getElementById('pipelineStart').click();
            """);
        // 第 1 步自动完成，第 2 步首次受控失败并出现原地重试按钮
        await WaitForUi("""
            window.tetraPipeline?.activeRun?.status === 'failed' &&
            document.querySelector('#pipelineRunPanel .pipeline-run-card[data-step-index="0"]')?.dataset.state === 'done' &&
            document.querySelector('#pipelineRunPanel .pipeline-run-card[data-step-index="1"]')?.dataset.state === 'failed' &&
            document.querySelector('#pipelineRunPanel .pipeline-retry-step') !== null
            """);

        // 原地重试第 2 步 -> 自动推进第 3 步 -> 验证完整上下文从第 1、2 步贯通到第 3 步
        await browser.ExecuteScriptAsync("document.querySelector('#pipelineRunPanel .pipeline-retry-step').click()");
        await WaitForUi("""
            window.tetraPipeline?.activeRun?.status === 'completed' &&
            document.querySelector('#pipelineRunPanel .pipeline-run-card[data-step-index="2"] .pipeline-card-output')?.textContent.includes('CTX_STEP_1:dsh,CTX_STEP_2:codex')
            """);

        // 2. 验证手动交接模式 + 人工交接补充说明
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineReset').click();
            document.querySelector('.pipeline-preset-btn[data-preset="devReview"]').click();
            document.getElementById('pipelineHandoffMode').value = 'manual';
            document.getElementById('pipelineHandoffMode').dispatchEvent(new Event('change'));
            document.getElementById('pipelineTask').value = '手动交接端到端验证';
            document.getElementById('pipelineStart').click();
            """);
        await WaitForUi("window.tetraPipeline?.activeRun?.status === 'waiting_handoff' && document.getElementById('pipelineContinue') !== null");
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineHandoffNote').value = '请重点核查手动交接补充';
            document.getElementById('pipelineContinue').click();
            """);
        await WaitForUi("""
            window.tetraPipeline?.activeRun?.status === 'completed' &&
            document.querySelector('#pipelineRunPanel .pipeline-run-card[data-step-index="1"] .pipeline-card-output')?.textContent.includes('请重点核查手动交接补充')
            """);

        // 3. 验证运行中途取消（[MOCK_SLOW]）
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineReset').click();
            document.getElementById('pipelineHandoffMode').value = 'auto';
            document.getElementById('pipelineHandoffMode').dispatchEvent(new Event('change'));
            document.getElementById('pipelineTask').value = '中途取消验证 [MOCK_SLOW]';
            document.getElementById('pipelineStart').click();
            """);
        await WaitForUi("window.tetraPipeline?.activeRun?.status === 'running' && !document.getElementById('pipelineCancel').hidden");
        await browser.ExecuteScriptAsync("document.getElementById('pipelineCancel').click()");
        await WaitForUi("""
            window.tetraPipeline?.activeRun?.status === 'cancelled' &&
            document.querySelector('#pipelineRunPanel .pipeline-run-card[data-step-index="0"]')?.dataset.state === 'cancelled' &&
            document.querySelector('#pipelineRunPanel .pipeline-run-card[data-step-index="1"]')?.dataset.state === 'pending'
            """);

        // 4. 验证桌面 App 模式下的接力流水线（双模式兼容）
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineReset').click();
            document.getElementById('executionMode').value = 'app';
            document.getElementById('executionMode').dispatchEvent(new Event('change'));
            document.getElementById('pipelineHandoffMode').value = 'auto';
            document.getElementById('pipelineHandoffMode').dispatchEvent(new Event('change'));
            document.getElementById('pipelineTask').value = '长'.repeat(3990) + '任务末尾';
            document.getElementById('pipelineStart').click();
            """);
        await WaitForUi("""
            window.tetraPipeline?.activeRun?.status === 'failed' &&
            window.tetraPipeline.activeRun.steps[0].sentPrompt === '' &&
            !window.tetraPipeline.activeRun.steps[0].itemId &&
            document.getElementById('pipelineStatus').textContent.includes('超过 3900')
            """);
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineReset').click();
            document.getElementById('pipelineTask').value = '桌面双模式流水线测试';
            document.getElementById('pipelineStart').click();
            """);
        await WaitForUi("window.tetraPipeline?.activeRun?.status === 'waiting_receipt' && document.getElementById('pipelineManualReceipt') !== null");
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineManualReceipt').value = '桌面手工第1步完整输出_APP_CTX_1' + '甲😀'.repeat(2000) + '_APP_TAIL';
            document.getElementById('pipelineSubmitReceipt').click();
            """);
        await WaitForUi("""
            window.tetraPipeline?.activeRun?.status === 'waiting_receipt' &&
            window.tetraPipeline?.activeRun?.currentIndex === 1 &&
            window.tetraPipeline.activeRun.steps[1].sentPrompt.length <= 3900 &&
            window.tetraPipeline.activeRun.steps[1].sentPrompt.includes('桌面手工第1步完整输出_APP_CTX_1') &&
            window.tetraPipeline.activeRun.steps[1].sentPrompt.includes('_APP_TAIL') &&
            window.tetraPipeline.activeRun.steps[1].sentPrompt.includes('[已省略]') &&
            window.tetraPipeline.activeRun.steps[1].sentPrompt.includes(window.tetraPipeline.activeRun.steps[1].instruction) &&
            window.tetraPipeline.activeRun.steps[1].sentPrompt.endsWith('供后续交接或最终汇总使用。')
            """);
        browser.CoreWebView2.Reload();
        await WaitForUi("window.tetraPipeline?.activeRun?.restored && window.tetraPipeline.activeRun.status === 'waiting_receipt' && window.tetraPipeline.activeRun.steps[0].output.endsWith('_APP_TAIL')");
        await browser.ExecuteScriptAsync("document.addEventListener('tetra-orbit-flow', ({detail}) => { window.qaOrbitFlow = detail; }); window.tetraPipeline.open()");
        await WaitForUi("document.getElementById('pipelineManualReceipt') !== null");
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineManualReceipt').value = '桌面手工第2步完成';
            document.getElementById('pipelineSubmitReceipt').click();
            """);
        await WaitForUi("window.tetraPipeline?.activeRun?.status === 'completed'");

        // 恢复默认 CLI 模式并关闭流水线弹窗
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineReset').click();
            document.getElementById('executionMode').value = 'cli';
            document.getElementById('executionMode').dispatchEvent(new Event('change'));
            document.getElementById('pipelineTask').value='分析界面；评估性能';
            document.getElementById('autoTeam').click();
            """);
        await WaitForUi("window.tetraPipeline.config.steps.length===4 && window.tetraPipeline.config.steps.every(s=>s.readOnly)");
        await browser.ExecuteScriptAsync("""
            document.getElementById('flowName').value='QA FLOW';
            document.getElementById('saveFlow').click();
            """);
        await WaitForUi("document.getElementById('flowTemplates').selectedOptions[0]?.textContent==='QA FLOW'");
        await browser.ExecuteScriptAsync("""
            const nodes=document.querySelectorAll('.flow-node');
            const dataTransfer=new DataTransfer();
            nodes[0].dispatchEvent(new DragEvent('dragstart',{dataTransfer}));
            nodes[1].dispatchEvent(new DragEvent('drop',{dataTransfer}));
            """);
        await WaitForUi("window.tetraPipeline.config.steps[0].agent==='codex'");
        await browser.ExecuteScriptAsync("document.getElementById('loadFlow').click()");
        await WaitForUi("window.tetraPipeline.config.steps[0].agent==='claude'");
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineHandoffMode').value='auto';
            document.getElementById('pipelineStart').click();
            """);
        await WaitForUi("window.tetraPipeline.activeRun?.status==='completed' && window.tetraPipeline.activeRun.steps[3].sentPrompt.includes('CTX_STEP_3')");
        await browser.ExecuteScriptAsync("""
            document.getElementById('pipelineReset').click();
            document.getElementById('closePipeline').click();
            """);
        await WaitForUi("document.getElementById('pipelineDialog')?.open === false");
    }

    private async Task VerifyArenaWorkbenchFlow(string fixture)
    {
        // 1. 勾选隔离竞技向双成员派单，受控模拟成员分别向独立 Worktree 写入差异方案
        await browser.ExecuteScriptAsync("""
            window.confirm = () => true;
            document.getElementById('closeProjects').click();
            document.getElementById('executionMode').value = 'cli';
            document.getElementById('executionMode').dispatchEvent(new Event('change'));
            document.getElementById('arenaWorktrees').checked = true;
            document.getElementById('message').value = '@Codex @Claude [MOCK_ARENA_WRITE] 竞技闭环对比测试';
            document.getElementById('composer').requestSubmit();
            """);
        await WaitForUi("""
            document.querySelectorAll('#messages .msg-diff').length >= 2 &&
            window.tetraArena?.current?.slots?.length === 2 &&
            window.tetraArena.current.slots.every(s => s.ok === true)
            """);

        // 保留既有查看 Diff 直达隔离分支校验，并切回主工作区避免干扰后续清理
        await browser.ExecuteScriptAsync("document.querySelector('#messages .msg-diff').click()");
        await WaitForUi("!document.getElementById('projectGit').hidden && document.getElementById('gitSummary').textContent.includes('tetra/arena-') && document.getElementById('desktopGit').classList.contains('is-worktree')");
        await SetGitSelect("gitWorktree", fixture);
        await WaitForUi("document.getElementById('gitSummary').textContent.endsWith('main') && !document.getElementById('desktopGit').classList.contains('is-worktree')");
        await browser.ExecuteScriptAsync("document.getElementById('remoteTools').open=true;document.querySelector('[data-remote=history]').click()");
        await WaitForUi("document.getElementById('remoteOutput').textContent.includes('Fixture')");
        await browser.ExecuteScriptAsync("document.getElementById('remoteTools').open=false");
        await browser.ExecuteScriptAsync("""
            document.getElementById('closeProjects').click();
            document.getElementById('arenaWorktrees').checked = false;
            document.getElementById('openArena').click();
            """);
        await WaitForUi("document.getElementById('arenaDialog')?.open === true && document.querySelectorAll('#arenaSlotsGrid .arena-slot-card').length === 2");

        // 2. 统一运行真实本机测试命令（大白龙通过、大小姐失败）
        await browser.ExecuteScriptAsync("""
            document.getElementById('arenaTestCommand').value = 'findstr /C:"PASS_SOLUTION_CODEX" arena_solution.txt';
            document.getElementById('arenaRunTestsBtn').click();
            """);
        await WaitForUi("""
            document.querySelector('#arenaSlotsGrid .arena-slot-card[data-agent="codex"] .arena-test-badge')?.dataset.state === 'received' &&
            document.querySelector('#arenaSlotsGrid .arena-slot-card[data-agent="claude"] .arena-test-badge')?.dataset.state === 'failed'
            """);

        // 3. 刷新并验证双栏并排 Diff
        await browser.ExecuteScriptAsync("document.getElementById('arenaRefreshDiffBtn').click()");
        await WaitForUi("""
            document.getElementById('arenaLeftDiff')?.textContent.includes('PASS_SOLUTION_CODEX') &&
            document.getElementById('arenaRightDiff')?.textContent.includes('FAIL_SOLUTION_CLAUDE')
            """);

        // 4. 指定评审成员（哈基米）汇总评审测试结果与并排 Diff
        await browser.ExecuteScriptAsync("""
            document.getElementById('arenaReviewer').value = 'gemini';
            document.getElementById('arenaReviewFocus').value = '核查统一测试与最小改动';
            document.getElementById('arenaRunReviewBtn').click();
            """);
        await WaitForUi("document.getElementById('arenaReviewOutput')?.textContent.includes('建议采纳大白龙方案')");

        // 5. 用户确认采纳大白龙方案 -> 验证主临时仓库真实落盘 arena_solution.txt
        await browser.ExecuteScriptAsync("document.querySelector('#arenaSlotsGrid .arena-adopt-btn[data-agent=\"codex\"]').click()");
        await WaitForUi("!document.getElementById('arenaAdoptionBar').hidden && document.getElementById('arenaAdoptionBar').dataset.state === 'adopted'");
        string adoptedFile = Path.Combine(fixture, "arena_solution.txt");
        if (!File.Exists(adoptedFile) || !File.ReadAllText(adoptedFile).Contains("PASS_SOLUTION_CODEX"))
            throw new IOException("Adopted arena solution file was not applied to main worktree.");

        // 6. 安全回滚采纳 -> 验证主临时仓库移除 arena_solution.txt 且还原原有 working line
        await browser.ExecuteScriptAsync("document.getElementById('arenaRollbackBtn').click()");
        await WaitForUi("document.getElementById('arenaAdoptionBar').dataset.state === 'rolledback'");
        if (File.Exists(adoptedFile))
            throw new IOException("Arena rollback failed to remove adopted file.");
        if (!File.ReadAllText(Path.Combine(fixture, "镜头.md")).Contains("working line"))
            throw new IOException("Arena rollback failed to restore pre-existing working tree changes.");

        // 7. 安全清理本次竞技 Worktree 与 tetra/arena-* 分支
        await browser.ExecuteScriptAsync("""
            document.getElementById('arenaForceCleanup').checked = true;
            document.getElementById('arenaCleanupBtn').click();
            """);
        await WaitForUi("Boolean(window.tetraArena?.current?.cleanedAt)");
        string arenaParent = GitProjectBridge.GetArenaParentDirectory(fixture);
        if (Directory.Exists(arenaParent) && Directory.EnumerateFileSystemEntries(arenaParent).Any())
            throw new IOException("Arena cleanup left residual worktree entries.");

        await browser.ExecuteScriptAsync("document.getElementById('closeArena').click()");
        await WaitForUi("document.getElementById('arenaDialog')?.open === false");
    }

    private async Task VerifyGitPane(string fixture)
    {
        await browser.ExecuteScriptAsync("""
            window.confirm = () => true;
            document.getElementById('closeProjects').click();
            document.getElementById('desktopGit').click();
            """);
        await WaitForUi("!document.getElementById('gitDetails').hidden && document.querySelectorAll('#gitFiles button').length === 2");
        string editorFile = Path.Combine(fixture, "外部编辑.txt");
        File.WriteAllText(editorFile, "Created by an external editor");
        NotifyActivation();
        await WaitForUi("document.querySelector('#gitFiles [data-path=\"外部编辑.txt\"]') !== null");
        File.Delete(editorFile);
        NotifyActivation();
        await WaitForUi("document.querySelectorAll('#gitFiles button').length === 2");
        await browser.ExecuteScriptAsync("document.querySelector('#gitFiles [data-path=\"镜头.md\"]').click()");
        await WaitForUi("document.getElementById('gitDiff').textContent.includes('+staged line')");
        await SetGitSelect("gitDiffMode", "unstaged");
        await WaitForUi("document.getElementById('gitDiff').textContent.includes('+working line')");
        await browser.ExecuteScriptAsync("document.querySelector('#gitFiles [data-path=\"新增 [草稿].txt\"]').click()");
        await WaitForUi("document.getElementById('gitDiff').textContent.includes('+未跟踪的镜头说明')");
        await SetGitSelect("gitBranch", "feature/conflict");
        await browser.ExecuteScriptAsync("document.getElementById('gitSwitch').click()");
        await WaitForUi("document.getElementById('gitNotice').textContent.includes('would be overwritten') && !document.getElementById('gitControls').disabled");
        await browser.ExecuteScriptAsync("document.getElementById('gitDeleteBranch').click()");
        await WaitForUi("document.getElementById('gitNotice').textContent.includes('尚未合并') && !document.getElementById('gitControls').disabled");

        await browser.ExecuteScriptAsync("""
            document.getElementById('gitBranchName').value = 'tetra/feature';
            document.getElementById('gitCreateBranch').click();
            """);
        await WaitForUi("document.querySelector('#gitBranch option[value=\"tetra/feature\"]') !== null && !document.getElementById('gitControls').disabled");
        await SetGitSelect("gitBranch", "tetra/feature");
        await browser.ExecuteScriptAsync("""
            document.getElementById('gitBranchName').value = 'tetra/review';
            document.getElementById('gitRenameBranch').click();
            document.getElementById('gitWorktreeForm').open = true;
            """);
        await WaitForUi("document.querySelector('#gitBranch option[value=\"tetra/review\"]') !== null && !document.getElementById('gitControls').disabled");
        await browser.ExecuteScriptAsync("document.getElementById('gitChooseParent').click()");
        await WaitForUi("document.getElementById('gitParent').textContent !== '未选择上级目录'");
        await SetGitSelect("gitBase", "tetra/review");
        await browser.ExecuteScriptAsync("""
            document.getElementById('gitWorktreeName').value = 'review-copy';
            document.getElementById('gitAddWorktree').click();
            """);
        await WaitForUi("document.getElementById('gitSummary').textContent.endsWith('tetra/review') && !document.getElementById('gitControls').disabled");
        await SetGitSelect("gitBranch", "feature/conflict");
        await browser.ExecuteScriptAsync("document.getElementById('gitSwitch').click()");
        await WaitForUi("document.getElementById('gitSummary').textContent.endsWith('feature/conflict') && !document.getElementById('gitControls').disabled");
        await SetGitSelect("gitCompareBase", "main");
        await WaitForUi("document.querySelectorAll('#gitFiles button').length === 1");
        await browser.ExecuteScriptAsync("document.querySelector('#gitFiles [data-path=\"镜头.md\"]').click()");
        await WaitForUi("document.getElementById('gitDiff').textContent.includes('+branch conflict')");
        await using (var comparison = File.Create(Path.ChangeExtension(windowReport!, ".compare.png")))
            await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, comparison);
        await SetGitSelect("gitCompareBase", "");
        await WaitForUi("document.querySelectorAll('#gitFiles button').length === 0");
        await SetGitSelect("gitBranch", "tetra/review");
        await browser.ExecuteScriptAsync("document.getElementById('gitSwitch').click()");
        await WaitForUi("document.getElementById('gitSummary').textContent.endsWith('tetra/review') && !document.getElementById('gitControls').disabled");

        string ignoredFile = Path.Combine(Path.GetDirectoryName(fixture)!, "review-copy", "cache.local");
        File.WriteAllText(ignoredFile, "Git ignores this local file. TETRA must preserve it.");
        await browser.ExecuteScriptAsync("document.getElementById('gitRemoveWorktree').click()");
        await WaitForUi("document.getElementById('gitNotice').textContent.includes('忽略的文件') && !document.getElementById('gitControls').disabled");
        if (!File.Exists(ignoredFile)) throw new IOException("Ignored worktree file was removed.");
        File.Delete(ignoredFile);
        await browser.ExecuteScriptAsync("document.getElementById('gitRemoveWorktree').click()");
        await WaitForUi("document.getElementById('gitNotice').textContent.includes('已移除 Worktree') && !document.getElementById('gitControls').disabled");
        await SetGitSelect("gitBranch", "tetra/review");
        await browser.ExecuteScriptAsync("document.getElementById('gitDeleteBranch').click()");
        await WaitForUi("document.getElementById('gitNotice').textContent.includes('已删除') && !document.getElementById('gitControls').disabled");

        await browser.ExecuteScriptAsync("""
            document.getElementById('gitWorktreeForm').open = true;
            document.getElementById('gitWorktreeBranch').value = 'tetra/new-shot';
            document.getElementById('gitWorktreeName').value = 'shot-worktree';
            document.getElementById('gitAddWorktree').click();
            """);
        await WaitForUi("document.getElementById('gitSummary').textContent.endsWith('tetra/new-shot') && !document.getElementById('gitControls').disabled");
        browser.CoreWebView2.Reload();
        await WaitForUi("document.getElementById('projectDialog')?.open === false && document.getElementById('projectGit').hidden");
        await browser.ExecuteScriptAsync("document.getElementById('desktopGit').click()");
        await WaitForUi("!document.getElementById('projectGit').hidden && document.getElementById('gitSummary').textContent.endsWith('tetra/new-shot') && document.getElementById('desktopGit').classList.contains('is-worktree') && window.tetraDesktop.workingFolder.endsWith('shot-worktree')");
        await SetGitSelect("gitWorktree", fixture);
        await WaitForUi("document.getElementById('gitSummary').textContent.endsWith('main') && !document.getElementById('desktopGit').classList.contains('is-worktree') && document.querySelectorAll('#gitFiles button').length === 2");
        await browser.ExecuteScriptAsync("document.querySelector('#gitFiles [data-path=\"镜头.md\"]').click()");
        await WaitForUi("document.getElementById('gitDiff').textContent.includes('+staged line')");
        await SetGitSelect("gitDiffMode", "unstaged");
        await WaitForUi("document.getElementById('gitDiff').textContent.includes('+working line')");
    }

    private Task<string> SetGitSelect(string id, string value) => browser.ExecuteScriptAsync($$"""
        (() => {
          const field = document.getElementById({{JsonSerializer.Serialize(id)}});
          field.value = {{JsonSerializer.Serialize(value)}};
          field.dispatchEvent(new Event('change'));
        })()
        """);

    private async Task WaitForUi(string condition, int? attempts = null)
    {
        for (int attempt = 0; attempt < (attempts ?? (condition.Contains("arena", StringComparison.OrdinalIgnoreCase) ? 100 : 30)); attempt++)
        {
            await Task.Delay(120);
            if (await browser.ExecuteScriptAsync(condition) == "true") return;
        }
        string status = await browser.ExecuteScriptAsync(developmentCheck
            ? "[qaDev('Notice').textContent,window.qaQueue?.().map(x=>[x.state,x.phase,x.error]),window.qaBatchConfirm?.length]"
            : "document.getElementById('gitNotice')?.textContent");
        throw new InvalidOperationException("UI check did not pass: " + condition + "\n" + status);
    }
}

internal static class BridgeVerification
{
    public static void Run(string resultPath)
    {
        var uris = new List<string>();
        var apps = new List<string>();
        var clipboard = new List<string>();
        var bridge = new DesktopProviderBridge(_ => true, _ => true, uris.Add, apps.Add, clipboard.Add);
        const string draft = "检查镜头 & 放到 A+B 组？";
        string encoded = Uri.EscapeDataString(draft);
        bool gemini = bridge.Open("gemini", draft).Mode == "draft" &&
            uris[^1] == "antigravity://open?prompt=" + encoded;
        bool codex = bridge.Open("codex", draft).Mode == "draft" &&
            uris[^1] == "codex://threads/new?prompt=" + encoded;
        bool claude = bridge.Open("claude", draft).Mode == "draft" &&
            uris[^1] == "claude://code/new?q=" + encoded;
        bool dsh = bridge.Open("dsh", draft).Mode == "clipboard"
            && uris[^1] == "dsh://open" && clipboard.Single() == draft;
        var clipboardFallback = new DesktopProviderBridge(_ => false, _ => true, uris.Add, apps.Add, clipboard.Add);
        bool fallback = clipboardFallback.Open("gemini", draft).Mode == "clipboard"
            && apps[^1] == "electron.app.Antigravity";
        bool guard = !bridge.Open("unknown", draft).Ok && !bridge.Open("gemini", new string('x', 4001)).Ok;
        bool longFallback = bridge.Open("gemini", new string('a', 1800)).Mode == "clipboard";
        bool disabled = !new DisabledCliBridge().Open("gemini", draft).Ok;
        File.WriteAllText(resultPath, JsonSerializer.Serialize(new
        {
            ok = gemini && codex && claude && dsh && fallback && guard && longFallback && disabled,
            gemini, codex, claude, dsh, fallback, guard, longFallback, cliDisabled = disabled
        }));
    }
}
