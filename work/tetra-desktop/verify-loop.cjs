const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const { webcrypto } = require('node:crypto');
const window = {};
vm.runInNewContext(fs.readFileSync(__dirname+'/workflow-loop.js','utf8'), { window, crypto:webcrypto });
const loop = window.TetraLoop;
const token = loop.newToken();
const pass = token+' PASS';
const fail = token+' REWORK';
const verdict = (text,cut=false)=>loop.parse(text,token,cut).verdict;
assert.equal(verdict('已核对变更，边界测试通过。\n'+pass), 'pass');
assert.equal(verdict('请修正非法日期。\r\n'+fail+'\r\n'), 'rework');
assert.equal(verdict('已核对\n'+pass,true), 'invalid');
for(const bad of ['','通过',pass,fail,'同意 '+pass,'x\n'+fail+'\n'+pass, 'x\n'+pass+'\n'+pass,
    'x\n'+pass+'\n备注', 'x\n'+pass+'。', 'x\n'+pass.toLowerCase(), 'x\n'+loop.newToken()+' PASS',
    'x\n'+loop.newToken()+' PASS\n'+pass,'x\n```\n'+pass+'\n```','x\n'+token+' MAYBE']) {
    assert.equal(verdict(bad),'invalid',bad);
}
const steps = [{agent:'claude',readOnly:true}, {agent:'codex'}, {agent:'claude',readOnly:true}];
const valid = { steps, handoffMode:'auto' };
assert.equal(loop.validate(valid,2),'');
for(const n of [0,-1,1.5,6,NaN,Infinity]) assert.ok(loop.validate(valid,n));
for(const s of [steps.slice(1).reverse(),steps.slice(0,1),[steps[1],steps[1],steps[2]],
        [{agent:'claude'},steps[2]],[{...steps[1],pauseAfter:true},steps[2]]]) {
    assert.ok(loop.validate({...valid,steps:s},2));
}
assert.ok(loop.validate({...valid,handoffMode:'manual'},1));
const red = {started:true, ok:false, exitCode:1};
assert.ok(loop.canReturn(red));
for(const t of [{exitCode:9009},{started:false},{exitCode:0},{timedOut:true},{cancelled:true},{ok:true},{exitCode:-1}])
    assert.equal(loop.canReturn({...red,...t}),false);
console.log('[PASS] TETRA loop verdict, role constraints, test failure classification');
