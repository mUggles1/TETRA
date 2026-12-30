const assert=require('node:assert/strict');
const fs=require('node:fs'),vm=require('node:vm');
const window={};
for(const file of ['development-plan','development-queue','development-recovery'])
    vm.runInNewContext(fs.readFileSync(__dirname+'/'+file+'.js','utf8'),{window,crypto:global.crypto},{filename:file+'.js'});
const plan=window.TetraPlan,q=window.TetraQueue,recovery=window.TetraRecovery;
const goal='第一次实现\n下一项',folder='D:\\QA',draft={goal,items:plan.local(goal),generatedFor:goal,selected:1,origin:'本地'};
const copy=recovery.draft({...draft,ticket:'no',command:'no'});
assert.equal(copy.items.length,2);
assert.equal(copy.selected,1);
assert.equal(copy.ticket,undefined);
assert.equal(copy.command,undefined);
assert.equal(recovery.draft({...draft,selected:9}).selected,0);
assert.throws(()=>recovery.draft({...draft,items:[draft.items.at(-1)]}),/依赖/);
function fixture(){
    const project={id:'a'};
    const [a]=q.enqueue(project,draft,folder);
    q.start(project,a.id,'first');
    a.phase='最终复测结束';
    const testResult={exitCode:0,ok:true,started:true,at:123};
    const handoffs=['claude','codex'].map((agent,i)=>({
        agent,id:'receipt'+i,pipelineStep:2-i,pipelineTotal:2,projectId:'a',pipelineId:'first',developmentTaskId:a.id,
        developmentFolder:folder,developmentAttempt:0,receipt:'evidence',mode:'cli',cliState:'ok',testResult:{...testResult},
        ...(!i?{reviewResult:{verdict:'pass'}}:{})
    }));
    return {state:{projects:[project],handoffs},a,project};
}
const success=fixture();
assert.equal(recovery.reconcile(success.state).completed,1);
assert.equal(success.a.state,'done');
assert.equal(q.batch(success.project,folder).length,1);
assert.equal(recovery.reconcile(success.state).completed,0);
for(const change of [
    (a,h)=>h.pop(),(a,h)=>h.shift(),(a,h)=>h.push({...h[0]}),
    (a,h)=>h[0].testPending=true,(a,h)=>h[0].testResult.timedOut=true,(a,h)=>h[0].reviewResult.verdict='rework',
    (a,h)=>h[0].developmentFolder='other',(a,h)=>h[0].testResult.exitCode=9,(a,h)=>h[0].agent='codex',
    (a,h)=>h[1].projectId='other',(a,h)=>h[1].pipelineId='stale',(a,h)=>h[1].developmentAttempt=1,
    (a,h)=>h[1].testResult.started=false,(a,h)=>h[1].testResult.cancelled=true,(a,h)=>h[1].cliState='failed',
    (a,h)=>a.phase='大白龙实现',(a,h)=>a.reworks=2
]){
    const {state,a,project}=fixture();
    change(a,state.handoffs);
    assert.equal(recovery.reconcile(state).interrupted,1);
    assert.equal(a.state,'interrupted');
    assert.throws(()=>q.batch(project,folder),/重试/);
    assert.equal(recovery.reconcile(state).interrupted,0);
}
const resume=fixture();
resume.state.handoffs.length=0;
recovery.reconcile(resume.state);
q.start(resume.project,resume.a.id,'verify',true);
assert.equal(resume.a.verifyOnly,true);
assert.throws(()=>q.start(resume.project,resume.project.developmentQueue.items[1].id,'invalid',true));
recovery.reconcile(resume.state);
assert.equal(resume.a.state,'interrupted');
console.log('PASS fresh consent, restart correlation, idempotence, draft and incomplete checkpoint handling');
