(() => {
    const api = window.tetraDesktop;
    const dialog = document.createElement('dialog');
    dialog.id = 'taskCenter';
    dialog.className = 'desktop-dialog';
    dialog.innerHTML = `<header><strong>任务中心</strong><span>CTRL + J</span><button class="desk-button" id="taskCenterResults">查看本批成果</button><button class="desk-button" id="taskCenterDev">开发计划</button><button class="desk-button" id="taskCenterClose">关闭</button></header>
        <div class="tc-toolbar"><input class="desk-field" type="search" placeholder="搜索项目、任务、结果或编号" aria-label="搜索任务">
        <select class="desk-field" aria-label="状态筛选"><option value="">全部状态</option></select></div>
        <form class="tc-toolbar"><select class="desk-field" aria-label="入队成员"></select><input required class="desk-field" maxlength="3500" placeholder="为当前项目添加待办，执行前可编辑" aria-label="待办内容"><button class="desk-button">加入队列</button></form>
        <small role="status"></small><section></section>`;
    document.body.append(dialog);
    const [search, task] = dialog.querySelectorAll('input');
    const [filter, member] = dialog.querySelectorAll('select');
    const list = dialog.querySelector('section');
    const status = dialog.querySelector('small');
    const states = ['排队中','运行中','待交接','待回执','失败','已取消','已完成','已中断'];
    states.forEach(s=>filter.add(new Option(s,s)));
    api.members.forEach(m=>member.add(new Option(m.name,m.id)));
    const title = id => api.members.find(m=>m.id===id)?.name || id;
    let timer, last = '';
    const el = (tag,text) => {const e=document.createElement(tag);e.textContent=text;return e;};
    function render() {
        if (!dialog.open) return;
        const {projects,handoffs}=api.workspace;
        const jobs=api.runningTasks();
        const names=new Map(projects.map(p=>[p.id,p.name]));
        const rows=projects.flatMap(p=>(p.taskQueue||[]).map(t=>({...t,projectId:p.id,state:'排队中'})));
        for (const h of handoffs) {
            const state=jobs.has(h.runId)||window.tetraPipeline?.testing(h.id)?'运行中':h.cliState==='cancelled'?'已取消':
                h.testResult?.cancelled?'已取消':h.testPending?'已中断':h.testResult?.ok===false?'失败':
                h.reviewResult && h.reviewResult.verdict!=='pass'?'失败':
                ['timeout','failed'].includes(h.cliState)?'失败':h.receipt || h.cliState==='ok'?'已完成':
                h.mode==='cli'?'已中断':h.sentAt?'待回执':'待交接';
            rows.push({...h,state});
        }
        for(const [runId,j] of jobs) if(!rows.some(r=>r.runId===runId))
            rows.unshift({...j,runId,id:j.itemId||runId,task:'协作任务',state:'运行中'});
        const q=search.value.toLowerCase().trim();
        const visible=rows.filter(r=>(!filter.value||filter.value===r.state) &&
            [r.id,names.get(r.projectId),r.task,title(r.agent),r.receipt].join(' ').toLowerCase().includes(q));
        const key=JSON.stringify([q,api.getExecutionMode(),filter.value,visible.map(r=>[r.id,r.state,r.receipt,r.error,
            r.testResult?.at,r.testResult?.status,r.testResult?.output]),api.project.id,api.project.name,
            [...names.entries()]]);
        if(last===key) {
            for(const p of list.querySelectorAll('[data-live]')) p.textContent=jobs.get(p.dataset.live)?.output || '等待输出…';
            return;
        }
        last=key;
        status.textContent=api.project.name+'   ·   '+jobs.size+' 运行中   ·   '+rows.filter(r=>r.state==='排队中').length+' 排队中   ·   '+visible.length+' 条记录';
        list.replaceChildren();
        for(const r of visible) {
            const card=el('article','');
            card.dataset.state=r.state;
            card.append(el('small',[names.get(r.projectId),title(r.agent),r.state,'#'+r.id?.slice(0,8),r.at && new Date(r.at).toLocaleString(),r.durationMs && (r.durationMs/1000).toFixed(1)+' s'].filter(Boolean).join('   ·   ')));
            card.append(el('p',r.task));
            if(r.worktreePath) card.append(el('small',r.worktreePath));
            if(r.testResult) card.append(window.TetraChecks.renderResult(r.testResult));
            if(r.reviewResult) card.append(el('small',r.reviewResult.verdict==='pass'?'审查通过':
                r.reviewResult.verdict==='rework'?'审查退回':'审查未确认'));
            if(r.receipt||r.error||jobs.has(r.runId)){
                const detail=el('details','');
                const output=el('pre',r.receipt||r.error||jobs.get(r.runId)?.output||'等待输出…');
                if(jobs.has(r.runId)) output.dataset.live=r.runId;
                detail.append(el('summary','查看输出'),output);
                card.append(detail);
            }
            function action(label,fn){
                const b=el('button',label);
                b.className='desk-button';
                b.onclick=async()=>{ b.disabled=true; try {await fn();render();}catch(e){status.textContent=e.message;}finally{b.disabled=false;} };
                card.append(b);
            }
            if(jobs.has(r.runId)) action('取消执行',()=>api.request('cliCancel',{runId:r.runId}));
            else if(!r.arenaId && api.members.some(m=>m.id===r.agent)) {
                action('装填至输入框',async()=>{
                    if(r.projectId!==api.project.id) await api.switchProject(r.projectId);
                    const editor=document.getElementById('message');
                    if(editor.value.trim()&&!confirm('输入框还有草稿，确认替换？')) return;
                    editor.value='@'+title(r.agent)+' '+r.task;
                    editor.dispatchEvent(new Event('input',{bubbles:true}));
                    dialog.close();
                    document.getElementById('projectDialog').close();
                    editor.focus();
                });
            }
            if(r.state==='排队中' && r.projectId===api.project.id)
                action('拆解为计划',()=>window.tetraDevelopment.open(r.task));
            if(r.state==='排队中' && r.projectId===api.project.id && api.getExecutionMode()==='cli')
                action('执行此任务',async()=>{
                    if(!confirm('通过当前 CLI 执行 '+title(r.agent)+' 的任务？权限：'+api.getPermissionMode()+'。可能消耗模型额度。'))return;
                    if(!await api.runQueued(r.id))status.textContent='未派发，请检查成员忙碌状态和工作区权限。';
                });
            if(r.state==='排队中') action('移出队列',()=>api.updateWorkspace(s=>{
                const p=s.projects.find(p=>p.id===r.projectId);
                p.taskQueue=p.taskQueue.filter(t=>t.id!==r.id);
            }));
            list.append(card);
        }
        if(!visible.length) list.append(el('p','没有符合条件的任务'));
    }
    dialog.querySelector('form').onsubmit=async e=>{
        e.preventDefault();
        const text=task.value.trim();
        if(!text)return;
        const pid=api.project.id;
        const entry={id:crypto.randomUUID(),agent:member.value,at:Date.now(),task:text};
        try {
            await api.updateWorkspace(s=>{const p=s.projects.find(p=>p.id===pid);(p.taskQueue??=[]).push(entry);});
            task.value=search.value=filter.value='';
            render();
        } catch(e){status.textContent='无法保存任务，请检查工作区容量。';}
    };
    search.oninput=filter.onchange=render;
    dialog.querySelector('#taskCenterClose').onclick=()=>dialog.close();
    dialog.querySelector('#taskCenterDev').onclick=()=>window.tetraDevelopment.open();
    dialog.querySelector('#taskCenterResults').onclick=()=>window.tetraIntegration?.open();
    dialog.onclose=()=>clearInterval(timer);
    const open=()=>{if(dialog.open)return;last='';dialog.showModal();render();timer=setInterval(render,800);search.focus();};
    document.getElementById('openTaskCenter').onclick=open;
    document.addEventListener('keydown',e=>{if(e.ctrlKey&&e.key.toLowerCase()==='j'){e.preventDefault();open();}});
})();
