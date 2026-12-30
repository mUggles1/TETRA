'use strict';
// Controlled JS bridge. No remote command or model is invoked in this suite.
const assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path'), vm = require('node:vm');
const crypto = require('node:crypto');
const hash = text => crypto.createHash('sha256').update(text).digest('hex');
const file = (name, text) => `diff --git a/${name} b/${name}\n--- a/${name}\n+++ b/${name}\n@@ -1 +1 @@\n-before\n+${text}\n`;
const short = file('first.js', 'START_' + 'a'.repeat(4990) + 'MIDDLE_' + 'b'.repeat(4990) + '_END');
const long = file('first.js', 'START_' + '😀'.repeat(7200)) +
    file('next.js', 'MIDDLE_' + 'y'.repeat(12600) + '_END');
const turn = () => new Promise(setImmediate);
async function run({patch=long, result, mutate, joint=true, invalid, cancel=false} = {}) {
    const els = new Map(), requests = [], confirmations = [];
    class El {
        constructor(){this.dataset={}; this.value=''; this.style={};this.classList={toggle(){},add(){},remove(){}}}
        append(){} appendChild(x){return x} replaceChildren(){} setAttribute(){} addEventListener(){}
        showModal(){this.open=true} close(){this.open=false} before(){} querySelector(){return new El()}
        set id(k){els.set(k,this);this.key=k}get id(){return this.key}
    }
    const get = k => {if (!els.has(k)) new El().id=k;return els.get(k)};
    const document = {createElement:()=>new El(),body:new El(),getElementById:get,createTextNode:()=>new El()};
    const folder='target', snapshotHash=hash(patch), fullCommit='5'.repeat(40);
    const files=(patch===long?['first.js','next.js']:['first.js']).map(path=>({path,status:'M',binary:false}));
    const preview={ok:true,baseCommit:'c'.repeat(40),integrationTree:'d'.repeat(40),integrationCommit:fullCommit,
        integrationId:'int-demo',selectedTaskIds:['a'],snapshotHash,requiresReview:true,conflicted:false,
        overall:{patch,patchHash:hash(patch),fileCount:files.length,files,hasChanges:true,truncated:false}};
    invalid?.(preview);
    const app = {workingFolder:folder,project:{id:'p'},getExecutionMode:()=>'cli',latest:{desktopOnly:['gemini','dsh']},
        request:async (type,arg)=>{
            if(type==='gitDevPreview')return preview;
            if(type!=='cliRun')throw Error('Unexpected bridge call '+type);
            requests.push(arg);
            const token=arg.prompt.match(/TETRA_[a-f0-9]{32}/)?.[0];
            const good={ok:true,exitCode:0,truncated:false,output:'Reviewed the supplied diff.\n'+token+' PASS'};
            if(requests.length===1)mutate?.(preview,app);
            return result?.(requests.length,good) || good;
        }};
    const row={folder,id:'a',state:'done',title:'fixture',inputCommit:preview.baseCommit,baseCommit:preview.baseCommit,verifiedCommit:fullCommit,depends:[]};
    const window={tetraDesktop:app,TetraQueue:{read:()=>[row]}};
    const ctx=vm.createContext({window,document,confirm:msg=>{confirmations.push(msg);return !cancel},crypto:crypto.webcrypto,console});
    for(const name of ['workflow-loop.js','workflow-checks.js','development-integration.js'])
        vm.runInContext(fs.readFileSync(path.join(__dirname,name),'utf8'),ctx,{filename:name,timeout:1500});
    window.TetraChecks.renderResult=()=>new El();
    window.tetraIntegration.open(); await turn();
    const state=window.tetraIntegration.state;
    if(joint) state.jointTest={ok:true,started:true,exitCode:0,snapshotHash,integrationCommit:fullCommit};
    get('devIntReviewConflict').onclick();
    for(let n=0;n<15;n++){await turn(); if(!state.busy)break}
    assert.equal(state.busy,false);
    return {requests,confirmations,enabled:!get('devIntAdopt').disabled,receipt:state.conflictReview,preview};
}
function coverage(test,patch) {
    assert.equal(test.enabled,true);
    assert.equal(test.receipt.passed,true);
    const calls=test.requests, tokens=new Set();
    let text='';
    for(const [i,arg] of calls.entries()) {
        const meta=arg.manualReview;
        assert.ok(meta,'Missing review binding');
        assert.equal(arg.agent,'claude');
        assert.equal(arg.permissionMode,'readonly');
        assert.equal(arg.enableSession,false);
        assert.ok(arg.prompt.length<=12000);
        assert.equal(meta.index,i);assert.equal(meta.count,calls.length);
        assert.equal(meta.start,text.length);
        assert.ok(meta.end>meta.start && meta.end<=patch.length);
        assert.ok(arg.prompt.includes(test.preview.integrationCommit) && arg.prompt.includes(test.preview.snapshotHash));
        assert.equal(meta.patchHash,hash(patch));
        assert.ok(arg.prompt.includes(meta.token));
        tokens.add(meta.token);
        const part=arg.prompt.slice(meta.offset,meta.offset+meta.end-meta.start);
        assert.ok(part.isWellFormed(),'Part split a surrogate pair');
        assert.equal(part,patch.slice(meta.start,meta.end));
        text+=part;
    }
    assert.equal(text,patch);
    assert.equal(tokens.size,calls.length);
    assert.equal(test.receipt.parts.length,calls.length);
    assert.equal(test.confirmations.length,1);
    assert.ok(test.confirmations[0].includes(calls.length+' 次'));
}
(async()=>{
    const one=await run({patch:short});coverage(one,short);assert.equal(one.requests.length,1);
    const many=await run();coverage(many,long);assert.ok(many.requests.length>=3);
    for(const invalid of [
        p=>p.overall.truncated=true,p=>p.overall.patch='',p=>p.overall.files.pop(),
        p=>p.overall.files[0].binary=true,p=>p.overall.patch=short,
        p=>p.overall.patch+='\u0000',p=>p.overall.patch+='�',p=>p.targetDrifted=true
    ]){
        const item=await run({invalid});assert.equal(item.enabled,false);assert.equal(item.requests.length,0);
    }
    for(const bad of [
        ok=>({...ok,truncated:true}),ok=>({...ok,output:ok.output.replace('PASS','REWORK')}),
        ok=>({...ok,exitCode:3}),ok=>({...ok,cancelled:true}),ok=>({...ok,timedOut:true}),
        ok=>({...ok,output:'stale\nTETRA_'+'1'.repeat(32)+' PASS'}),()=>{throw Error('disconnected')}
    ]){
        const item=await run({result:(n,ok)=>n===2?bad(ok):ok});
        assert.equal(item.enabled,false);assert.equal(item.requests.length,2);assert.ok(!item.receipt?.passed);
    }
    for(const mutate of [
        p=>p.snapshotHash='e'.repeat(64),p=>p.integrationCommit='8'.repeat(40),p=>p.overall.patch+='tampered',
        p=>p.overall.truncated=true,(_p,app)=>app.project.id='other',(_p,app)=>app.workingFolder='different'
    ]){
        const item=await run({mutate}); assert.equal(item.enabled,false);assert.ok(!item.receipt?.passed);
    }
    const noTest=await run({joint:false});
    assert.equal(noTest.enabled,false);assert.ok(noTest.receipt.passed);
    const cancelled=await run({cancel:true});assert.equal(cancelled.enabled,false);assert.equal(cancelled.requests.length,0);
    console.log('PASS complete review: short, multi-file, surrogate pairs, 8 incomplete, 7 rejected, 6 stale, no joint test, cancelled');
})().catch(error=>{console.error(error);process.exitCode=1});
