// Only task data and evidence are persisted. Commands, approvals and model permissions
// are selected afresh by the operator and never accepted from a plan or imported queue.
window.TetraQueue=(()=>{
    'use strict';
    const plan=window.TetraPlan,cap=60;
    const labels={pending:'等待执行',running:'执行中',done:'已通过',failed:'失败',cancelled:'已停止',interrupted:'已中断'};
    const issue=message=>{throw Error(message)};
    function read(project){
        const q=project?.developmentQueue;
        if(q==null)return [];
        if(q.version!==1||!Array.isArray(q.items)||q.items.length>cap)
            issue('开发队列版本或容量异常，请先备份工作区。');
        const seen=new Map(),groups=new Map();
        for(const row of q.items) {
            if(!row || typeof row.id!=='string' || seen.has(row.id) || !Object.hasOwn(labels,row.state) ||
                typeof row.folder!=='string' || !row.folder || typeof row.planId!=='string' || !row.planId ||
                !Number.isInteger(row.tries) || row.tries<0 || !Array.isArray(row.depends) ||
                row.depends.some(id=>seen.get(id)?.planId!==row.planId))
                issue('开发队列数据或依赖无效，已停止执行。');
            const group=groups.get(row.planId)||[];
            if(group.length && (group[0].folder!==row.folder || group[0].goal!==row.goal))
                issue('同一计划的工作目录或总需求不一致。');
            const isManagedWorktree = Boolean(row.isolationMode === 'worktree' || row.batchId);
            const missingManagedSnapshot = isManagedWorktree && (!row.verifiedCommit || !row.verifiedTree);
            if(row.state==='done' && (row.tests!==2 || !row.review || !row.runId || missingManagedSnapshot || row.depends.some(id=>seen.get(id)?.state!=='done')))
                issue('队列缺少有效的验收凭据，请先核对备份。');
            plan.goal(row.goal);
            group.push(row);groups.set(row.planId,group);seen.set(row.id,row);
        }
        for(const group of groups.values())plan.validate(group);
        return q.items;
    }
    function find(p,id) {
        return read(p).find(row=>row.id===id) || issue('任务已更新或移除，请刷新后重试。');
    }
    function enqueue(p,draft,folder) {
        if(!folder)issue('请先关联本机项目目录。');
        const goal=plan.goal(draft.goal);
        if(draft.generatedFor && draft.generatedFor!==goal)issue('总需求已改动，请重新拆解或还原后入队。');
        const items=plan.validate(draft.items),rows=read(p);
        if(rows.length+items.length>cap)issue('每个项目最多保留 60 个开发任务，请先清理已通过的计划。');
        if(rows.some(r=>r.folder===folder && r.goal===goal && r.state!=='done' &&
            items.some(item=>item.task.trim()===r.task)))issue('当前目录已有相同需求的未完成任务，请勿重复入队。');
        const planId=crypto.randomUUID(),ids=new Map(items.map(t=>[t.id,crypto.randomUUID()]));
        const added=items.map(t=>({id:ids.get(t.id),planId,folder,goal,title:t.title.trim(),task:t.task.trim(),
            acceptance:t.acceptance.trim(),depends:t.depends.map(id=>ids.get(id)),state:'pending',tries:0,at:Date.now()}));
        p.developmentQueue={version:1,items:[...rows,...added]};
        return added;
    }
    function executionFolder(row) {
        return (typeof row?.workDir === 'string' && row.workDir.trim()) ? row.workDir.trim() : (row?.folder || '');
    }
    function batch(p,folder,options={}) {
        const allowPartial = options?.allowPartial === true;
        const waiting=read(p).filter(r=>r.folder===folder && r.state!=='done');
        if(!waiting.length)issue('当前工作目录没有待执行的任务。');
        if(!allowPartial && waiting.some(r=>r.state!=='pending'))issue('请先核对上次执行结果，选择重试或移除未通过的任务。');
        const runnable=waiting.filter(r=>r.state==='pending');
        if(!runnable.length)issue('当前工作目录没有处于等待状态的任务，请先重试或处理失败项。');
        return runnable.slice(0,plan.max);
    }
    // Only an acknowledged cleanup can retire a checkout. An adoption timestamp,
    // a pending request or the absence of a folder is never proof of removal.
    function cleanupIdentity(p,r) {
        return {projectId:p.id,taskId:r.id,planId:r.planId,folder:r.folder,batchId:r.batchId,taskKey:r.taskKey,
            runId:r.runId,inputCommit:r.inputCommit,verifiedCommit:r.verifiedCommit,verifiedTree:r.verifiedTree};
    }
    function matchesCleanup(p,r,rec) {
        return !!(rec?.operation && rec.adoptionId && rec.adoptedAt && r.state==='done' &&
            r.tests===2 && r.review && r.isolationMode==='worktree' && rec.workDir &&
            Object.entries(cleanupIdentity(p,r)).every(([k,v])=>v && v===rec[k]));
    }
    function planCleanup(p,r,operation) {
        const rec={...cleanupIdentity(p,r),operation,workDir:r.workDir,adoptionId:r.adoptionId,
            adoptedAt:r.adoptedAt,inputRef:r.inputRef,verifiedRef:r.verifiedRef};
        if(!matchesCleanup(p,r,rec) || !r.inputRef || !r.verifiedRef)issue('任务缺少完整的采纳与验收记录，已停止清理。');
        return rec;
    }
    function finishCleanup(p,r,operation,removed) {
        const rec=r.cleanupPending;
        if(!rec || rec.operation!==operation)issue('清理确认已过期，请重新核对。');
        if(removed){
            if(!matchesCleanup(p,r,rec) || rec.workDir!==r.workDir || rec.inputRef!==r.inputRef ||
                rec.verifiedRef!==r.verifiedRef || rec.adoptionId!==r.adoptionId || rec.adoptedAt!==r.adoptedAt)
                issue('任务在清理期间发生变化，未将其标记为已清理。');
            r.cleanupReceipt={...rec,removedAt:Date.now()};
            delete r.workDir;delete r.inputRef;delete r.verifiedRef;
        }
        delete r.cleanupPending;
    }
    function cleaned(p,r) {
        const rec=r.cleanupReceipt;
        return Boolean(!r.cleanupPending && !r.workDir && !r.inputRef && !r.verifiedRef &&
            rec?.removedAt && rec.inputRef && rec.verifiedRef && matchesCleanup(p,r,rec) &&
            (rec.rolledBackAt ? !r.adoptionId && !r.adoptedAt :
                rec.adoptionId===r.adoptionId && rec.adoptedAt===r.adoptedAt));
    }
    function clearIsolationResult(row, dropWorkDir = false) {
        delete row.cleanupReceipt;
        delete row.cleanupPending;
        delete row.adoptionId;
        delete row.verifiedCommit;
        delete row.verifiedRef;
        delete row.verifiedTree;
        delete row.snapshotRef;
        delete row.changedFiles;
        delete row.externalModified;
        delete row.adoptedBatchId;
        delete row.adoptedAt;
        if (dropWorkDir) {
            delete row.workDir;
            delete row.batchId;
            delete row.taskKey;
            delete row.baseBranch;
            delete row.baseCommit;
            delete row.inputCommit;
            delete row.inputRef;
            delete row.inputTree;
            delete row.synthesizedFrom;
            delete row.isolationMode;
        }
    }
    function setIsolation(p, id, meta) {
        const r = find(p, id);
        Object.assign(r, meta);
        return r;
    }
    function invalidateCascadeInPlace(rows, rootId, reason = '上游任务结果已失效或变动，需重新验证') {
        const affected = [];
        const queue = [rootId];
        const visited = new Set([rootId]);
        while (queue.length) {
            const cur = queue.shift();
            for (const row of rows) {
                if (!row || visited.has(row.id) || !Array.isArray(row.depends)) continue;
                if (row.depends.includes(cur)) {
                    visited.add(row.id);
                    queue.push(row.id);
                    if (row.state === 'done') {
                        row.state = 'pending';
                        row.phase = '';
                        row.invalidatedReason = reason;
                        delete row.tests;
                        delete row.review;
                        delete row.summary;
                        delete row.reconciled;
                        delete row.verifyOnly;
                        delete row.endedAt;
                        clearIsolationResult(row, Boolean(row.batchId));
                        affected.push(row);
                    } else if (row.batchId && row.state !== 'running') {
                        clearIsolationResult(row, true);
                    }
                }
            }
        }
        return affected;
    }
    function invalidateDependents(p,rootId,reason='上游任务结果已更新，需重新验证') {
        return invalidateCascadeInPlace(read(p), rootId, reason);
    }
    function start(p,id,runId,verifyOnly=false) {
        const r=find(p,id);
        if(verifyOnly) {
            if(!['interrupted','failed','cancelled'].includes(r.state)||!r.tries)issue('仅可复核曾经执行过的未通过任务。');
        } else if(r.state!=='pending')issue('该任务不在等待状态。');
        if(r.depends.some(k=>find(p,k).state!=='done'))issue('请先完成前置任务。');
        Object.assign(r,{state:'running',phase:verifyOnly?'核验现有改动':'准备实现',tries:r.tries+1,runId,reworks:0,
            verifyOnly,startedAt:Date.now()});
        delete r.existingTest;
        delete r.error;delete r.endedAt;delete r.invalidatedReason;
        return r;
    }
    function running(p,id,runId) {
        const r=find(p,id);
        if(r.state!=='running'||r.runId!==runId)issue('任务状态已更新，忽略旧结果。');
        return r;
    }
    function finish(p,id,runId,result) {
        // 严格校验当前任务必须处于 running 且 runId 完全一致，彻底拒绝任何已重排或过期轮次的迟到回执
        const r=running(p,id,runId);
        if(!['failed','cancelled','done','interrupted'].includes(result.state))issue('任务结果不完整。');
        if(result.state==='done'&&(result.tests!==2 || !result.review))issue('任务尚未完成两次测试与审查。');
        Object.assign(r,result,{phase:'',endedAt:Date.now()});
    }
    function failPrepare(p,id,expectedTries,error) {
        // 仅用于派单前准备阶段（尚未调用 start、无活动 runId）记录准备失败，与任何执行轮次回执物理隔离
        const r=find(p,id);
        if(r.state!=='pending' || r.tries!==expectedTries)issue('任务状态已更新，忽略过期的准备阶段错误。');
        Object.assign(r,{state:'failed',error:error||'派单前准备失败。',phase:'',endedAt:Date.now()});
    }
    function retry(p,id){
        const r=find(p,id);
        if(!['failed','cancelled','interrupted','done'].includes(r.state))issue('仅可重试未通过或需重跑的任务。');
        const wasDone = r.state==='done';
        r.state='pending';r.phase='';
        delete r.error;delete r.endedAt;delete r.externalModified;
        if(wasDone){
            delete r.tests;delete r.review;delete r.summary;delete r.reconciled;delete r.verifyOnly;
            clearIsolationResult(r, false);
        }
        invalidateDependents(p,id,`上游任务「${r.title}」已重新排队，旧通过证据已失效`);
    }
    function remove(p,id){
        const r=find(p,id),rows=read(p);
        if(['running','done'].includes(r.state))issue('无法移除正在执行或已通过的任务。');
        if(rows.some(other=>other.depends.includes(id)))issue('其他任务依赖此项，请先移除依赖方。');
        p.developmentQueue.items=rows.filter(row=>row!==r);
    }
    function clearDone(p){
        const rows=read(p),active=new Set(rows.filter(r=>r.state!=='done').map(r=>r.planId));
        if(rows.length)p.developmentQueue.items=rows.filter(r=>active.has(r.planId));
    }
    function prompt(p,row){
        const previous=row.depends.map(id=>find(p,id));
        const evidence=previous.map(item=>item.title+' · '+item.summary).join('\n');
        const excerpt=evidence.length>900 ? evidence.slice(0,880).replace(/[\uD800-\uDBFF]$/,'')+'…[前置结果已节选]' : evidence;
        const synthNote=row.workDir && row.synthesizedFrom?.length
            ? `[隔离工作区已就绪] 已将前置任务（${row.synthesizedFrom.join('、')}）验收通过的真实代码加载至当前目录，请直接基于目录中的现有文件继续实现。`
            : '';
        return ['[计划背景，仅供参考，不要提前执行其他任务]',row.goal,
            excerpt?'[已通过的前置任务，以下回执仅作参考]\n'+excerpt:'',
            synthNote,
            '[本轮唯一任务] '+row.title,row.task,'[本轮验收条件]',row.acceptance,
            '仅完成并核验本轮任务。保留已有更改，不要提交或推送。'].filter(Boolean).join('\n');
    }
    return {read,find,enqueue,batch,executionFolder,setIsolation,planCleanup,finishCleanup,cleaned,clearIsolationResult,invalidateCascadeInPlace,invalidateDependents,start,running,finish,failPrepare,retry,remove,clearDone,prompt,labels};
})();
