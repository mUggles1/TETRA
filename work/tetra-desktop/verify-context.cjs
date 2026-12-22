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
console.log("Context regression passed");
