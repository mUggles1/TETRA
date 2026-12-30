const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function loadScripts(...names) {
    const context = {
        window: {},
        crypto: { randomUUID: () => require('node:crypto').randomUUID() },
        Date, Math, Number, String, Array, Object, Map, Set, JSON, Error, Promise,
        setTimeout, clearTimeout, structuredClone
    };
    context.globalThis = context;
    for (const name of names) {
        const src = fs.readFileSync(path.join(__dirname, name), 'utf8');
        vm.runInNewContext(src, context, { filename: name });
    }
    return context.window;
}

const delay = ms => new Promise(r => setTimeout(r, ms));

async function main() {
    const win = loadScripts('development-plan.js', 'development-queue.js', 'development-scheduler.js');
    const plan = win.TetraPlan;
    const queue = win.TetraQueue;
    const sched = win.TetraScheduler;

    // 1. TetraPlan.parallelPreview 分层与非法依赖检测
    const a = { id: 'a', title: 'A', task: '做 A', acceptance: '测 A', depends: [] };
    const b = { id: 'b', title: 'B', task: '做 B', acceptance: '测 B', depends: [] };
    const c = { id: 'c', title: 'C', task: '做 C', acceptance: '测 C', depends: ['a', 'b'] };
    const preview = plan.parallelPreview([a, b, c]);
    assert.equal(preview.layers.length, 2);
    assert.equal(preview.layers[0].length, 2);
    assert.equal(preview.layers[1].length, 1);
    assert.equal(preview.canParallel, true);

    assert.throws(() => sched.validateGraph([
        { id: 'x', title: 'X', depends: ['y'] },
        { id: 'y', title: 'Y', depends: ['x'] }
    ]), /循环/);
    assert.throws(() => sched.validateGraph([
        { id: 'x', title: 'X', depends: ['x'] }
    ]), /自身/);
    assert.throws(() => sched.validateGraph([
        { id: 'x', title: 'X', depends: ['missing'] }
    ]), /不存在/);
    assert.throws(() => sched.validateGraph([
        { id: 'x', title: 'X', projectId: 'p2', depends: [] }
    ], 'p1'), /跨项目/);

    // 2. 并发上限 2 + 每条 CLI 独占 + 跨任务实现与审查重叠 + C 严格等待 A/B 完成
    {
        const rows = [
            { id: 'a', title: 'A', folder: 'C:\\repo', workDir: 'C:\\wt-a', depends: [], state: 'pending' },
            { id: 'b', title: 'B', folder: 'C:\\repo', workDir: 'C:\\wt-b', depends: [], state: 'pending' },
            { id: 'c', title: 'C', folder: 'C:\\repo', workDir: 'C:\\wt-c', depends: ['a', 'b'], state: 'pending' }
        ];
        const activeByAgent = { codex: 0, claude: 0 };
        let maxCodex = 0, maxClaude = 0, overlapSeen = false;
        const finishedOrder = [];
        let cStartedAfterAB = false;

        const s = sched.create({
            allRows: rows,
            maxConcurrency: 2,
            executeTask: async (row, ctx) => {
                if (row.id === 'c') {
                    cStartedAfterAB = finishedOrder.includes('a') && finishedOrder.includes('b');
                }
                await ctx.acquireAgent('codex');
                try {
                    activeByAgent.codex++;
                    maxCodex = Math.max(maxCodex, activeByAgent.codex);
                    if (activeByAgent.codex > 0 && activeByAgent.claude > 0) overlapSeen = true;
                    await delay(row.id === 'a' ? 20 : 80);
                    if (activeByAgent.codex > 0 && activeByAgent.claude > 0) overlapSeen = true;
                } finally {
                    activeByAgent.codex--;
                    ctx.releaseAgent('codex');
                }

                await ctx.acquireAgent('claude');
                try {
                    activeByAgent.claude++;
                    maxClaude = Math.max(maxClaude, activeByAgent.claude);
                    if (activeByAgent.codex > 0 && activeByAgent.claude > 0) overlapSeen = true;
                    await delay(row.id === 'a' ? 90 : 20);
                    if (activeByAgent.codex > 0 && activeByAgent.claude > 0) overlapSeen = true;
                } finally {
                    activeByAgent.claude--;
                    ctx.releaseAgent('claude');
                }

                finishedOrder.push(row.id);
                return { state: 'done' };
            }
        });
        const snap = await s.start();
        assert.equal(snap.finished, 3);
        assert.equal(maxCodex, 1, 'codex 同时只能运行 1 路');
        assert.equal(maxClaude, 1, 'claude 同时只能运行 1 路');
        assert.equal(overlapSeen, true, '必须出现跨任务 codex 与 claude 重叠');
        assert.equal(cStartedAfterAB, true, 'C 必须在 A 与 B 均完成后才启动');
    }

    // 3. 同目录写入互斥：即使 maxConcurrency=2，同目录任务不得并发写入
    {
        const rows = [
            { id: 'a', title: 'A', folder: 'C:\\same', depends: [], state: 'pending' },
            { id: 'b', title: 'B', folder: 'C:\\same', depends: [], state: 'pending' }
        ];
        let concurrentSameFolder = 0, peakSameFolder = 0;
        const s = sched.create({
            allRows: rows,
            maxConcurrency: 2,
            executeTask: async () => {
                concurrentSameFolder++;
                peakSameFolder = Math.max(peakSameFolder, concurrentSameFolder);
                await delay(40);
                concurrentSameFolder--;
                return { state: 'done' };
            }
        });
        const snap = await s.start();
        assert.equal(snap.finished, 2);
        assert.equal(peakSameFolder, 1, '同目录任务不得同时写入');
    }

    // 4. 单任务失败仅阻塞其下游，无依赖任务照常继续
    {
        const rows = [
            { id: 'a', title: 'A', folder: 'C:\\repo', workDir: 'C:\\wt-a', depends: [], state: 'pending' },
            { id: 'b', title: 'B', folder: 'C:\\repo', workDir: 'C:\\wt-b', depends: [], state: 'pending' },
            { id: 'c', title: 'C', folder: 'C:\\repo', workDir: 'C:\\wt-c', depends: ['a'], state: 'pending' }
        ];
        const ran = [];
        const s = sched.create({
            allRows: rows,
            maxConcurrency: 2,
            executeTask: async row => {
                ran.push(row.id);
                await delay(20);
                return row.id === 'a' ? { state: 'failed', error: 'boom' } : { state: 'done' };
            }
        });
        const snap = await s.start();
        assert.equal(snap.failedCount, 1);
        assert.equal(snap.finished, 1);
        assert.deepEqual(ran.sort(), ['a', 'b']);
        assert.match(snap.waitReasons.c, /阻塞/);
    }

    // 5. 暂停不领取新任务、运行中任务自然完成；单任务取消不打断另一并行任务且拒绝迟到回执
    {
        const rows = [
            { id: 'a', title: 'A', folder: 'C:\\repo', workDir: 'C:\\wt-a', depends: [], state: 'pending' },
            { id: 'b', title: 'B', folder: 'C:\\repo', workDir: 'C:\\wt-b', depends: [], state: 'pending' },
            { id: 'c', title: 'C', folder: 'C:\\repo', workDir: 'C:\\wt-c', depends: [], state: 'pending' }
        ];
        const finished = new Map();
        const s = sched.create({
            allRows: rows,
            maxConcurrency: 2,
            executeTask: async (row, ctx) => {
                if (row.id === 'a') {
                    await delay(30);
                    s.pause();
                    s.cancelTask('a');
                    await delay(40);
                    // 故意模拟迟到返回 done，调度器必须强制落为 cancelled
                    return { state: 'done' };
                }
                await delay(60);
                return { state: 'done' };
            },
            onFinish: (row, ctx, outcome) => {
                finished.set(row.id, outcome.state);
            }
        });
        const snap = await s.start();
        assert.equal(finished.get('a'), 'cancelled', '取消后的迟到回执不得标记通过');
        assert.equal(finished.get('b'), 'done', '另一并行任务必须自然完成');
        assert.equal(finished.has('c'), false, '暂停后不得领取新任务');
        assert.equal(snap.cancelledCount, 1);
        assert.equal(snap.finished, 1);
    }

    // 6. 上游重新排队会级联失效已通过的下游任务，防止沿用旧验证证明
    {
        const project = { id: 'p1', folder: 'C:\\repo' };
        queue.enqueue(project, {
            goal: '上游失效验证',
            items: [
                { id: 't1', title: '上游 A', task: '做 A', acceptance: '测 A', depends: [] },
                { id: 't2', title: '下游 C', task: '做 C', acceptance: '测 C', depends: ['t1'] },
                { id: 't3', title: '无关 B', task: '做 B', acceptance: '测 B', depends: [] }
            ]
        }, 'C:\\repo');
        const [r1, r2, r3] = project.developmentQueue.items;
        for (const [idx, r] of [r1, r2, r3].entries()) {
            r.state = 'done';
            r.tests = 2;
            r.runId = 'run-' + idx;
            r.summary = '实现通过';
            r.review = '审查通过';
        }
        queue.invalidateDependents(project, r1.id, '上游内容已变更');
        assert.equal(r2.state, 'pending', '依赖上游的已通过下游任务必须失效');
        assert.equal(r2.tests, undefined);
        assert.equal(r3.state, 'done', '无关的已通过任务不得被影响');
        // 再模拟 r1 自身失败后重试，确保 read 校验与 retry 均正常通过
        r1.state = 'failed';
        queue.retry(project, r1.id);
        assert.equal(r1.state, 'pending');
        assert.equal(r2.state, 'pending');
        assert.equal(r3.state, 'done');
    }

    // 7. 延迟落盘屏障：下游不得在 onFinish 完成前被领取，且批次不得提前 resolve
    {
        const rows = [
            { id: 'a', title: 'A', folder: 'C:\\a', depends: [], state: 'pending' },
            { id: 'b', title: 'B', folder: 'C:\\b', depends: [], state: 'pending' },
            { id: 'c', title: 'C', folder: 'C:\\c', depends: ['a'], state: 'pending' }
        ];
        let releaseA, releaseB;
        const gateA = new Promise(r => { releaseA = r; });
        const gateB = new Promise(r => { releaseB = r; });
        let savingA;
        const savedAPromise = new Promise(r => { savingA = r; });
        const actions = [];
        let ended = false;
        const s = sched.create({
            allRows: rows,
            maxConcurrency: 2,
            onClaim: async r => { actions.push('claim ' + r.id); },
            executeTask: async r => { if (r.id === 'b') await gateB; return { state: 'done' }; },
            onFinish: async r => {
                if (r.id === 'a') { actions.push('saving a'); savingA(); await gateA; }
                actions.push('saved ' + r.id);
            }
        });
        const doneP = s.start().then(out => { ended = true; return out; });
        await savedAPromise;
        releaseB();
        await delay(30);
        assert.equal(actions.includes('claim c'), false, '上游保存未完成前不得领取下游 C');
        assert.equal(ended, false, '仍有任务正在保存时批次不得提前结束');
        releaseA();
        const snap = await doneP;
        assert.equal(snap.finished, 3);
        assert.equal(actions.indexOf('saved a') < actions.indexOf('claim c'), true);
    }

    // 8. 保存异常必须停止领取下游并拒收旧轮次取消消息
    {
        const rows = [
            { id: 'a', title: 'A', folder: 'C:\\a', depends: [], state: 'pending' },
            { id: 'c', title: 'C', folder: 'C:\\c', depends: ['a'], state: 'pending' }
        ];
        const actions = [];
        const s = sched.create({
            allRows: rows,
            maxConcurrency: 1,
            onClaim: async r => { actions.push('claim ' + r.id); },
            executeTask: async () => ({ state: 'done' }),
            onFinish: async r => { if (r.id === 'a') throw Error('disk full'); }
        });
        let errCaught = null;
        try { await s.start(); } catch (e) { errCaught = e; }
        assert.ok(errCaught && /disk full/.test(errCaught.message));
        assert.equal(actions.includes('claim c'), false, '上游落盘失败后绝不可领取下游 C');

        // 旧轮次迟到取消回执不得覆盖已重排回 pending 的任务
        const proj = { id: 'p-stale' };
        const [t] = queue.enqueue(proj, { goal: '旧回执防护', items: [{ id: 'x', title: 'X', task: '做 X', acceptance: '测 X', depends: [] }] }, 'C:\\repo');
        queue.start(proj, t.id, 'run-1');
        queue.finish(proj, t.id, 'run-1', { state: 'failed', error: 'fail' });
        queue.retry(proj, t.id);
        assert.throws(() => queue.finish(proj, t.id, 'run-1', { state: 'cancelled', error: 'late' }));
        assert.equal(queue.read(proj)[0].state, 'pending');
    }

    // 9. 托管隔离任务缺失验收快照时，重启恢复绝不误判为 done
    {
        const winRec = loadScripts('development-plan.js', 'development-queue.js', 'development-recovery.js');
        const ws = {
            projects: [{
                id: 'p1',
                developmentQueue: {
                    version: 1,
                    items: [{
                        id: 'c1', planId: 'pl1', goal: '托管恢复', folder: 'C:\\repo', workDir: 'C:\\repo-tetra-dev\\b1\\t1',
                        batchId: 'b1', taskKey: 't1', isolationMode: 'worktree',
                        title: '任务 C', task: '做 C', acceptance: '测 C', depends: [],
                        state: 'running', phase: '最终复测结束', tries: 1, reworks: 0, runId: 'run-c1'
                    }]
                }
            }],
            handoffs: [
                { id: 'h1', projectId: 'p1', pipelineId: 'run-c1', developmentTaskId: 'c1', developmentAttempt: 0, developmentFolder: 'C:\\repo-tetra-dev\\b1\\t1', agent: 'codex', mode: 'cli', cliState: 'ok', pipelineStep: 1, pipelineTotal: 2, receipt: 'impl', testResult: { ok: true, started: true, exitCode: 0 } },
                { id: 'h2', projectId: 'p1', pipelineId: 'run-c1', developmentTaskId: 'c1', developmentAttempt: 0, developmentFolder: 'C:\\repo-tetra-dev\\b1\\t1', agent: 'claude', mode: 'cli', cliState: 'ok', pipelineStep: 2, pipelineTotal: 2, receipt: 'ok PASS', reviewResult: { verdict: 'pass' }, testResult: { ok: true, started: true, exitCode: 0 } }
            ]
        };
        const res = winRec.TetraRecovery.reconcile(ws);
        assert.equal(res.interrupted, 1);
        assert.equal(res.completed, 0);
        assert.equal(ws.projects[0].developmentQueue.items[0].state, 'interrupted');
    }

    console.log('verify-parallel.cjs: ALL PASSED (9/9 groups)');
}

main().catch(err => {
    console.error(err);
    process.exit(1);
});
