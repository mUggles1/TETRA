(() => {
    'use strict';
    const api=window.tetraDesktop, plan=window.TetraPlan;
    const id=key=>document.getElementById(key);
    const node=(tag,css='',text='')=>{
        const n=document.createElement(tag);
        n.className=css;
        n.textContent=text;
        return n;
    };
    const dialog=node('dialog','desktop-dialog dev-dialog');
    dialog.id='devDialog';
    dialog.setAttribute('aria-labelledby','devTitle');
    dialog.innerHTML=[
        '<header class="desktop-header"><h2 id="devTitle">开发计划</h2><span id="devProject"></span>',
        '<span class="spacer"></span>',
        '<nav class="dev-tabs" aria-label="开发计划视图"><button id="devPlanTab" aria-pressed="true">任务拆解</button>',
        '<button id="devQueueTab" aria-pressed="false">开发队列</button></nav>',
        '<button id="devClose" class="desk-button">关闭</button></header>',
        '<div class="dev-content">',
        '<section id="devPlan"><label for="devGoal">总需求</label>',
        '<textarea id="devGoal" class="desk-field" maxlength="4000" rows="3" placeholder="例如 先修复播放器进度，再增加拖动预览，最后补充回归测试"></textarea>',
        '<div class="dev-tools"><button id="devLocal" class="desk-button dev-accent">本地拆解</button>',
        '<select class="desk-field" id="devPlanner" aria-label="只读规划成员"><option value="codex">大白龙 · Codex</option><option value="claude">大小姐 · Claude</option></select>',
        '<button id="devAI" class="desk-button">AI 拆解 · 只读</button><button id="devStopPlan" class="desk-button desk-danger" hidden>停止规划</button>',
        '<span class="spacer"></span><button id="devClear" class="desk-button">清空草稿</button></div>',
        '<div class="dev-caption"><b id="devCount">任务清单</b><span class="spacer"></span><button class="desk-button" id="devAdd">＋ 添加任务</button></div>',
        '<div class="dev-split" id="devSplit"><div id="devList" aria-label="任务顺序"></div><section id="devEditor" aria-label="编辑任务"></section></div>',
        '<div id="devBlank" class="dev-blank">按编号、分行或先后顺序拆解。也可以让只读成员规划，再逐项编辑。</div>',
        '<div id="devParallelPreview" class="dev-parallel-preview" hidden></div>',
        '<div class="dev-actions"><span id="devOrigin"></span><small id="devSaved" aria-live="polite"></small><span class="spacer"></span>',
        '<button id="devUse" class="desk-button">选中项填入流水线</button>',
        '<button id="devEnqueue" class="desk-button dev-accent">整份计划入队</button></div></section>',
        '<section id="devQueue" hidden></section>',
        '<div id="devNotice" role="status" aria-live="polite"></div></div>'
    ].join('');
    document.body.append(dialog);
    const drafts=new Map();
    const goal=id('devGoal'),list=id('devList'),editor=id('devEditor');
    let projectId='', planning=null;
    const fresh=()=>({goal:'',items:[],selected:0,origin:'',generatedFor:''});
    const current=()=>drafts.get(projectId);
    const active=()=>projectId && api.project?.id===projectId;
    function notice(message='',error=false) {
        id('devNotice').textContent=message;
        id('devNotice').dataset.error=String(error);
    }
    const pending=new Map(),errors=new Map();
    let writing=false,hydrated=false;
    void api.ready.then(()=>{hydrated=true});
    function saveStatus(){
        id('devSaved').textContent=errors.get(projectId) || (pending.has(projectId)?'保存中…':
            api.project?.developmentDraft?'草稿已保存':'');
        id('devSaved').classList.toggle('dev-warn',errors.has(projectId));
    }
    async function flush(){
        if(writing)return;
        writing=true;
        try {
            while(pending.size){
                const [pid,snapshot]=pending.entries().next().value;
                try {
                    if(!await api.ready)throw Error('工作区尚未就绪');
                    await api.updateWorkspace(state=>{
                        const p=state.projects.find(p=>p.id===pid);
                        if(!p)throw Error('项目已移除');
                        if(!snapshot.goal && !snapshot.items.length)delete p.developmentDraft;
                        else p.developmentDraft=snapshot;
                    },true);
                    errors.delete(pid);
                } catch {errors.set(pid,'草稿尚未保存，请检查磁盘空间。')}
                if(pending.get(pid)===snapshot)pending.delete(pid);
                if(pid===projectId)saveStatus();
            }
        } finally {writing=false}
    }
    function save() {
        try {
            pending.set(projectId,window.TetraRecovery.draft(current()));
            errors.delete(projectId);
            void flush();
        } catch(e){errors.set(projectId,e.message)}
        saveStatus();
    }
    function sync() {
        const d=current(),busy=!!planning;
        id('devProject').textContent=api.project?.name||'';
        id('devCount').textContent='任务清单 · '+d.items.length+' / '+plan.max;
        id('devBlank').hidden=d.items.length>0;
        id('devSplit').hidden=!d.items.length;
        id('devUse').disabled=!d.items.length||busy;
        id('devEnqueue').disabled=!d.items.length||busy||!!window.tetraQueue?.busy;
        id('devAdd').disabled=d.items.length>=plan.max||busy;
        for(const key of ['devLocal','devPlanner','devAI','devGoal','devClear'])id(key).disabled=busy;
        id('devStopPlan').hidden=!busy;
        id('devOrigin').textContent=d.origin;
        editor.inert=list.inert=busy;
    }
    function drawPreview() {
        const box = id('devParallelPreview');
        if (!box) return;
        const d = current();
        if (!d.items.length) {
            box.hidden = true;
            box.replaceChildren();
            return;
        }
        try {
            const info = plan.parallelPreview(d.items);
            box.hidden = false;
            box.dataset.error = 'false';
            box.replaceChildren();
            const head = node('div', 'dev-preview-head');
            head.append(
                node('strong', '', '并行调度预览'),
                node('small', '', info.canParallel
                    ? (info.maxWidth > 2
                        ? `共 ${info.layers.length} 层 · 最多 ${info.maxWidth} 项独立可并行（队列默认并发上限 2 项）`
                        : `共 ${info.layers.length} 层 · 最多同时 ${info.maxWidth} 项可并行（默认串行，入队后可开启并行）`)
                    : `共 ${info.layers.length} 层 · 当前按顺序串行执行`)
            );
            const layers = node('div', 'dev-preview-layers');
            info.layers.forEach((layer, idx) => {
                const chip = node('span', 'dev-preview-layer' + (layer.length > 1 ? ' is-parallel' : ''));
                const names = layer.map(item => `${String(d.items.findIndex(x => x.id === item.id) + 1).padStart(2, '0')} ${item.title.trim() || '未命名'}`).join(' ｜ ');
                chip.textContent = `第 ${idx + 1} 层${layer.length > 1 ? '（可并行）' : ''}：${names}`;
                chip.title = chip.textContent;
                layers.append(chip);
            });
            box.append(head, layers);
        } catch (e) {
            box.hidden = false;
            box.dataset.error = 'true';
            box.textContent = '依赖校验失败：' + e.message;
        }
    }
    function drawList() {
        const d=current();
        list.replaceChildren(...d.items.map((item,i)=>{
            const button=node('button','dev-row');
            button.dataset.index=String(i);
            button.setAttribute('aria-pressed',String(i===d.selected));
            const rawTitle=item.title.trim()||'待填写标题';
            const title=node('span','dev-row-title',rawTitle);
            button.title=rawTitle;
            const deps=item.depends.map(k=>d.items.findIndex(t=>t.id===k)+1);
            button.append(node('i','dev-index',String(i+1).padStart(2,'0')),title,
                node('small','',deps.length?'依赖 '+deps.join('、'):'可独立执行'));
            button.onclick=()=>{d.selected=i;render();save()};
            return button;
        }));
        drawPreview();
    }
    function field(labelText,key,name,max,item,rows=0) {
        const label=node('label','',labelText);
        const input=node(rows?'textarea':'input','desk-field');
        input.maxLength=max;
        input.id=name;
        input.value=item[key];
        if(rows)input.rows=rows;
        input.oninput=()=>{item[key]=input.value; if(key==='title')drawList(); save()};
        label.append(input);
        return label;
    }
    function drawEditor() {
        editor.replaceChildren();
        const d=current(),i=d.selected,item=d.items[i];
        if(!item)return;
        const actions=node('div','dev-tools');
        actions.append(node('strong','','任务 '+(i+1)),node('span','spacer'));
        for(const [text,delta] of [['上移',-1],['下移',1],['移除',0]]) {
            const b=node('button','desk-button',text);
            b.disabled=!!delta && !d.items[i+delta];
            b.onclick=()=>{
                if(!delta){
                    if(d.items.some(s=>s.depends.includes(item.id)))return notice('请先取消其他任务对本项的依赖。',true);
                    d.items.splice(i,1);
                    d.selected=Math.max(0,Math.min(i,d.items.length-1));
                } else {
                    const copy=[...d.items];
                    [copy[i],copy[i+delta]]=[copy[i+delta],copy[i]];
                    if(copy.some((r,j)=>r.depends.some(k=>copy.findIndex(n=>n.id===k)>=j)))
                        return notice('此顺序会违反依赖关系。请先调整依赖。',true);
                    d.items=copy;
                    d.selected+=delta;
                }
                save();render();notice();
            };
            actions.append(b);
        }
        editor.append(actions,field('标题','title','devItemTitle',80,item),field('开发要求','task','devItemTask',2200,item,3),
            field('验收条件','acceptance','devItemAcceptance',900,item,2));
        if(i>0) {
            const deps=node('fieldset','dev-deps');
            deps.append(node('legend','','前置任务 · 可多选'));
            d.items.slice(0,i).forEach((p,n)=>{
                const label=node('label'),cb=node('input');
                cb.type='checkbox';cb.checked=item.depends.includes(p.id);
                cb.onchange=()=>{
                    if(cb.checked)item.depends.push(p.id);
                    else item.depends=item.depends.filter(k=>k!==p.id);
                    save();drawList();
                };
                label.append(cb,document.createTextNode((n+1)+'  '+p.title));deps.append(label);
            });
            editor.append(deps);
        }
    }
    function render(){sync();drawList();drawEditor()}
    function tab(queue){
        dialog.scrollTop=0;
        id('devPlan').hidden=queue;
        id('devQueue').hidden=!queue;
        id('devPlanTab').setAttribute('aria-pressed',String(!queue));
        id('devQueueTab').setAttribute('aria-pressed',String(queue));
        notice();
        if(queue)window.tetraQueue.render();
        else sync();
    }
    function show(draftText='',queue=false) {
        if(!hydrated){void api.ready.then(()=>show(draftText,queue));return}
        if(!api.project)return;
        projectId=api.project.id;
        if(!drafts.has(projectId)){
            try{
                const saved=api.project.developmentDraft;
                drafts.set(projectId,saved?window.TetraRecovery.draft(saved):fresh());
            }catch(e){errors.set(projectId,e.message);drafts.set(projectId,fresh())}
        }
        const d=current();
        const text=draftText.trim();
        if(text && d.goal!==text && !planning && (!d.goal || confirm('用此需求替换当前未提交的拆解草稿？'))){
            if(text.length>4000)return api.announce('需求超过 4000 字，请先精简。');
            drafts.set(projectId,{...fresh(),goal:text});save();
        }
        goal.value=current().goal;
        saveStatus();
        render();
        if(!dialog.open)dialog.showModal();
        tab(queue);
        if(queue){id('devQueueTab').focus({preventScroll:true});return}
        notice(planning?'规划中，可关闭面板，完成后再查看。':'');
        goal.focus();
    }
    function apply(items,source,raw) {
        drafts.set(projectId,{...current(),items,selected:0,origin:source,generatedFor:raw});
        save();render();
        notice('已生成 '+items.length+' 个任务。请检查要求、验收条件和依赖。');
    }
    function replaceAllowed() {
        return !current().items.length || confirm('重新拆解将替换当前草稿中的子任务，继续吗？');
    }
    async function generate(useAI) {
        if(planning||!active())return;
        if(useAI && window.tetraQueue?.busy)return notice('请在队列暂停后使用只读规划。',true);
        const owner=projectId;
        try {
            const raw=plan.goal(goal.value);
            if(!useAI) {
                const items=plan.local(raw);
                if(replaceAllowed())apply(items,'本地拆解 · 未调用模型',raw);
                return;
            }
            const agent=id('devPlanner').value;
            if(!['codex','claude'].includes(agent)||api.getExecutionMode()!=='cli'||api.latest?.desktopOnly?.includes(agent))
                return notice('请使用 CLI 直连并选择已启用 CLI 的规划成员。本地拆解始终可用。',true);
            if([...api.runningTasks().values()].some(r=>r.agent===agent))return notice('该成员正在执行任务。',true);
            const name=api.members.find(m=>m.id===agent).name;
            if(!replaceAllowed()||!confirm('由'+name+'使用只读 CLI 拆解本次需求？将发送总需求并消耗一次模型调用。结果只进入可编辑草稿。'))return;
            const job=planning={agent,id:crypto.randomUUID(),folder:api.workingFolder,owner};
            sync();notice('正在由'+name+'只读规划…');
            api.registerExternalRun(job.id,{index:api.members.findIndex(m=>m.id===agent),projectId:owner,agent});
            try {
                const res=await api.request('cliRun',{agent,permissionMode:'readonly',managedTask:true,enableSession:false,runId:job.id,
                    folder:job.folder,prompt:plan.prompt(raw)});
                if(!active() || owner!==projectId || api.workingFolder!==job.folder || job.cancelled || goal.value.trim()!==raw)
                    return;
                if(!res.ok || res.cancelled || res.timedOut)throw Error(res.status||'只读规划失败。');
                apply(plan.fromReply(res.output,res.truncated),name+' · 只读规划',raw);
            } finally {
                api.unregisterExternalRun(job.id);
                planning=null;
                if(active())sync();
            }
        } catch(e){ if(owner===projectId)notice(e.message,true) }
    }
    goal.oninput=()=>{current().goal=goal.value;save()};
    id('devLocal').onclick=()=>void generate(false);
    id('devAI').onclick=()=>void generate(true);
    id('devStopPlan').onclick=()=>{
        if(!planning)return;
        planning.cancelled=true;
        notice('已停止规划，保留原草稿。');
        void api.request('cliCancel',{runId:planning.id});
    };
    id('devAdd').onclick=()=>{
        const d=current();
        if(d.items.length>=plan.max)return;
        d.items.push(plan.make('',d.items.at(-1)));d.selected=d.items.length-1;
        d.origin='手动编辑';save();render();id('devItemTitle').focus();
    };
    id('devClear').onclick=()=>{
        if(!confirm('清空当前项目的拆解草稿？'))return;
        drafts.set(projectId,fresh());goal.value='';save();render();notice();
    };
    id('devUse').onclick=()=>{
        try {
            const d=current(),item=d.items[d.selected];
            plan.validate(d.items);
            const input=id('pipelineTask');
            const next=[item.title,item.task,'验收条件',item.acceptance].join('\n');
            if(input.disabled || next.length>input.maxLength)throw Error('当前流水线忙碌或内容超长。');
            if(item.depends.length && !confirm('本项有前置任务。已确认前置任务完成，要单独填入流水线吗？'))return;
            if(input.value.trim()&&input.value!==next&&!confirm('替换流水线中的原任务草稿？'))return;
            dialog.close();
            window.tetraPipeline.open();
            input.value=next;input.dispatchEvent(new Event('input'));
        }catch(e){notice(e.message,true)}
    };
    id('devClose').onclick=()=>dialog.close();
    id('devPlanTab').onclick=()=>tab(false);
    id('devQueueTab').onclick=()=>tab(true);
    dialog.addEventListener('keydown',e=>{
        if(e.key!=='ArrowUp' && e.key!=='ArrowDown')return;
        const tag=document.activeElement?.tagName;
        if(tag==='INPUT' || tag==='TEXTAREA' || tag==='SELECT')return;
        if(!id('devPlan').hidden){
            const d=current();
            if(!d?.items?.length)return;
            e.preventDefault();
            const next=Math.max(0,Math.min(d.items.length-1,d.selected+(e.key==='ArrowDown'?1:-1)));
            if(next!==d.selected){d.selected=next;render();save();}
        } else if(typeof window.tetraQueue?.stepSelect==='function'){
            e.preventDefault();
            window.tetraQueue.stepSelect(e.key==='ArrowDown'?1:-1);
        }
    });
    id('openDevelopment').onclick=()=>show('',!!window.tetraQueue?.needsAttention);
    id('planFromPipeline').onclick=()=>show(id('pipelineTask').value);
    document.addEventListener('tetra-project-view',()=>{
        if(dialog.open && !active())dialog.close();
    });
    document.addEventListener('tetra-workspace-imported',()=>{
        dialog.close();drafts.clear();errors.clear();projectId='';
    });
    window.tetraDevelopment={open:show,tab,notice,node,active,sync,current,get saving(){return writing||pending.size>0},
        get planning(){return !!planning}};
})();
