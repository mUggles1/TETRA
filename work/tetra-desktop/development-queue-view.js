(() => {
    'use strict';
    const api=window.tetraDesktop,ui=window.tetraDevelopment,q=window.TetraQueue,sched=window.TetraScheduler;
    const {node,notice}=ui,flow=window.tetraPipeline,short=window.TetraChecks.excerpt;
    const id=name=>document.getElementById('dev'+name);
    const panel=id('Queue');
    panel.innerHTML=[
        '<div id="devResumeHint" class="dev-recovery" role="status" hidden></div>',
        '<div class="dev-caption"><b id="devProgress"></b><span class="spacer"></span>',
        '<button id="devReviewBatch" class="desk-button dev-accent" hidden>查看本批成果</button>',
        '<button id="devRetryFailed" class="desk-button" hidden>仅重试失败项</button>',
        '<button id="devCleanWorktrees" class="desk-button" hidden>清理隔离工作树</button>',
        '<button id="devPurge" class="desk-button">清理已通过的计划</button></div>',
        '<div id="devQueueBar" class="dev-progress-bar" hidden><span class="seg-done"></span><span class="seg-run"></span><span class="seg-err"></span></div>',
        '<div id="devQueueFilters" class="dev-filter-bar" hidden></div>',
        '<div class="dev-blank" id="devQueueBlank">还没有开发任务。先在“任务拆解”中检查计划，再整份入队。</div>',
        '<div class="dev-split" id="devQueueSplit"><div class="dev-list" id="devJobs" aria-label="开发队列"></div>',
        '<section class="dev-detail" id="devDetail" aria-label="任务详情"></section></div>',
        '<div class="dev-config"><label>本机测试命令<input class="desk-field" id="devCommand" placeholder="例如 npm test" maxlength="800" autocomplete="off" spellcheck="false"></label>',
        '<label>超时（秒）<input type="number" class="desk-field" min="5" max="300" value="90" id="devTimeout"></label>',
        '<label>最多返工（次）<input type="number" class="desk-field" min="1" max="5" value="1" id="devLimit"></label>',
        '<label>并发上限<select class="desk-field" id="devConcurrency" aria-label="并发上限"><option value="1" selected>1 · 串行（默认）</option><option value="2">2 · 并行（最多 2 项）</option></select></label></div>',
        '<div class="dev-isolate-bar"><label class="dev-check"><input type="checkbox" id="devIsolate"> 自动 Git Worktree 隔离（并行时强制启用，每任务独立隔离目录与验收快照）</label></div>',
        '<div class="dev-path" id="devPath"></div>',
        '<div class="dev-actions"><span id="devRoute">大白龙写入 → 测试 → 大小姐只读审查 → 复测</span><span class="spacer"></span>',
        '<button id="devPause" class="desk-button" hidden>当前项结束后暂停</button>',
        '<button id="devCancel" class="desk-button desk-danger" hidden>立即停止</button>',
        '<button id="devStart" class="desk-button dev-accent">启动队列</button></div>'
    ].join('');
    let selected='',job=null,editing=false,scope='',loaded=false,loadingError='',tickTimer=0,lastTimeline=[],stateFilter='all',lastVisibleIds=[];
    const attention=rows=>rows.find(r=>r.state==='interrupted');
    const busy=()=>!!job||editing;
    const visible=()=>id('Dialog').open && !panel.hidden && ui.active();
    const currentScope=()=>JSON.stringify([api.project?.id,api.workingFolder]);
    const agentName=a=>a==='codex'?'大白龙':a==='claude'?'大小姐':a==='test'?'本机测试':a||'';
    const formatElapsed=ms=>{
        const s=Math.max(0,Math.floor(ms/1000));
        return s<60?s+'s':Math.floor(s/60)+'m'+String(s%60).padStart(2,'0')+'s';
    };
    function stopTicker(){
        if(tickTimer){clearInterval(tickTimer);tickTimer=0}
    }
    function startTicker(){
        stopTicker();
        tickTimer=setInterval(()=>{if(job && visible())render()},500);
    }
    function liveInfo(taskId){
        const snap=job?.snapshot;
        if(!snap)return null;
        return {
            running:snap.running?.[taskId]||null,
            waitReason:snap.waitReasons?.[taskId]||''
        };
    }
    function display(r,rows){
        const detail=id('Detail');
        detail.replaceChildren();
        const live=liveInfo(r.id);
        const title=node('div','dev-caption');
        const stateText=live?.running
            ? `${live.running.stage}${live.running.agent?' · '+agentName(live.running.agent):''} (${formatElapsed(Date.now()-live.running.startedAt)})`
            : q.labels[r.state];
        title.append(node('b','',r.title),node('span','spacer'),node('small','dev-state',stateText));
        detail.append(title);
        function part(label,body){
            if(!body)return;
            const section=node('div','dev-text');
            section.append(node('small','',label),node('div','',body));
            detail.append(section);
        }
        part('开发要求',r.task);
        part('验收条件',r.acceptance);
        part('依赖任务',r.depends.map(key=>rows.find(x=>x.id===key)?.title||key).join('、'));
        if(live?.running?.waitingFor)part('调度等待',live.running.waitingFor);
        else if(live?.waitReason)part('调度状态',live.waitReason);
        if(r.phase)part('最近进度',r.phase);
        if(q.cleaned(api.project,r))part('隔离工作树',`已按确认清理 · 保留验收快照 ${r.verifiedCommit.slice(0,7)}${r.cleanupReceipt.rolledBackAt?' · 已回滚':''}`);
        else if(r.cleanupPending)part('清理记录','上次清理尚未确认完成，请核对工作树和引用。');
        if(r.workDir && r.workDir!==r.folder){
            const snapInfo=r.verifiedCommit?` · 验收快照 ${r.verifiedCommit.slice(0,7)}`:'';
            const synthInfo=r.synthesizedFrom?.length?`\n已加载上游真实代码：${r.synthesizedFrom.join('、')}`:'';
            const wtSec=node('div','dev-text');
            const wtHead=node('div','dev-inline-head');
            wtHead.append(node('small','','隔离工作树'));
            const quick=node('span','dev-inline-actions');
            const copyDirBtn=node('button','desk-button dev-mini-btn','复制路径');
            copyDirBtn.id='devCopyWorkDir';copyDirBtn.type='button';
            copyDirBtn.onclick=()=>void copyQuick(r.workDir,'已复制隔离目录路径。');
            quick.append(copyDirBtn);
            if(r.verifiedCommit){
                const copySnapBtn=node('button','desk-button dev-mini-btn','复制快照');
                copySnapBtn.id='devCopySnap';copySnapBtn.type='button';
                copySnapBtn.onclick=()=>void copyQuick(r.verifiedCommit,'已复制验收快照提交号。');
                quick.append(copySnapBtn);
            }
            const openDirBtn=node('button','desk-button dev-mini-btn','打开目录');
            openDirBtn.id='devOpenWorkDirInline';openDirBtn.type='button';
            openDirBtn.onclick=()=>void api.request('openProjectFolder',{folder:r.workDir});
            quick.append(openDirBtn);
            wtHead.append(quick);
            wtSec.append(wtHead,node('div','',r.workDir+snapInfo+synthInfo));
            detail.append(wtSec);
        }
        if(r.externalModified)part('隔离校验告警','检测到隔离目录在验收后被外部改动，原有通过证明已失效，请重新验收或重试。');
        if(r.state==='done'){
            part(r.verifyOnly?'现有改动 · 测试通过':'大白龙 · 实现后测试通过',r.summary);
            part('大小姐 · 只读审查及复测通过',r.review);
        }
        if(r.error)part('上次执行',r.error);
        if(r.existingTest?.result)detail.append(window.TetraChecks.renderResult(r.existingTest.result,'现有改动 · 审查前测试'));
        const info=node('details','dev-text');
        info.append(node('summary','','计划背景与目录'),node('div','',r.goal+'\n'+(r.workDir?`主目录：${r.folder}\n执行目录：${r.workDir}`:r.folder)));
        detail.append(info);
        const events=(job?.snapshot?.timeline||lastTimeline).filter(e=>e.taskId===r.id);
        if(events.length){
            const tl=node('details','dev-text');
            tl.append(node('summary','','调度时间线 · '+events.length+' 条'));
            for(const ev of events){
                const span=ev.startedAtUtc&&ev.endedAtUtc?`${ev.startedAtUtc.slice(11,23)} → ${ev.endedAtUtc.slice(11,23)}`:'';
                const pidText=ev.pid?` · PID ${ev.pid}`:'';
                tl.append(node('small','',`${ev.stage} · ${agentName(ev.agent)}${pidText}${span?' · '+span:''} · ${ev.ok?'通过':ev.status||'未通过'}`));
            }
            detail.append(tl);
        }
        const history=api.workspace.handoffs.filter(h=>h.projectId===api.project.id && h.developmentTaskId===r.id);
        if(history.length) {
            const details=node('details','dev-text');
            details.append(node('summary','','执行记录 · '+history.length+' 条'));
            for(const h of history){
                const pidInfo=h.processId?` · PID ${h.processId}`:'';
                details.append(node('small','',(h.agent==='codex'?'大白龙':'大小姐')+' · '+new Date(h.at).toLocaleString()+pidInfo),
                    node('div','',h.receipt||h.error||'暂无回执'));
                if(h.testResult)details.append(window.TetraChecks.renderResult(h.testResult));
            }
            detail.append(details);
        }
        const buttons=node('div','dev-tools');
        function action(name,label,handler,disabled=busy(),extraClass='') {
            const button=node('button','desk-button'+(extraClass?' '+extraClass:''),label);
            button.id='dev'+name;button.disabled=disabled;
            button.onclick=handler;buttons.append(button);
        }
        if(r.tries)buttons.append(node('small','',r.tries+' 次执行 · 最近返工 '+(r.reworks||0)+' 次'));
        if(live?.running && job?.scheduler && !live.running.cancelled){
            action('CancelItem','取消此项',()=>{
                if(confirm(`取消当前任务「${r.title}」？其他并行任务将继续执行。`)){
                    job.scheduler.cancelTask(r.id);
                    render();
                }
            },false,'desk-danger');
        }
        if(['failed','cancelled','interrupted'].includes(r.state)) {
            action('Verify','仅验收现有改动',()=>void start(r.id));
            action('Retry','重新排队',()=>{
                const hasDoneDownstream=rows.some(x=>x.state==='done' && (x.depends||[]).includes(r.id));
                const tip=hasDoneDownstream
                    ?'已有改动会保留。重新排队后，依赖本项的已通过下游任务也将失效并需重新验证。确认继续？'
                    :'已有改动会保留。确认检查过当前文件，并将本项从实现阶段重新排队？';
                if(confirm(tip))
                    void mutate(p=>q.retry(p,r.id),'已重新排队，需再次确认启动。');
            });
        }
        if(!['done','running'].includes(r.state))action('Remove','移除',()=>{
            if(confirm('从队列移除此项？保留文件改动与历史回执。'))void mutate(p=>q.remove(p,r.id),'已移除任务。');
        });
        if(r.workDir && r.workDir!==r.folder){
            action('OpenWorkDir','打开隔离目录',()=>{
                void api.request('openProjectFolder',{folder:r.workDir});
            },false);
        }
        if(r.folder!==api.workingFolder)buttons.append(node('small','dev-warn','请切回 '+r.folder));
        if(buttons.childNodes.length)detail.append(buttons);
    }
    async function copyQuick(text,doneMsg){
        try {
            const res=await api.request('copyText',{text});
            if(res?.ok) return notice(doneMsg);
        } catch {}
        try {
            if(navigator.clipboard?.writeText){
                await navigator.clipboard.writeText(text);
                return notice(doneMsg);
            }
        } catch {}
        notice('剪贴板暂不可用，请手动选中复制。',true);
    }
    function matchesFilter(r){
        if(stateFilter==='pending') return r.state==='pending';
        if(stateFilter==='running') return r.state==='running';
        if(stateFilter==='done') return r.state==='done';
        if(stateFilter==='error') return ['failed','cancelled','interrupted'].includes(r.state);
        return true;
    }
    function render() {
        let rows=[];
        try { rows=q.read(api.project); }
        catch(e){ if(visible())notice(e.message,true); }
        const pending=rows.filter(r=>r.state!=='done');
        const runningList=rows.filter(r=>r.state==='running');
        const running=runningList[0];
        id('Badge').textContent=pending.length?(attention(rows)?'中断 · ':runningList.length?`▶ ${runningList.length}/`:'')+pending.length:'';
        id('QueueTab').textContent='开发队列'+(rows.length?' · '+pending.length:'');
        if(!visible())return;
        if(scope!==currentScope()) {
            scope=currentScope();selected='';stateFilter='all';
            id('Command').value='';id('Timeout').value='90';id('Limit').value='1';id('Concurrency').value='1';
            id('Isolate').checked=false;
        }
        const bar=id('QueueBar');
        if(bar){
            bar.hidden=!rows.length;
            if(rows.length){
                const doneN=rows.filter(r=>r.state==='done').length;
                const runN=runningList.length;
                const errN=rows.filter(r=>['failed','cancelled','interrupted'].includes(r.state)).length;
                bar.querySelector('.seg-done').style.width=(doneN*100/rows.length).toFixed(1)+'%';
                bar.querySelector('.seg-run').style.width=(runN*100/rows.length).toFixed(1)+'%';
                bar.querySelector('.seg-err').style.width=(errN*100/rows.length).toFixed(1)+'%';
            }
        }
        const filtersEl=id('QueueFilters');
        if(filtersEl){
            const showFilters=rows.length>=4;
            filtersEl.hidden=!showFilters;
            if(!showFilters) stateFilter='all';
            else {
                const counts={
                    all:rows.length,
                    pending:rows.filter(r=>r.state==='pending').length,
                    running:runningList.length,
                    done:rows.filter(r=>r.state==='done').length,
                    error:rows.filter(r=>['failed','cancelled','interrupted'].includes(r.state)).length
                };
                if(stateFilter!=='all' && !counts[stateFilter]) stateFilter='all';
                filtersEl.replaceChildren(...[
                    ['all','全部'],
                    ['pending','待处理'],
                    ['running','运行中'],
                    ['done','已通过'],
                    ['error','异常']
                ].filter(([k])=>k==='all'||counts[k]>0).map(([k,label])=>{
                    const b=node('button','dev-chip',`${label} ${counts[k]}`);
                    b.type='button';
                    b.setAttribute('aria-pressed',String(stateFilter===k));
                    b.onclick=()=>{stateFilter=k;render()};
                    return b;
                }));
            }
        }
        const visibleRows=rows.filter(matchesFilter);
        lastVisibleIds=visibleRows.map(r=>r.id);
        const row=visibleRows.find(r=>r.id===selected)||rows.find(r=>r.id===selected)||running||attention(rows)||pending[0]||rows.at(-1);
        const local=pending.filter(r=>r.folder===api.workingFolder);
        const localFailed=local.filter(r=>r.state==='failed'||r.state==='cancelled');
        const localInterrupted=local.filter(r=>r.state==='interrupted');
        const maxConc=Number(id('Concurrency').value)||1;
        if(maxConc>1 && !id('Isolate').checked && !rows.some(r=>r.workDir && !r.batchId)){
            id('Isolate').checked=true;
        }
        const hasIsolated=rows.some(r=>r.folder===api.workingFolder && r.batchId && r.workDir);
        const hasReviewable=rows.some(r=>r.folder===api.workingFolder && r.state==='done' && r.verifiedCommit) ||
            api.project?.developmentAdoption?.folder===api.workingFolder;
        selected=row?.id||'';
        const activeCount=job?.snapshot?.activeCount||runningList.length;
        id('Progress').textContent='已通过 '+(rows.length-pending.length)+' / '+rows.length+
            '　当前目录待处理 '+local.length+(activeCount>1?`　并行中 ${activeCount} 项`:'');
        id('Path').textContent='当前目录　'+(api.workingFolder||'请先关联本机项目目录');
        id('QueueSplit').hidden=!rows.length;id('QueueBlank').hidden=!!rows.length;
        const hint=id('ResumeHint');
        hint.hidden=!attention(rows) && !loadingError;
        hint.textContent=loadingError || '检测到中断任务。请检查实际文件，确认旧进程已退出。可仅验收已有改动，或重新排队让大白龙继续实现。';
        id('Jobs').replaceChildren(...visibleRows.map(r=>{
            const i=rows.indexOf(r);
            const button=node('button','dev-row');
            button.setAttribute('aria-pressed',String(r===row));button.dataset.state=r.state;
            button.title=r.title;
            const live=liveInfo(r.id);
            let stateText=r.phase||q.labels[r.state];
            if(live?.running){
                const el=formatElapsed(Date.now()-live.running.startedAt);
                stateText=`${live.running.stage}${live.running.agent?' · '+agentName(live.running.agent):''} · ${el}`;
            } else if(live?.waitReason){
                stateText=live.waitReason;
            }
            const state=(r.folder!==api.workingFolder?'其他目录 · ':'')+stateText;
            button.append(node('i','dev-index',r.state==='done'?'✓':String(i+1).padStart(2,'0')),
                node('span','dev-row-title',r.title),node('small','',state));
            button.onclick=()=>{selected=r.id;render()};
            return button;
        }));
        if(row)display(row,rows);
        for(const key of ['Command','Timeout','Limit','Concurrency','Purge'])id(key).disabled=busy()||!rows.length;
        id('Isolate').disabled=busy()||!rows.length||(maxConc>1 && !rows.some(r=>r.workDir && !r.batchId));
        id('RetryFailed').hidden=busy()||!localFailed.length||!!localInterrupted.length;
        id('ReviewBatch').hidden=busy()||!hasReviewable;
        id('CleanWorktrees').hidden=busy()||!hasIsolated;
        id('Pause').hidden=id('Cancel').hidden=!job;
        id('Pause').disabled=id('Cancel').disabled=!!job?.stop;
        id('Pause').textContent=job?.pause?'撤销暂停':(job?.maxConcurrency>1?'暂停新派单':'当前项结束后暂停');
        id('Start').hidden=!!job;
        let runnableCount=0;
        if(local.length && !localInterrupted.length){
            try { runnableCount=q.batch(api.project,api.workingFolder,{allowPartial:maxConc>1}).length; }
            catch { runnableCount=0; }
        }
        const blocked=localInterrupted.length>0 || (maxConc===1 ? local.some(r=>r.state!=='pending') : runnableCount===0 && local.length>0);
        id('Start').disabled=busy()||!local.length||!loaded||blocked;
        if(!loaded && local.length)notice(loadingError||'请等待工作区从磁盘读取完成。',true);
        id('Start').textContent=blocked?'请先处理未通过项':runnableCount?`启动队列 · ${Math.min(12,runnableCount)} 项${maxConc>1?'（并行）':''}`:'启动队列';
        id('Route').textContent=blocked
            ?'仅验收现有改动可使用只读模式，不会自动返工。'
            :maxConc>1
                ?'并行上限 2 · 每条 CLI 最多 1 路（允许跨任务实现与审查重叠）· 同目录写入互斥'
                :'大白龙写入 → 测试 → 大小姐只读审查 → 复测';
        if(job)notice(job.stop?'正在停止当前任务…':job.pause?(job.maxConcurrency>1?'已暂停新派单，运行中任务将自然完成。':'已安排在本项结束后暂停。'):job.note);
    }
    async function write(pid,change){
        let result;
        await api.updateWorkspace(state=>{
            const project=state.projects.find(p=>p.id===pid);
            if(!project)throw Error('原项目已不存在。');
            result=change(project);
        },true);
        render();
        return result;
    }
    async function mutate(change,message,onSuccess) {
        if(busy()||!ui.active())return;
        const pid=api.project.id,expected=currentScope();
        editing=true;ui.sync();render();
        try {
            if(!await api.ready)throw Error('工作区磁盘尚未就绪，请重新打开桌面程序。');
            const value=await write(pid,p=>{
                if(currentScope()!==expected)throw Error('目录已变更，未修改队列。');
                return change(p);
            });
            if(currentScope()===expected){onSuccess?.(value);notice(message)}
        } catch(e){notice(e.message,true)}
        finally {editing=false;if(ui.active())ui.sync();render()}
    }
    function result(run) {
        const [writer,reviewer]=run.steps;
        const info={reworks:run.returns.length};
        if(run.verifiedSnapshot?.verifiedCommit){
            info.verifiedCommit=run.verifiedSnapshot.verifiedCommit;
            info.verifiedRef=run.verifiedSnapshot.verifiedRef;
            info.verifiedTree=run.verifiedSnapshot.verifiedTree;
            if(Array.isArray(run.verifiedSnapshot.changedFiles))info.changedFiles=run.verifiedSnapshot.changedFiles.slice(0,200);
        }
        if(run.status==='completed' && writer.status==='done' && reviewer.status==='done' &&
            writer.test?.ok && reviewer.test?.ok && reviewer.review?.verdict==='pass') {
            return {...info,state:'done',summary:short(writer.output,500),review:short(reviewer.review.reason,500),tests:2};
        }
        return {...info,state:run.cancelled||run.status==='cancelled'?'cancelled':'failed',
            error:short(run.steps[run.currentIndex]?.error||'未取得完整的验收结果。',600)};
    }
    const makeSafeId=(prefix,seed='')=>(prefix+seed.replace(/[^a-z0-9]/gi,'').toLowerCase()).slice(0,28);
    async function dispatch(batch) {
        const {pid,folder,rows,allRows,maxConcurrency,verifyOnly,isolation}=batch;
        const same=()=>api.project?.id===pid && api.workingFolder===folder;
        let finalSnap=null;
        await flow.runParallelBatch({
            rows, allRows, config:batch.check, maxConcurrency, branchName:isolation?.branch||'', verifyOnly,
            drive: async execute => {
                const scheduler=batch.scheduler=sched.create({
                    allRows,
                    targetIds: rows.map(r=>r.id),
                    maxConcurrency: verifyOnly ? 1 : maxConcurrency,
                    allowStates: verifyOnly ? ['failed','cancelled','interrupted'] : ['pending'],
                    resolveFolder: row => {
                        if(isolation?.enabled && !row.workDir){
                            // 自动隔离模式下每个任务都将获得独立隔离目录，调度期按任务 ID 区分目录锁
                            return `${folder}\\__pending_wt__\\${row.id}`;
                        }
                        return q.executionFolder(row);
                    },
                    onClaim: async (item, ctx) => {
                        if(!same() || batch.stop)throw Error('已停止，未派单。');
                        selected=item.id;
                        ctx.claimedOnDisk=false;
                        ctx.initialTries=item.tries;
                        let isoMeta=null;
                        if(isolation?.enabled && !verifyOnly){
                            const liveRows=q.read(api.project);
                            const currentRow=liveRows.find(x=>x.id===item.id);
                            if(!currentRow)throw Error('任务已被移除。');
                            // 检查是否已有可复用的隔离目录（例如无依赖任务失败后保留修改重新排队）
                            let reuseExisting=false;
                            if(currentRow.workDir && currentRow.batchId && currentRow.taskKey && !(currentRow.depends||[]).length){
                                const insp=await api.request('gitDevInspect',{
                                    folder,
                                    items:[{taskId:currentRow.id,workDir:currentRow.workDir,inputRef:currentRow.inputRef||''}]
                                });
                                const hit=insp.ok && insp.items?.[0];
                                if(hit?.registered && hit?.inputRefOk)reuseExisting=true;
                            }
                            if(!reuseExisting){
                                const upstreams=(currentRow.depends||[]).map(depId=>{
                                    const dep=liveRows.find(x=>x.id===depId);
                                    if(!dep || dep.state!=='done' || !dep.verifiedCommit)
                                        throw Error(`前置任务「${dep?.title||depId}」缺少有效的隔离成果快照，已停止启动当前任务。`);
                                    return {taskId:dep.id,title:dep.title,verifiedCommit:dep.verifiedCommit,verifiedRef:dep.verifiedRef||''};
                                });
                                const batchId=isolation.batchId;
                                const taskIndex=Math.max(1,liveRows.findIndex(x=>x.id===item.id)+1);
                                const taskKey=makeSafeId(`t${taskIndex}-${crypto.randomUUID().slice(0,8)}`);
                                ctx.setStage('创建隔离工作树','');
                                const created=await api.request('gitDevCreateWorktree',{
                                    folder,
                                    checkout:folder,
                                    batchId,
                                    taskKey,
                                    baseCommit:isolation.headCommit,
                                    upstreams
                                });
                                if(!created.ok){
                                    throw Error(created.status||'无法创建隔离工作树。');
                                }
                                isoMeta={
                                    batchId:created.batchId,
                                    taskKey:created.taskKey,
                                    workDir:created.workDir,
                                    baseBranch:isolation.branch||'',
                                    baseCommit:created.baseCommit,
                                    inputCommit:created.inputCommit,
                                    inputRef:created.inputRef,
                                    inputTree:created.inputTree,
                                    synthesizedFrom:created.synthesizedFrom||[],
                                    isolationMode:'worktree'
                                };
                            }
                        }
                        let claimed;
                        try {
                            claimed=await write(pid,p=>{
                                if(!same())throw Error('目录已变更，未派单。');
                                const cur=q.find(p,item.id);
                                if(!verifyOnly && cur.state!=='pending')throw Error('任务状态已变更，未重复派单。');
                                if(verifyOnly && !['failed','cancelled','interrupted'].includes(cur.state))
                                    throw Error('仅失败、取消或中断的任务可验收现有改动。');
                                if(isoMeta)q.setIsolation(p,item.id,isoMeta);
                                const row=q.start(p,item.id,ctx.runId,verifyOnly);
                                return {row,task:q.prompt(p,row),folder:q.executionFolder(row)};
                            });
                        } catch(diskErr) {
                            // 磁盘持久化失败必须立即停止新派单，避免产生未落盘的孤儿运行态
                            scheduler.pause();
                            throw Error('状态持久化失败，已停止后续派单：'+(diskErr?.message||'请检查磁盘空间'));
                        }
                        ctx.claimedOnDisk=true;
                        ctx.claimedRow=claimed.row;
                        ctx.claimedPrompt=claimed.task;
                        return {folder:claimed.folder};
                    },
                    executeTask: async (item, ctx) => {
                        if(batch.stop || ctx.cancelled || !same())return {state:'cancelled',error:'已停止，未派单。'};
                        const run=await execute(ctx.claimedRow, ctx.claimedPrompt, ctx);
                        return result(run);
                    },
                    onFinish: async (item, ctx, outcome) => {
                        if(ctx.claimedOnDisk){
                            await write(pid,p=>q.finish(p,item.id,ctx.runId,outcome));
                        } else if(outcome.state==='failed'){
                            await write(pid,p=>q.failPrepare(p,item.id,ctx.initialTries,outcome.error));
                        }
                        if(outcome.state==='done')batch.finished++;
                        else if(maxConcurrency===1 && !verifyOnly && !batch.stop){
                            // 串行模式保持单失败立即暂停后续任务
                            batch.lastError=outcome.error||'执行未通过。';
                            scheduler.pause();
                        }
                    },
                    onUpdate: snap => {
                        batch.snapshot=snap;
                        const activeTitles=Object.keys(snap.running).map(k=>allRows.find(r=>r.id===k)?.title||k);
                        batch.note=activeTitles.length
                            ? (activeTitles.length>1 ? `并行执行中（${activeTitles.length} 项）：${activeTitles.join(' ｜ ')}` : `执行中 · ${activeTitles[0]}`)
                            : `已完成 ${snap.finished} / ${snap.totalTargets} 项`;
                        render();
                    },
                    onCancelRun: async taskId => {
                        await flow.cancelDevTask(taskId);
                    }
                });
                finalSnap=await scheduler.start();
                batch.snapshot=finalSnap;
                lastTimeline=finalSnap.timeline||[];
            }
        });
        const total=rows.length;
        const done=batch.finished;
        if(maxConcurrency===1 && batch.lastError && !batch.stop)
            throw Error(batch.lastError+' 后续任务已暂停。');
        const prefix='本批已通过 '+done+' / '+total+' 项。';
        if(done===total)return prefix+'两次测试与只读审查均通过。';
        if(batch.stop)return prefix+'已停止。';
        if(batch.pause)return prefix+'已暂停，请核对后继续。';
        const failCount=finalSnap?.failedCount||0,cancelCount=finalSnap?.cancelledCount||0;
        return prefix+(failCount||cancelCount?`失败 ${failCount} 项、取消 ${cancelCount} 项，依赖上游未通过的下游已阻塞。`:'已结束，请核对。');
    }
    async function start(verifyId=''){
        if(busy()||!loaded||!visible())return;
        if(ui.planning)return notice('请等待当前规划完成。',true);
        let message='',failure=false;
        try {
            const pid=api.project.id,folder=api.workingFolder;
            const allRows=q.read(api.project);
            const maxConcurrency=verifyId?1:(Number(id('Concurrency').value)||1);
            const rows=verifyId?[q.find(api.project,verifyId)]:q.batch(api.project,folder,{allowPartial:maxConcurrency>1});
            sched.validateGraph(allRows,pid);
            const hasPresetFixtureWorkDir=rows.some(r=>r.workDir && !r.batchId);
            const wantIsolation=!verifyId && !hasPresetFixtureWorkDir && (id('Isolate').checked || maxConcurrency>1);
            let isolation={enabled:false};
            if(wantIsolation){
                const pre=await api.request('gitDevPreflight',{folder,checkout:folder});
                if(!pre.ok)throw Error(pre.status||'隔离前置检查失败。');
                if(!pre.isGit){
                    if(maxConcurrency>1)throw Error('当前目录不是 Git 仓库，无法启用多任务并行隔离。请切换为串行模式。');
                    notice('当前目录不是 Git 仓库，将保持串行目录模式执行。');
                } else if(!pre.clean){
                    throw Error('目标 Git 工作区不干净，无法作为隔离基线：\n'+(pre.reasons||[]).join('\n'));
                } else {
                    const reusedBatch=allRows.find(r=>r.folder===folder && r.batchId && r.baseCommit===pre.headCommit)?.batchId;
                    const batchId=reusedBatch || makeSafeId('b'+Date.now().toString(36).slice(-5)+'-'+crypto.randomUUID().slice(0,4));
                    isolation={enabled:true,batchId,branch:pre.branch||'',headCommit:pre.headCommit};
                }
            }
            const check={command:id('Command').value.trim(),timeoutSeconds:Number(id('Timeout').value),limit:Number(id('Limit').value)};
            const batch=job={pid,folder,rows,allRows,maxConcurrency,isolation,check,verifyOnly:!!verifyId,finished:0,note:'准备确认任务和目录…',snapshot:null,scheduler:null};
            startTicker();
            render();ui.sync();
            message=await navigator.locks.request('tetra-development-queue',{ifAvailable:true},lock=>{
                if(!lock)throw Error('另一个窗口正在使用开发队列。');
                if(batch.stop || api.project?.id!==pid || api.workingFolder!==folder)throw Error('队列启动已取消。');
                return dispatch(batch);
            });
        }catch(e){message=e.message;failure=true}
        finally{
            stopTicker();
            job=null;render();
            if(ui.active())ui.sync();
            if(visible())notice(message,failure);
            else api.announce(message);
        }
    }
    id('Enqueue').onclick=()=>{
        if(busy() || !ui.active() || ui.planning)return;
        const d=structuredClone(ui.current()),folder=api.workingFolder;
        void mutate(p=>q.enqueue(p,d,folder),'已写入项目队列。核对每项任务并填写可信测试命令，启动前会再次确认。',
            added=>{ui.tab(true);selected=added[0].id});
    };
    id('RetryFailed').onclick=()=>{
        if(busy()||!ui.active())return;
        const rows=q.read(api.project).filter(r=>r.folder===api.workingFolder && (r.state==='failed'||r.state==='cancelled'));
        if(!rows.length)return;
        if(!confirm(`仅将当前目录 ${rows.length} 项失败/取消任务重新排队？已通过且无下游影响的无关任务不会被重跑。`))return;
        void mutate(p=>{
            for(const r of rows)q.retry(p,r.id);
        },`已将 ${rows.length} 项失败/取消任务重新排队，需再次确认启动。`);
    };
    id('ReviewBatch').onclick=()=>{
        if(busy()||!ui.active())return;
        window.tetraIntegration?.open();
    };
    id('CleanWorktrees').onclick=async()=>{
        if(busy()||!ui.active())return;
        const folder=api.workingFolder;
        if(!folder)return;
        const pid=api.project.id,scopeAtPreview=currentScope();
        const rows=q.read(api.project).filter(r=>r.folder===folder && r.batchId && r.workDir);
        // 仅允许将当前目录「已采纳 + 具备验收树指纹」的隔离工作树纳入清理候选；
        // 未采纳、失败、中断、取消、运行中或缺少指纹的目录一律保护保留。
        const eligible=r=>r.state==='done' && r.adoptionId && r.adoptedAt && r.verifiedTree && r.verifiedCommit && r.inputCommit;
        const keepPaths=rows.filter(r=>!eligible(r)).map(r=>r.workDir);
        const targets=rows
            .filter(eligible)
            .map(r=>({
                workDir:r.workDir,
                batchId:r.batchId,
                taskKey:r.taskKey||'',
                adopted:true,
                inputCommit:r.inputCommit||'',
                verifiedCommit:r.verifiedCommit||'',
                verifiedTree:r.verifiedTree,
                inputRef:r.inputRef||'',
                verifiedRef:r.verifiedRef||''
            }));
        const preview=await api.request('gitDevCleanup',{folder,dryRun:true,targets,keepPaths});
        if(!preview.ok)return notice(preview.status||'无法检查隔离工作树。',true);
        const wtList=preview.worktrees||[], refList=preview.refs||[], keptList=preview.keptWorktrees||[];
        if(!wtList.length){
            return notice(keptList.length
                ? `无可清理的已采纳工作树（已保护保留 ${keptList.length} 个未采纳、含改动或含忽略文件的目录）。`
                : '当前没有可清理的已采纳隔离工作树。');
        }
        const detail=[
            `确认安全清理以下 ${wtList.length} 个已采纳隔离工作树与 ${refList.length} 条 TETRA 临时引用？`,
            '隔离目录：\n'+wtList.join('\n'),
            refList.length ? '临时引用：\n'+refList.join('\n') : '',
            keptList.length ? `已自动保护保留 ${keptList.length} 个未采纳/存在改动/含忽略文件的工作树。` : '',
            '不会触碰未登记目录、用户主工作区或个人分支。'
        ].filter(Boolean).join('\n\n');
        if(busy() || !ui.active() || currentScope()!==scopeAtPreview || !confirm(detail))return;
        editing=true;ui.sync();render();
        try {
            await navigator.locks.request('tetra-development-queue',{ifAvailable:true},async lock=>{
                if(!lock || currentScope()!==scopeAtPreview)throw Error('队列或工作区已改变，请重新预览。');
                const op=crypto.randomUUID();
                const plans=wtList.map(path=>{
                    const row=rows.find(r=>r.workDir.toLowerCase()===path.toLowerCase());
                    if(!row)throw Error('清理目录已改变，请重新预览。');
                    return q.planCleanup({id:pid},row,op);
                });
                // Persist intent before allowing any removal. It never counts as a completion.
                await write(pid,p=>{
                    for(const plan of plans){
                        const row=q.find(p,plan.taskId);
                        if(JSON.stringify(q.planCleanup(p,row,op))!==JSON.stringify(plan))throw Error('任务已变化，请重新预览。');
                        row.cleanupPending=plan;
                    }
                });
                if(currentScope()!==scopeAtPreview)throw Error('工作区已切换，未执行清理。');
                const res=await api.request('gitDevCleanup',{folder,dryRun:false,targets,expectedTargets:wtList,expectedRefs:refList,keepPaths});
                const removed=new Set((res.ok?res.removedWorktrees||[]:[]).map(path=>path.toLowerCase()));
                await write(pid,p=>{
                    for(const plan of plans)q.finishCleanup(p,q.find(p,plan.taskId),op,removed.has(plan.workDir.toLowerCase()));
                });
                notice(res.status||'清理已结束。',!res.ok);
            });
        } catch(e){notice('清理未确认完成，请保留现场并核对记录。'+e.message,true)}
        finally {editing=false;if(ui.active())ui.sync();render()}
    };
    id('Purge').onclick=()=>{
        if(confirm('清理本项目所有已全部通过的计划？保留执行历史和文件改动。'))
            void mutate(q.clearDone,'已清理，仍有未完成任务的计划会完整保留。');
    };
    id('Concurrency').onchange=()=>render();
    id('Isolate').onchange=()=>render();
    id('Start').onclick=()=>void start();
    id('Pause').onclick=()=>{
        if(!job)return;
        job.pause=!job.pause;
        if(job.scheduler){
            if(job.pause)job.scheduler.pause();
            else job.scheduler.resume();
        }
        render();
    };
    id('Cancel').onclick=()=>{
        if(job && !job.stop && confirm('停止当前步骤和后续任务？已写入的文件会保留，请在重试前检查。')){
            job.stop=true;
            job.scheduler?.stopAll();
            render();
            void flow.stopBatch();
        }
    };
    let previous='';
    document.addEventListener('tetra-project-view',()=>{
        const key=JSON.stringify([currentScope(),api.project?.developmentQueue]);
        if(previous!==key){previous=key;render()}
    });
    document.addEventListener('tetra-checkout-changed',render);
    async function restore(){
        loaded=false;
        loadingError='';
        try {
            if(!await api.ready)throw Error('工作区磁盘不可用，请检查数据目录或重新打开程序。');
            if(api.workspace.projects.some(p=>Array.isArray(p.developmentQueue?.items) &&
                p.developmentQueue.items.some(t=>t?.state==='running'))){
                await navigator.locks.request('tetra-development-queue',{ifAvailable:true},async lock=>{
                    if(!lock)throw Error('另一个窗口正在使用开发队列，请关闭重复窗口。');
                    let result;
                    await api.updateWorkspace(s=>{result=window.TetraRecovery.reconcile(s)},true);
                    if(result.interrupted)api.announce('发现 '+result.interrupted+' 项中断任务。打开开发计划核对后继续，未自动派单。');
                    else if(result.completed)api.announce('已根据完整测试与审查记录恢复 '+result.completed+' 项通过结果。');
                    if(result.invalid)api.announce('部分项目队列无效，已保留原始数据。请先检查备份。');
                });
            }
            // 对已持久化的隔离工作树做逐项只读健康核验（重启恢复绝不静默调用模型），
            // 并在同一原子事务内递归级联失效所有受影响下游，确保队列始终可读、可查看文件、可重试。
            const toInspect=[];
            for(const p of api.workspace.projects){
                const items=Array.isArray(p.developmentQueue?.items)?p.developmentQueue.items:[];
                const isolated=items.filter(t=>t && (t.isolationMode==='worktree' || t.batchId || t.workDir));
                if(isolated.length && p.folder)toInspect.push({pid:p.id,folder:p.folder,isolated});
            }
            for(const group of toInspect){
                const insp=await api.request('gitDevInspect',{
                    folder:group.folder,
                    items:group.isolated.map(t=>({
                        taskId:t.id,workDir:t.workDir||'',inputRef:t.inputRef||'',
                        verifiedCommit:t.verifiedCommit||'',verifiedRef:t.verifiedRef||'',verifiedTree:t.verifiedTree||''
                    }))
                });
                const byId=new Map((insp?.ok && Array.isArray(insp.items) ? insp.items : []).map(x=>[x.taskId,x]));
                let changed=false;
                await api.updateWorkspace(s=>{
                    const proj=s.projects.find(x=>x.id===group.pid);
                    const rows=proj?.developmentQueue?.items||[];
                    const invalidatedRoots=[];
                    for(const row of rows){
                        if(!row)continue;
                        const isManaged=Boolean(row.isolationMode==='worktree'||row.batchId||row.workDir);
                        if(!isManaged)continue;
                        const check=byId.get(row.id);
                        // Historical results survive only with a matching receipt AND a readable
                        // Git commit whose tree still matches the verified snapshot.
                        if(q.cleaned(proj,row) && check?.verifiedCommitOk && check.snapshotValid)continue;
                        const missingSnapshot=row.state==='done' && (!row.verifiedCommit || !row.verifiedRef || !row.verifiedTree);
                        if(missingSnapshot){
                            row.state='interrupted';
                            row.error='重启核验发现该托管任务缺少完整的验收快照（提交、引用或树指纹），已保持中断。请核对隔离目录文件后选择仅验收现有改动或重新排队。';
                            delete row.tests;delete row.review;delete row.summary;delete row.reconciled;
                            invalidatedRoots.push({id:row.id,reason:`上游任务「${row.title}」缺少验收快照已中断，旧通过证据已失效`});
                            changed=true;
                        } else if(check && row.state==='done' && check.modifiedSinceVerified){
                            row.state='interrupted';
                            row.externalModified=true;
                            row.error='重启核验发现隔离目录被外部修改，原测试与审查证明已失效。请核对文件后选择仅验收现有改动或重新排队。';
                            delete row.tests;delete row.review;delete row.summary;delete row.reconciled;
                            invalidatedRoots.push({id:row.id,reason:`上游任务「${row.title}」隔离目录被外部修改，旧通过证据已失效`});
                            changed=true;
                        } else if(check && row.state==='done' && (!check.registered || !check.snapshotValid || !check.inputRefOk)){
                            row.state='interrupted';
                            row.error='重启核验发现隔离工作树、输入引用或验收快照缺失/不匹配，请核对后重新排队。';
                            delete row.tests;delete row.review;delete row.summary;delete row.reconciled;
                            invalidatedRoots.push({id:row.id,reason:`上游任务「${row.title}」隔离工作树或快照异常，旧通过证据已失效`});
                            changed=true;
                        }
                    }
                    // 在同一事务中级联失效全部受影响的直接与间接下游（不影响无关任务）
                    for(const root of invalidatedRoots){
                        q.invalidateCascadeInPlace(rows, root.id, root.reason);
                    }
                    // 兜底一致性修复：若存在任何「上游非 done 但下游仍为 done」的遗留记录，同一事务内修复确保队列可读
                    const byTaskId=new Map(rows.map(r=>[r.id,r]));
                    for(const row of rows){
                        if(row?.state==='done' && (row.depends||[]).some(d=>byTaskId.get(d)?.state!=='done')){
                            row.state='pending';row.phase='';
                            row.invalidatedReason='上游前置任务尚未处于有效通过状态，旧通过证据已失效';
                            delete row.tests;delete row.review;delete row.summary;delete row.reconciled;delete row.verifyOnly;delete row.endedAt;
                            q.clearIsolationResult(row, Boolean(row.batchId));
                            changed=true;
                        }
                    }
                },true);
                if(changed)api.announce('重启核验发现隔离工作树或快照变动，已标记中断并级联失效受影响下游，未自动调用模型。');
            }
            // 重启核验未完成采纳记录（status === 'applying'），仅只读提示，绝不自动写入或重复采纳
            for(const p of api.workspace.projects){
                if(p.developmentAdoption?.status==='applying' && p.developmentAdoption.folder){
                    api.announce(`项目「${p.name}」存在上次未完成的采纳操作，请打开「查看本批成果」核对或安全回滚。`);
                }
            }
            loaded=true;
        } catch(e){loadingError=e.message;api.announce(loadingError)}
        finally{render()}
        return loaded;
    }
    window.tetraQueue={
        render,
        open:()=>ui.open('',true),
        stepSelect(delta){
            if(!lastVisibleIds.length)return;
            const idx=Math.max(0,lastVisibleIds.indexOf(selected));
            const next=Math.max(0,Math.min(lastVisibleIds.length-1,idx+delta));
            if(lastVisibleIds[next] && lastVisibleIds[next]!==selected){selected=lastVisibleIds[next];render();}
        },
        get busy(){return busy()},
        get lastTimeline(){return lastTimeline.slice()},
        get schedulerState(){return job?.snapshot||null},
        get needsAttention(){try{return !!attention(q.read(api.project))}catch{return true}}
    };
    window.tetraQueue.ready=restore();
    document.addEventListener('tetra-workspace-imported',()=>{
        scope='';selected='';previous='';lastTimeline=[];
        window.tetraQueue.ready=restore();
    });
})();
