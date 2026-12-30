const assert = require('node:assert/strict');
const { mount } = require('./task-center-fixture.cjs');

const view = mount();

assert.match(view.text(), /ALPHA/, '初始渲染应显示原始回执');
assert.doesNotMatch(view.text(), /BRAVO/, '初始渲染不应提前显示替换后的回执');

view.entry.receipt = 'BRAVO';
view.refresh();

assert.match(view.text(), /BRAVO/, '回执替换并 refresh 后应显示新内容');
assert.doesNotMatch(view.text(), /ALPHA/, '回执替换并 refresh 后不应残留旧内容');

const redraws = view.redraws();
view.refresh();
assert.equal(view.redraws(), redraws, '内容不变时 refresh 不应增加重绘次数');

view.entry.receipt = undefined;
view.entry.error = '错误甲';
view.refresh();
assert.match(view.text(), /错误甲/, '失败记录应显示初始错误文案');

view.entry.error = '错误乙';
view.refresh();
assert.match(view.text(), /错误乙/, '同 ID 等长错误文案替换后应显示新内容');
assert.doesNotMatch(view.text(), /错误甲/, '错误文案替换后不应残留旧内容');

view.project.name = 'NOVA';
view.refresh();
assert.match(view.status(), /NOVA/, '项目改名后状态栏应显示新项目名');
assert.match(view.text(), /NOVA/, '项目改名后任务卡片应显示新项目名');

view.entry.error = undefined;
view.jobs.set('run-1', {itemId:'live', id:'live', agent:'codex', task:'实时任务', output:'增量甲'});
view.refresh();
assert.match(view.text(), /增量甲/, '实时任务初始输出应显示');
const liveRedraws = view.redraws();
view.jobs.get('run-1').output = '增量乙';
view.refresh();
assert.match(view.text(), /增量乙/, '内容键不变时 data-live 输出应增量更新');
assert.doesNotMatch(view.text(), /增量甲/, 'data-live 增量更新后不应残留旧输出');
assert.equal(view.redraws(), liveRedraws, 'data-live 增量更新不应触发重绘');
