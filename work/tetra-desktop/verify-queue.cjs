const assert=require('node:assert/strict');
const fs=require('node:fs'),vm=require('node:vm');
const window={},storage=new Map(),localStorage={
    getItem:k=>storage.get(k)??null,setItem:(k,v)=>storage.set(k,v),removeItem:k=>storage.delete(k)
};
const env={window,localStorage,crypto:global.crypto,TextEncoder,navigator:{locks:{request:(_key,fn)=>fn()}}};
for(const file of ['development-plan','development-queue','workspace'])
    vm.runInNewContext(fs.readFileSync(__dirname+'/'+file+'.js','utf8'),env,{filename:file+'.js'});
const plan=window.TetraPlan,q=window.TetraQueue;
const folder='D:\\QA',goal='标题规范\n1. 修复开头空格\n2. 检查换行';
const draft={goal,items:plan.local(goal),generatedFor:goal};
const project={id:'one',taskQueue:[{id:'old'}]};
assert.equal(q.read(project).length,0);
assert.throws(()=>q.enqueue(project,draft,''),/目录/);
assert.throws(()=>q.enqueue(project,{...draft,goal:'换了需求'},folder),/重新拆解/);
const [first,next]=q.enqueue(project,draft,folder);
assert.equal(q.read(project).length,2);
assert.equal(project.taskQueue[0].id,'old');
assert.equal(next.depends[0],first.id);
assert.notEqual(next.id,draft.items[1].id);
assert.equal(q.batch(project,folder).length,2);
assert.throws(()=>q.batch(project,'D:\\OTHER'),/目录/);
assert.throws(()=>q.enqueue(project,draft,folder),/重复/);
assert.throws(()=>q.remove(project,first.id),/依赖/);
assert.throws(()=>q.start(project,next.id,'R2'),/前置/);
q.start(project,first.id,'R1');
assert.throws(()=>q.start(project,first.id,'R1'),/等待/);
assert.throws(()=>q.finish(project,first.id,'stale',{state:'done'}),/更新/);
q.finish(project,first.id,'R1',{state:'failed',error:'测试失败'});
assert.throws(()=>q.batch(project,folder),/重试/);
q.retry(project,first.id);
q.start(project,first.id,'R3');
q.finish(project,first.id,'R3',{state:'done',summary:'通过',review:'通过',tests:2});
assert.equal(first.tries,2);
assert.equal(q.batch(project,folder).length,1);
assert.match(q.prompt(project,next),/标题规范/);
assert.match(q.prompt(project,next),/通过/);
q.clearDone(project);
assert.equal(q.read(project).length,2);
assert.throws(()=>q.read({developmentQueue:{version:99,items:[]}}),/版本/);
const broken=structuredClone(project);
broken.developmentQueue.items[0].depends=[next.id];
assert.throws(()=>q.read(broken),/依赖/);
q.remove(project,next.id);
q.clearDone(project);
assert.equal(q.read(project).length,0);
const huge={};
for(let i=0;i<30;i++)q.enqueue(huge,{...draft,goal:goal+i,generatedFor:goal+i},folder);
assert.throws(()=>q.enqueue(huge,draft,folder),/60/);
async function persistence(){
    const store=window.TetraWorkspace;
    await assert.rejects(()=>store.update(s=>{s.projects[0].extra=1},true),/磁盘/);
    assert.equal(localStorage.getItem(store.key),null);
    store.setPersister(async()=>true);
    await store.update(s=>{s.projects[0].extra=2},true);
    const before=localStorage.getItem(store.key);
    store.setPersister(async()=>false);
    await assert.rejects(()=>store.update(s=>{s.projects[0].extra=3},true),/磁盘/);
    assert.equal(localStorage.getItem(store.key),before);
    store.setPersister(async()=>{throw Error('unavailable')});
    await assert.rejects(()=>store.update(s=>{s.projects[0].extra=4},true));
    assert.equal(localStorage.getItem(store.key),before);
    console.log('PASS development queue: pinning, dependencies, stale writes, retries, capacity, durable disk barrier');
}
{
    const p={id:'p'},r={id:'task',folder,planId:'plan',runId:'run',state:'done',tests:2,review:'passed',
        isolationMode:'worktree',batchId:'batch',taskKey:'key',verifiedTree:'tree',verifiedCommit:'commit',inputCommit:'base',
        workDir:'worktree',inputRef:'input',verifiedRef:'verified',adoptionId:'adoption',adoptedAt:123};
    assert.equal(q.cleaned(p,r),false);
    r.cleanupPending=q.planCleanup(p,r,'operation');
    assert.equal(q.cleaned(p,r),false);
    assert.throws(()=>q.finishCleanup(p,r,'stale',true),/过期/);
    q.finishCleanup(p,r,'operation',false);
    assert.equal(r.workDir,'worktree');
    assert.equal(q.cleaned(p,r),false);
    r.cleanupPending=q.planCleanup(p,r,'confirmed');
    q.finishCleanup(p,r,'confirmed',true);
    assert.equal(q.cleaned(p,r),true);
    for(const field of ['id','planId','folder','adoptionId','adoptedAt','taskKey','batchId','runId','verifiedTree','verifiedCommit','inputCommit','review','tests'])
        assert.equal(q.cleaned(p,{...r,[field]:null}),false,'incomplete receipt '+field);
    assert.equal(q.cleaned({id:'other'},r),false);
    r.cleanupReceipt.rolledBackAt=456;delete r.adoptedAt;delete r.adoptionId;
    assert.equal(q.cleaned(p,r),true);
    q.clearIsolationResult(r,true);
    assert.equal(q.cleaned(p,r),false);
}
persistence().catch(error=>{console.error(error);process.exitCode=1});
