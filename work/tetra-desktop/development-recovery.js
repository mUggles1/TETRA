// Restoration reads facts, never an executable action, a test ticket or a model permission.
window.TetraRecovery=(()=>{
    'use strict';
    const q=window.TetraQueue,plan=window.TetraPlan;
    function draft(raw){
        if(!raw || (raw.version!=null && raw.version!==1) || !Array.isArray(raw.items) || raw.items.length>plan.max)
            throw Error('此计划草稿的版本或内容无效，请检查工作区备份。');
        const string=(s,max)=>{
            if(typeof s!=='string'||s.length>max)throw Error('草稿字段不完整或过长。');
            return s;
        };
        const prior=new Set();
        const items=raw.items.map(t=>{
            if(!t || !t.id || prior.has(t.id)||!Array.isArray(t.depends)||
                new Set(t.depends).size!==t.depends.length || t.depends.some(id=>!prior.has(id)))
                throw Error('草稿的任务依赖无效，请检查备份。');
            prior.add(t.id);
            // Partially edited / empty fields are valid in a draft. Enqueue validates again.
            return {id:string(t.id,80),title:string(t.title,80),task:string(t.task,2200),
                acceptance:string(t.acceptance,900),depends:t.depends.slice()};
        });
        return {version:1,goal:string(raw.goal,4000),items,origin:string(raw.origin||'',120),
            selected:Number.isInteger(raw.selected)&&items[raw.selected]?raw.selected:0,
            generatedFor:string(raw.generatedFor||'',4000)};
    }
    const passed=test=>test?.ok===true && test.started===true && test.exitCode===0 && !test.cancelled && !test.timedOut;
    function proof(state,p,row) {
        if(!row.runId || row.phase!=='最终复测结束' || !Number.isInteger(row.reworks))return null;
        // 托管 Git Worktree 隔离任务绝不能仅凭两条历史回执推断完成：若缺少已登记的验收快照提交/引用/指纹，必须保持中断待核对！
        const isManagedWorktree = Boolean(row.isolationMode === 'worktree' || row.batchId || row.workDir);
        if (isManagedWorktree && (!row.verifiedCommit || !row.verifiedRef || !row.verifiedTree)) return null;
        const events=state.handoffs.filter(h=>h.projectId===p.id && h.pipelineId===row.runId &&
            h.developmentTaskId===row.id && h.developmentAttempt===row.reworks);
        const expectedFolder = typeof q.executionFolder === 'function' ? q.executionFolder(row) : row.folder;
        if(events.length!==(row.verifyOnly?1:2) || events.some(h=>h.developmentFolder!==expectedFolder ||
            h.mode!=='cli' || h.cliState!=='ok' || h.pipelineTotal!==2 || h.testPending || !passed(h.testResult)))return null;
        const review=events.find(h=>h.agent==='claude' && h.pipelineStep===2 && h.reviewResult?.verdict==='pass');
        const writer=events.find(h=>h.agent==='codex' && h.pipelineStep===1);
        if(!review || typeof review.receipt!=='string' || !review.receipt.trim())return null;
        if(row.verifyOnly) {
            if(row.existingTest?.runId!==row.runId || !passed(row.existingTest.result))return null;
        } else if(!writer || writer.id===review.id)return null;
        const clip=t=>String(t||'').slice(0,500).replace(/[\uD800-\uDBFF]$/,'');
        return {state:'done',summary:row.verifyOnly?'保留现有改动，已重新验收。':clip(writer.receipt),
            review:clip(review.receipt.replace(/\s*TETRA_[a-f0-9]{32} PASS\s*$/,''))||'已通过只读审查',
            tests:2,reconciled:true};
    }
    function reconcile(state){
        const result={completed:0,interrupted:0,invalid:0};
        for(const p of state.projects){
            let rows;
            try{rows=q.read(p)}catch{result.invalid++;continue}
            for(const row of rows) {
                if(row.state!=='running')continue;
                const success=proof(state,p,row);
                if(success) {
                    q.finish(p,row.id,row.runId,success);
                    result.completed++;
                } else {
                    const phase=row.phase||'执行中';
                    const isManaged=Boolean(row.isolationMode==='worktree'||row.batchId||row.workDir);
                    const detail=isManaged && phase==='最终复测结束' && (!row.verifiedCommit||!row.verifiedRef||!row.verifiedTree)
                        ? '中断于验收快照落盘前（缺少已登记的验收提交或指纹）。请先核对隔离目录文件，再选择仅验收现有改动或重新排队。'
                        : '上次中断于「'+phase+'」。请先核对文件与进程，再选择仅验收现有改动或重新排队。';
                    q.finish(p,row.id,row.runId,{state:'interrupted',lastPhase:phase,error:detail});
                    if(typeof q.invalidateCascadeInPlace==='function')
                        q.invalidateCascadeInPlace(rows,row.id,`上游任务「${row.title}」已中断，旧通过证据已失效`);
                    result.interrupted++;
                }
            }
        }
        return result;
    }
    return {draft,reconcile};
})();
