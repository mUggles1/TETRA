const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const window = {};
vm.runInNewContext(fs.readFileSync(__dirname+'/development-plan.js','utf8'),{window,crypto:global.crypto});
const p = window.TetraPlan;
const list = p.local('发布播放器\n1. 修复进度 1.5 秒抖动\n验收：进度单调递增\n2、校正字幕\n3) 增加导出');
assert.equal(list.length,3);
assert.equal(list[0].acceptance,'进度单调递增');
assert.match(list[0].task,/1\.5 秒/);
assert.equal(list[2].depends[0],list[1].id);
assert.equal(p.local('先整理输入，再处理音轨，最后导出').length,3);
assert.equal(p.local('检查「引号；文本」；保存').length,2);
assert.equal(p.local('解析 \x60a;b\x60；保存').length,2);
assert.equal(p.local('修复路径 C:\\data\\file.txt').length,1);
assert.equal(p.local('新增预览\n增加导出').length,2);
assert.equal(p.local('- [ ] 渲染预览\n- [ ] 增加导出').length,2);
assert.equal(p.local('一、渲染预览\n二、增加导出').length,2);
assert.equal(p.local('修复列表\n\x60\x60\x60js\na();b();\n\x60\x60\x60\n导出结果').length,2);
assert.throws(()=>p.local(' '));
assert.throws(()=>p.local(Array(14).fill('新增预览').join('\n')));
assert.throws(()=>p.local('x'.repeat(4001)));
assert.equal(Array.from(p.local('🌟'.repeat(60))[0].title).join('').includes('\uFFFD'),false);
const sample=[{title:'甲', task:'修正',acceptance:'通过',after:[]},{title:'乙', task:'验证',acceptance:'零错误',after:[1]}];
const parse=tasks=>p.fromReply(JSON.stringify({tasks}));
const a=parse(sample);
assert.equal(a[1].depends[0],a[0].id);
assert.equal(p.fromReply('\x60\x60\x60json\n'+JSON.stringify({tasks:sample})+'\n\x60\x60\x60').length,2);
assert.throws(()=>p.fromReply('通过 '+JSON.stringify({tasks:sample})));
assert.throws(()=>p.fromReply(JSON.stringify({tasks:sample}),true));
for(const bad of [[],null,[null],Array(13).fill(sample[0]),[{...sample[0],after:[1]}],[{...sample[0],after:[2]},sample[1]],
    [sample[0],{...sample[1],after:[1,1]}],[sample[0],{...sample[1],after:[0]}],
    [{...sample[0],command:'run unapproved'}],[{...sample[0],acceptance:' '}],[{...sample[0],title:'x'.repeat(81)}]]) {
    assert.throws(()=>parse(bad));
}
assert.throws(()=>p.validate([list[1],list[0]]));
assert.throws(()=>p.validate([list[0],list[0]]));
assert.throws(()=>p.validate([{...list[0],task:'\0'}]));
assert.match(p.prompt('添加字幕'),/添加字幕/);
console.log('[PASS] Development plan parsing, limits, untrusted replies and dependency ordering');
