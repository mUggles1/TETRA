using Microsoft.Web.WebView2.Core;

internal sealed partial class TetraWindow
{
    private bool checkingLoop;

    // Exercise cache invalidation in the actual WebView without opening an AI session.
    private async Task VerifyTaskCenterRefresh()
    {
        var result = await browser.ExecuteScriptAsync("""
            (()=>{
                const api=window.tetraDesktop, project=api.project;
                const root=document.getElementById('taskCenter'), name=project.name;
                const entry={id:crypto.randomUUID(),projectId:project.id,agent:'codex',mode:'cli',
                    task:'RC2_REFRESH_CHECK',cliState:'ok',receipt:'DELTA',at:Date.now()};
                const search=root.querySelector('input[type=search]');
                const filter=root.querySelector('select');
                const before=[search.value,filter.value];
                const refresh=()=>search.dispatchEvent(new Event('input'));
                const output=()=>root.querySelector('article')?.textContent||'';
                api.workspace.handoffs.unshift(entry);
                try {
                    search.value=entry.task;
                    filter.value='';
                    document.getElementById('openTaskCenter').click();
                    if(!output().includes('DELTA')) return 'initial';
                    const original=root.querySelector('article');
                    refresh();
                    if(root.querySelector('article')!==original) return 'unnecessary repaint';
                    entry.receipt='GAMMA';
                    refresh();
                    if(!output().includes('GAMMA') || output().includes('DELTA')) return 'replaced receipt';
                    delete entry.receipt;
                    entry.cliState='failed';
                    entry.error='ON_HOLD';
                    refresh();
                    if(!output().includes('ON_HOLD')) return 'initial error';
                    entry.error='NO_FILE';
                    refresh();
                    if(!output().includes('NO_FILE') || output().includes('ON_HOLD')) return 'changed error';
                    project.name='RC2_RENAMED';
                    refresh();
                    if(!output().includes(project.name) || !root.querySelector('small')?.textContent.includes(project.name))
                        return 'renamed project';
                    return 'verified';
                } finally {
                    project.name=name;
                    api.workspace.handoffs.splice(api.workspace.handoffs.indexOf(entry),1);
                    [search.value,filter.value]=before;
                    root.close();
                }
            })()
            """);
        if (result != "\"verified\"") throw new InvalidOperationException("Task center refresh: " + result);
    }

    private async Task VerifyIndependentTests(string fixture)
    {
        string file=Path.Combine(fixture,"qa-alone.cjs");
        if (File.Exists(file)) throw new IOException("Expected fresh tester fixture");
        try
        {
            File.WriteAllText(file,"console.error('INDEPENDENT_RED');process.exitCode=18");
            await browser.ExecuteScriptAsync("""
                window.tetraPipeline.open();
                window.priorIds=window.tetraDesktop.workspace.handoffs.map(h=>h.id).join();
                document.getElementById('pipelineTask').value='';
                document.getElementById('standaloneOpen')?.click();
                """);
            await WaitForUi("""
                window.tetraDesktop.getPermissionMode()==='readonly' && !document.getElementById('pipelineCheckEnabled').checked &&
                document.getElementById('standaloneStart')?.offsetWidth>0
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('pipelineCheckCommand').value='node qa-alone.cjs';
                document.getElementById('pipelineCheckCommand').dispatchEvent(new Event('input'));
                document.getElementById('standaloneStart').click();
                """);
            await WaitForUi("""
                document.querySelector('#standaloneResults .check-log[data-state=fail] .check-output')?.textContent.includes('INDEPENDENT_RED') &&
                document.getElementById('standaloneResults').textContent.includes('退出码 18')
                """);
            File.WriteAllText(file,"console.log('INDEPENDENT_GREEN')");
            await browser.ExecuteScriptAsync("document.getElementById('standaloneStart').click()");
            await WaitForUi("""
                document.querySelector('#standaloneResults .check-log[data-state=pass] .check-output')?.textContent.includes('INDEPENDENT_GREEN') &&
                !window.tetraPipeline.activeRun && window.tetraDesktop.workspace.handoffs.map(h=>h.id).join()===window.priorIds
                """);
            await browser.ExecuteScriptAsync("document.getElementById('workflowChecks').scrollIntoView({block:'center'})");
            await Task.Delay(200);
            await using(var png=File.Create(Path.ChangeExtension(windowReport!, ".standalone.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,png);
            File.WriteAllText(file,"setTimeout(()=>process.exit(77),16000)");
            await browser.ExecuteScriptAsync("document.getElementById('standaloneStart').click()");
            await WaitForUi("""
                document.getElementById('standaloneStart').disabled && document.getElementById('pipelineStart').disabled &&
                document.getElementById('pipelineCheckCommand').disabled && !document.getElementById('standaloneStop').hidden
                """);
            await Task.Delay(300);
            await browser.ExecuteScriptAsync("document.getElementById('standaloneStop').click()");
            await WaitForUi("""
                !document.getElementById('standaloneStart').disabled && !document.getElementById('pipelineStart').disabled &&
                document.getElementById('standaloneResults').textContent.includes('取消') &&
                window.tetraDesktop.getPermissionMode()==='readonly' && !window.tetraPipeline.activeRun &&
                window.tetraDesktop.workspace.handoffs.map(h=>h.id).join()===window.priorIds
                """);
            await browser.ExecuteScriptAsync("delete window.priorIds;document.getElementById('closePipeline').click()");
        }
        finally { File.Delete(file); }
    }

    private CliRunResult? ControlledLoopReply(string agent, string prompt, string? folder)
    {
        if (!checkingLoop || windowReport is null || gitFixture is null ||
            !StringComparer.OrdinalIgnoreCase.Equals(gitFixture, folder) || !prompt.Contains("[QA_LOOP_")) return null;
        var stateFile = Path.Combine(gitFixture, "qa-loop-state.txt");
        string result;
        if (agent == "codex")
        {
            string value = prompt.Contains("[QA_LOOP_CANCEL]") ? "wait"
                : prompt.Contains("[QA_LOOP_STALE]") && prompt.Contains("NEEDS_GREEN") ? "changing"
                : prompt.Contains("REVIEW_OBSERVATION") ? "complete"
                : prompt.Contains("NEEDS_GREEN") && !prompt.Contains("[QA_LOOP_CAP]") ? "green" : "red";
            File.WriteAllText(stateFile, value);
            result = "已写入 " + value;
        }
        else
        {
            var match = System.Text.RegularExpressions.Regex.Match(prompt, @"TETRA_[a-f0-9]{32} PASS");
            string ok = match.Value;
            result = prompt.Contains("[QA_LOOP_INVALID]") ? "原则上通过，无需处理。"
                : File.ReadAllText(stateFile) == "complete" || prompt.Contains("[QA_LOOP_STALE]") ? "已复核修订与测试输出。\n" + ok
                : "REVIEW_OBSERVATION 缺少边界处理。\n" + ok.Replace(" PASS"," REWORK");
        }
        return new CliRunResult(true, result, "受控闭环回执。", 0, 10, false, false, false);
    }

    private async Task VerifyWorkflowLoop(string fixture)
    {
        string file = Path.Combine(fixture, "qa-loop.cjs");
        string state = Path.Combine(fixture, "qa-loop-state.txt");
        if (File.Exists(file) || File.Exists(state)) throw new IOException("Expected a new QA loop fixture");
        File.WriteAllText(file, """
            const v = require('node:fs').readFileSync('qa-loop-state.txt','utf8');
            if(v==='wait')setTimeout(()=>process.exit(31),12000);
            if(v==='changing')require('node:fs').writeFileSync('qa-loop-state.txt','red');
            if(v==='red'){console.error('NEEDS_GREEN');process.exit(34)}
            console.log('verified='+v);
            """);
        checkingLoop = true;
        try
        {
            await browser.ExecuteScriptAsync("""
                document.getElementById('cliPermission').value='write';
                document.getElementById('cliPermission').dispatchEvent(new Event('change'));
                window.tetraPipeline.open();
                document.querySelector('[data-preset="devReview"]').click();
                """);
            await WaitForUi("!!document.getElementById('pipelineAutoRework')");
            await browser.ExecuteScriptAsync("document.querySelector('[data-preset=\"closedLoop\"]').click()");
            await WaitForUi("""
                document.getElementById('pipelineCheckEnabled').checked &&
                document.getElementById('pipelineAutoRework').checked &&
                window.tetraPipeline.config.steps[0].agent==='codex' &&
                window.tetraPipeline.config.steps[1].agent==='claude' && window.tetraPipeline.config.steps[1].readOnly
                """);
            await browser.ExecuteScriptAsync("""
                window.launchLoopCase=(label,limit)=>{
                    const el=id=>document.getElementById(id);
                    el('pipelineReset').click();
                    if(!el('pipelineCheckEnabled').checked)el('pipelineCheckEnabled').click();
                    if(!el('pipelineAutoRework').checked)el('pipelineAutoRework').click();
                    el('pipelineCheckCommand').value='node qa-loop.cjs';
                    el('pipelineReworkLimit').value=String(limit);
                    el('pipelineTask').value='[QA_LOOP_'+label+']';
                    el('pipelineStart').click();
                };
                window.launchLoopCase('OK',2);
                """);
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun; if(r?.status!=='completed')return false;
                const [w,v]=r.steps;
                return w.attempts===3 && v.attempts===2 && r.returns.length===2 &&
                r.returns[0].kind==='test' && r.returns[0].reason.includes('NEEDS_GREEN') &&
                r.returns[1].kind==='review' && w.sentPrompt.includes('REVIEW_OBSERVATION') &&
                v.review?.verdict==='pass' && w.test?.ok && v.test?.ok && v.sentPrompt.includes('verified=complete') &&
                window.tetraDesktop.workspace.handoffs.filter(h=>h.pipelineId===r.id && h.reviewResult?.verdict==='rework').length===1})()
                """, 100);
            await browser.ExecuteScriptAsync("document.querySelector('.loop-history').scrollIntoView({block:'start'})");
            await Task.Delay(180);
            await using(var png=File.Create(Path.ChangeExtension(windowReport!, ".loop.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,png);
            await browser.ExecuteScriptAsync("window.launchLoopCase('CAP',1)");
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun;return r?.status==='failed' &&
                r.task==='[QA_LOOP_CAP]' && r.returns.length===1 && r.steps[0].attempts===2 &&
                r.steps[0].test?.exitCode===34 && r.steps[0].error.includes('上限') && !r.steps[1].attempts})()
                """, 80);
            await browser.ExecuteScriptAsync("window.launchLoopCase('INVALID',2)");
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun;return r?.status==='failed' &&
                r.task==='[QA_LOOP_INVALID]' && r.returns.length===1 && r.steps[0].attempts===2 &&
                r.steps[1].review?.verdict==='invalid' && r.steps[1].attempts===1})()
                """, 80);
            await browser.ExecuteScriptAsync("window.launchLoopCase('STALE',1)");
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun;return r?.status==='failed' && r.task==='[QA_LOOP_STALE]' &&
                r.steps[0].test?.ok && r.steps[1].review?.verdict==='pass' && r.steps[1].test?.exitCode===34 &&
                r.steps[1].error.includes('上限')})()
                """,80);
            await browser.ExecuteScriptAsync("window.launchLoopCase('CANCEL',2)");
            await WaitForUi("window.tetraPipeline.activeRun?.steps[0].status==='testing'");
            await Task.Delay(220);
            await browser.ExecuteScriptAsync("document.getElementById('pipelineCancel').click()");
            await Task.Delay(420);
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun;return r?.status==='cancelled' &&
                !r.returns.length && r.steps[0].test?.cancelled && !r.steps[1].attempts &&
                r.steps[0].attempts===1})()
                """);
            await browser.ExecuteScriptAsync("""
                delete window.launchLoopCase;
                for(const id of ['pipelineReset','pipelineAutoRework','pipelineCheckEnabled','closePipeline'])
                    document.getElementById(id).click();
                document.getElementById('cliPermission').value='readonly';
                document.getElementById('cliPermission').dispatchEvent(new Event('change'));
                """);
        }
        finally
        {
            checkingLoop = false;
            File.Delete(file);
            File.Delete(state);
        }
    }

    // Only --check-window reaches here. CLI replies are controlled, test commands are real.
    private async Task VerifyWorkflowChecks(string fixture)
    {
        string file = Path.Combine(fixture, "qa-validation.cjs");
        if (File.Exists(file)) throw new IOException("The QA fixture must be fresh");
        File.WriteAllText(file, "console.error('REAL_TEST_RED'); process.exit(23)");
        try
        {
            await browser.ExecuteScriptAsync("""
                window.confirm = () => true;
                document.getElementById('cliPermission').value='write';
                document.getElementById('cliPermission').dispatchEvent(new Event('change'));
                window.tetraPipeline.open();
                document.getElementById('pipelineReset').click();
                document.querySelector('[data-preset="devReview"]').click();
                document.getElementById('pipelineHandoffMode').value='auto';
                document.getElementById('pipelineHandoffMode').dispatchEvent(new Event('change'));
                document.getElementById('pipelineTask').value = '验证真实测试门禁';
                """);
            await WaitForUi("document.getElementById('pipelineCheckEnabled') !== null");
            await browser.ExecuteScriptAsync("""
                (() => {
                  const el=id=>document.getElementById(id);
                  if(!el('pipelineCheckEnabled').checked)el('pipelineCheckEnabled').click();
                  el('pipelineCheckCommand').value='node qa-validation.cjs';
                  el('pipelineCheckCommand').dispatchEvent(new Event('input'));
                  el('pipelineStart').click();
                })();
                """);
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun; return r?.status==='failed' &&
                r.steps[0].output.includes('CTX_STEP_1') && r.steps[0].test?.exitCode===23 &&
                r.steps[0].test.output.includes('REAL_TEST_RED') && r.steps[1].attempts===0 &&
                !!document.querySelector('.workflow-retest')})()
                """);
            await browser.ExecuteScriptAsync("document.querySelector('.workflow-retest').scrollIntoView({block:'center'})");
            await Task.Delay(200);
            await using(var png=File.Create(Path.ChangeExtension(windowReport!, ".checks.png")))
                await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,png);
            await browser.ExecuteScriptAsync("""
                document.getElementById('openTaskCenter').click();
                document.querySelector('#taskCenter input[type=search]').value = '验证真实测试门禁';
                document.querySelector('#taskCenter input[type=search]').dispatchEvent(new Event('input'));
                """);
            await WaitForUi("!!document.querySelector('#taskCenter article[data-state=\"失败\"] .check-log[data-state=fail]')");
            await browser.ExecuteScriptAsync("document.getElementById('taskCenter').close()");
            File.WriteAllText(file, "console.log('REAL_TEST_GREEN')");
            await browser.ExecuteScriptAsync("document.querySelector('.workflow-retest').click()");
            await WaitForUi("""
                (()=>{const r=window.tetraPipeline.activeRun; return r?.status==='completed' &&
                r.steps[0].attempts===1 && r.steps[0].test.ok && r.steps[0].test.output.includes('REAL_TEST_GREEN') &&
                r.steps[1].readOnly && r.steps[1].attempts===1 && r.steps[1].sentPrompt.includes('REAL_TEST_GREEN') &&
                window.tetraDesktop.workspace.handoffs.find(h=>h.id===r.steps[0].itemId)?.testResult?.ok})()
                """);
            await browser.ExecuteScriptAsync("document.getElementById('openTaskCenter').click()");
            await WaitForUi("!!document.querySelector('#taskCenter article[data-state=\"已完成\"] .check-log[data-state=pass]')");
            await browser.ExecuteScriptAsync("""
                document.querySelector('#taskCenter input[type=search]').value='';
                document.getElementById('taskCenter').close();
                """);
            await browser.ExecuteScriptAsync("""
                document.getElementById('pipelineReset').click();
                document.getElementById('pipelineCheckEnabled').click();
                document.getElementById('closePipeline').click();
                document.getElementById('cliPermission').value='readonly';
                document.getElementById('cliPermission').dispatchEvent(new Event('change'));
                """);
        }
        finally { File.Delete(file); }
    }
}
