const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const {composeContext} = vm.runInNewContext(fs.readFileSync(__dirname + "/context.js","utf8")+"\n;({composeContext})");
for (const limit of [3900,11400,11500]) {
    for (const count of [2,4,8]) {
        const candidates = Array.from({length:count}, (_,i)=>({label:"成员"+i,body:"HEAD"+i+"🌟".repeat(6000)+"END"+i}));
        const prompt=composeContext("任务"+"T".repeat(120),candidates,"请完成评审",limit);
        assert(prompt.length<=limit && prompt.endsWith("请完成评审") && prompt.includes("已节选"));
        assert(!/[\uD800-\uDFFF]/u.test(prompt));
        candidates.forEach((_,i)=>assert(prompt.includes("成员"+i) && prompt.includes("HEAD"+i) && prompt.includes("END"+i)));
    }
}
assert.throws(()=>composeContext('任务'.repeat(2000),[],'评审',3900),/超出/);

// Odd spare capacity must not be allocated twice.
{
    const sections = [
        {label: '甲', body: 'a'.repeat(101)},
        {label: '乙', body: 'b'.repeat(101)},
    ];
    const header = '奇数余量';
    const instruction = '结束';
    const fixed = fixedLength(header, sections, instruction);
    const prompt = composeContext(header, sections, instruction, fixed + 201);
    assert.equal(prompt.length, fixed + 201);
    const first = prompt.slice(prompt.indexOf('甲\n') + 2, prompt.indexOf('\n乙\n'));
    const second = prompt.slice(prompt.indexOf('乙\n') + 2, prompt.length - instruction.length - 1);
    assert.equal(first.length, 100);
    assert.equal(second.length, 101);
}

// Regression boundaries: the per-section floor includes the excerpt marker.
{
    const header = '临界';
    const instruction = '结束';
    const section = {label: '一段', body: 'x'.repeat(101)};
    const fixed = fixedLength(header, [section], instruction);
    const prompt = composeContext(header, [section], instruction, fixed + 101);
    assert(prompt.length <= fixed + 101);
    assert(prompt.includes(section.body));
}
{
    const header = '底线';
    const instruction = '结束';
    const sections = [
        {label: '长段', body: 'a'.repeat(110)},
        {label: '空段', body: ''},
    ];
    const fixed = fixedLength(header, sections, instruction);
    assert.doesNotThrow(() => composeContext(header, sections, instruction, fixed + 100));
    assert.throws(() => composeContext(header, sections, instruction, fixed + 99), /超出/);
}
{
    const header = '公平';
    const instruction = '结束';
    const sections = [
        {label: '短', body: 's'},
        {label: '长一', body: '1'.repeat(2000)},
        {label: '长二', body: '2'.repeat(3000)},
    ];
    const fixed = fixedLength(header, sections, instruction);
    const prompt = composeContext(header, sections, instruction, fixed + 401);
    assert(prompt.length <= fixed + 401);
    assert(prompt.includes('已节选'));
    const first = prompt.indexOf('长一\n') + 3;
    const second = prompt.indexOf('长二\n') + 3;
    const endFirst = prompt.indexOf('\n长二\n');
    assert(Math.abs((endFirst - first) - (prompt.length - 1 - second - instruction.length)) <= 2);
}

function fixedLength(header, sections, instruction) {
    return [header, ...sections.map(s => s.label + '\n'), instruction].join('\n').length;
}

// Uneven reports must remain byte-for-byte complete when their total fits.
{
    const sections = [
        {label: '短段', body: 'S'},
        {label: '长段', body: 'HEAD🌟MID-' + '长'.repeat(1200) + '-TAIL'},
        {label: '空段', body: ''},
    ];
    const header = '不均匀回执';
    const instruction = '保留完整';
    const prompt = composeContext(header, sections, instruction,
        fixedLength(header, sections, instruction) + sections.reduce((n, s) => n + s.body.length, 0));
    for (const section of sections) assert(prompt.includes(section.body));
    assert(!prompt.includes('已节选'));
    assert(prompt.includes('空段\n'));
}

// Exact fit, UTF-16 length, order and emoji must all be preserved.
{
    const sections = [
        {label: '一', body: 'A😀中'},
        {label: '二', body: 'B🌟MID-END'},
    ];
    const header = '刚好';
    const instruction = '结束';
    const prompt = composeContext(header, sections, instruction,
        fixedLength(header, sections, instruction) + sections[0].body.length + sections[1].body.length);
    assert.equal(prompt.length,
        fixedLength(header, sections, instruction) + sections[0].body.length + sections[1].body.length);
    assert(prompt.indexOf('一\n') < prompt.indexOf('二\n'));
    assert(prompt.includes('A😀中') && prompt.includes('B🌟MID-END'));
    assert(!/[\uD800-\uDFFF]/u.test(prompt));
}

// When over limit, every short section keeps its full body and the spare
// capacity is available to the long section; only an impossible baseline throws.
{
    const sections = [
        {label: '短', body: 'short🌈'},
        {label: '长', body: 'HEAD-' + 'x'.repeat(500) + '-MID-' + 'y'.repeat(500) + '-END'},
        {label: '空', body: ''},
    ];
    const header = '超限公平';
    const instruction = '继续';
    const fixed = fixedLength(header, sections, instruction);
    const baseline = sections.reduce((n, s) => n + Math.min(100, s.body.length), 0);
    const prompt = composeContext(header, sections, instruction, fixed + baseline + 180);
    assert(prompt.length <= fixed + baseline + 180);
    assert(prompt.includes('short🌈'));
    assert(prompt.includes('HEAD-') && prompt.includes('-END'));
    assert(prompt.includes('已节选'));
    assert(!/[\uD800-\uDFFF]/u.test(prompt));
    assert.throws(() => composeContext(header, sections, instruction, fixed + baseline - 1), /超出/);
}
console.log("Context regression passed");
