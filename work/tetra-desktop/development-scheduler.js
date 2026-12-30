// Parallel development scheduler: enforces dependency DAG, per-CLI exclusivity
// (one writer + one read-only reviewer at a time, overlapping across tasks),
// per-folder write isolation, bounded concurrency (1..2), pause, single-task cancel,
// and stale/late callback rejection.
window.TetraScheduler = (() => {
    'use strict';

    const normalizeFolder = p => String(p || '').trim().replace(/[\\/]+$/, '').toLowerCase();
    const agentLabel = agent => agent === 'codex' ? '大白龙' : agent === 'claude' ? '大小姐' : agent;

    function detectCycle(rows) {
        const byId = new Map(rows.map(r => [r.id, r]));
        const visiting = new Set();
        const visited = new Set();
        const visit = id => {
            if (visited.has(id)) return false;
            if (visiting.has(id)) return true;
            visiting.add(id);
            const row = byId.get(id);
            for (const dep of row?.depends || []) {
                if (byId.has(dep) && visit(dep)) return true;
            }
            visiting.delete(id);
            visited.add(id);
            return false;
        };
        for (const r of rows) {
            if (visit(r.id)) return true;
        }
        return false;
    }

    function validateGraph(rows, expectedProjectId = null) {
        if (!Array.isArray(rows) || !rows.length) throw Error('待调度任务为空。');
        const byId = new Map();
        for (const row of rows) {
            if (!row || typeof row.id !== 'string' || !row.id) throw Error('存在无效任务标识。');
            if (byId.has(row.id)) throw Error('存在重复的任务标识：' + row.id);
            if (expectedProjectId && row.projectId && row.projectId !== expectedProjectId)
                throw Error('存在跨项目任务引用，已禁止派单。');
            byId.set(row.id, row);
        }
        for (const row of rows) {
            const seen = new Set();
            for (const depId of row.depends || []) {
                if (depId === row.id) throw Error(`任务「${row.title || row.id}」不能依赖自身。`);
                if (seen.has(depId)) throw Error(`任务「${row.title || row.id}」存在重复依赖。`);
                seen.add(depId);
                const dep = byId.get(depId);
                if (!dep) throw Error(`任务「${row.title || row.id}」引用了不存在的前置任务。`);
                if (row.planId && dep.planId && dep.planId !== row.planId)
                    throw Error(`任务「${row.title || row.id}」引用了其他计划的依赖。`);
            }
        }
        if (detectCycle(rows)) throw Error('任务依赖存在循环，已禁止派单。');
        return true;
    }

    function create(options) {
        const {
            allRows,
            targetIds,
            maxConcurrency = 1,
            allowStates = ['pending'],
            resolveFolder = row => row.workDir || row.folder || '',
            onClaim,
            executeTask,
            onFinish,
            onUpdate = () => {},
            onCancelRun = () => {}
        } = options;

        const cap = Math.max(1, Math.min(2, Number(maxConcurrency) || 1));
        const claimableStates = new Set(allowStates);
        const targetSet = new Set(targetIds || allRows.filter(r => claimableStates.has(r.state)).map(r => r.id));
        const statusById = new Map(allRows.map(r => [r.id, r.state]));
        const rowById = new Map(allRows.map(r => [r.id, r]));

        const active = new Map();       // taskId -> ctx
        const pendingSaves = new Set(); // taskIds whose onFinish checkpoint has not yet been acknowledged
        const activeFolders = new Map();// folderKey -> taskId
        const agentOwner = new Map();   // agent -> taskId
        const agentWaiters = new Map(); // agent -> Array<{ taskId, resolve, reject }>
        const claimedOnce = new Set();  // prevent claiming same task twice in one batch
        const waitReasons = new Map();  // taskId -> string
        const timeline = [];            // { taskId, title, stage, agent, runId, pid, folder, startedAtUtc, endedAtUtc, ok, status }

        let started = false;
        let paused = false;
        let stopped = false;
        let persistError = null;
        let finished = 0;
        let failedCount = 0;
        let cancelledCount = 0;
        let doneResolve = null;
        let doneReject = null;
        let donePromise = null;
        let pumping = false;

        function wakeAgent(agent) {
            const queue = agentWaiters.get(agent);
            if (!queue || !queue.length) return;
            while (queue.length && !agentOwner.has(agent)) {
                const next = queue.shift();
                const ctx = active.get(next.taskId);
                if (!ctx || ctx.cancelled || stopped) {
                    next.reject(Error('任务已取消。'));
                    continue;
                }
                agentOwner.set(agent, next.taskId);
                ctx.heldAgents.add(agent);
                ctx.waitingFor = '';
                next.resolve();
                break;
            }
        }

        function releaseAgent(taskId, agent) {
            if (agentOwner.get(agent) === taskId) {
                agentOwner.delete(agent);
                const ctx = active.get(taskId);
                ctx?.heldAgents.delete(agent);
                wakeAgent(agent);
                onUpdate(snapshot());
                void pump();
            }
        }

        function acquireAgent(ctx, agent) {
            if (ctx.cancelled || stopped) return Promise.reject(Error('任务已取消。'));
            if (agentOwner.get(agent) === ctx.taskId) return Promise.resolve();
            if (!agentOwner.has(agent)) {
                agentOwner.set(agent, ctx.taskId);
                ctx.heldAgents.add(agent);
                ctx.waitingFor = '';
                onUpdate(snapshot());
                return Promise.resolve();
            }
            ctx.waitingFor = `等待${agentLabel(agent)}空闲`;
            waitReasons.set(ctx.taskId, ctx.waitingFor);
            onUpdate(snapshot());
            return new Promise((resolve, reject) => {
                const list = agentWaiters.get(agent) || [];
                list.push({ taskId: ctx.taskId, resolve, reject });
                agentWaiters.set(agent, list);
            });
        }

        function computeBlockedUpstream(row) {
            for (const depId of row.depends || []) {
                const st = statusById.get(depId);
                if (st === 'failed' || st === 'cancelled' || st === 'interrupted') {
                    return rowById.get(depId)?.title || depId;
                }
                const depRow = rowById.get(depId);
                if (depRow && st !== 'done') {
                    const nested = computeBlockedUpstream(depRow);
                    if (nested) return nested;
                }
            }
            return '';
        }

        function evaluateWaitingReasons() {
            waitReasons.clear();
            for (const [taskId, ctx] of active.entries()) {
                if (ctx.waitingFor) waitReasons.set(taskId, ctx.waitingFor);
            }
            for (const row of allRows) {
                if (!targetSet.has(row.id) || claimedOnce.has(row.id)) continue;
                const st = statusById.get(row.id);
                if (!claimableStates.has(st)) continue;
                const blockedBy = computeBlockedUpstream(row);
                if (blockedBy) {
                    waitReasons.set(row.id, `上游任务「${blockedBy}」未通过，已阻塞`);
                    continue;
                }
                const missingDeps = (row.depends || []).filter(d => statusById.get(d) !== 'done');
                if (missingDeps.length) {
                    const titles = missingDeps.map(d => rowById.get(d)?.title || d).join('、');
                    waitReasons.set(row.id, `等待前置任务完成：${titles}`);
                    continue;
                }
                if (stopped) {
                    waitReasons.set(row.id, '整批已停止');
                    continue;
                }
                if (paused) {
                    waitReasons.set(row.id, '已暂停，不再领取新任务');
                    continue;
                }
                const folderKey = normalizeFolder(resolveFolder(row));
                if (folderKey && activeFolders.has(folderKey)) {
                    const holder = rowById.get(activeFolders.get(folderKey));
                    waitReasons.set(row.id, `同目录写入互斥，等待「${holder?.title || '前置任务'}」释放目录`);
                    continue;
                }
                if (active.size >= cap) {
                    waitReasons.set(row.id, `已达并行上限（${cap} 项）`);
                    continue;
                }
                if (agentOwner.has('codex')) {
                    waitReasons.set(row.id, '等待大白龙空闲');
                    continue;
                }
            }
        }

        function findNextReady() {
            if (paused || stopped || persistError || active.size >= cap) return null;
            for (const row of allRows) {
                if (!targetSet.has(row.id) || claimedOnce.has(row.id)) continue;
                if (!claimableStates.has(statusById.get(row.id))) continue;
                if ((row.depends || []).some(d => statusById.get(d) !== 'done')) continue;
                const folderKey = normalizeFolder(resolveFolder(row));
                if (folderKey && activeFolders.has(folderKey)) continue;
                return { row, folderKey };
            }
            return null;
        }

        function checkDone() {
            if (active.size > 0 || pendingSaves.size > 0) return;
            evaluateWaitingReasons();
            onUpdate(snapshot());
            if (!paused && !stopped && !persistError && findNextReady()) return;
            if (doneResolve) {
                const resolve = doneResolve;
                const reject = doneReject;
                doneResolve = null;
                doneReject = null;
                if (persistError) reject(persistError);
                else resolve(snapshot());
            }
        }

        async function launchTask(row, folderKey) {
            claimedOnce.add(row.id);
            const runId = crypto.randomUUID();
            const ctx = {
                taskId: row.id,
                row,
                runId,
                folder: resolveFolder(row),
                folderKey,
                stage: '准备中',
                agent: '',
                waitingFor: '',
                startedAt: Date.now(),
                cancelled: false,
                heldAgents: new Set(),
                isCurrent: () => !ctx.cancelled && active.get(row.id) === ctx && ctx.runId === runId,
                setStage: (stage, agent = '') => {
                    if (!ctx.isCurrent()) return;
                    ctx.stage = stage;
                    ctx.agent = agent;
                    onUpdate(snapshot());
                },
                acquireAgent: agent => acquireAgent(ctx, agent),
                releaseAgent: agent => releaseAgent(row.id, agent),
                recordEvent: evt => {
                    timeline.push({ taskId: row.id, title: row.title, runId, folder: ctx.folder, ...evt });
                }
            };

            active.set(row.id, ctx);
            if (folderKey) activeFolders.set(folderKey, row.id);
            statusById.set(row.id, 'running');
            evaluateWaitingReasons();
            onUpdate(snapshot());

            let outcome;
            try {
                if (onClaim) {
                    const claimed = await onClaim(row, ctx);
                    if (claimed?.folder) {
                        const newKey = normalizeFolder(claimed.folder);
                        if (newKey !== ctx.folderKey) {
                            if (ctx.folderKey) activeFolders.delete(ctx.folderKey);
                            ctx.folder = claimed.folder;
                            ctx.folderKey = newKey;
                            if (newKey) activeFolders.set(newKey, row.id);
                        }
                    }
                }
                if (ctx.cancelled || stopped) {
                    outcome = { state: 'cancelled', error: '任务已取消，未派单。' };
                } else {
                    outcome = await executeTask(row, ctx);
                }
            } catch (e) {
                outcome = { state: ctx.cancelled || stopped ? 'cancelled' : 'failed', error: e?.message || '任务执行异常。' };
            } finally {
                // Release all held agents & folder lock before notifying completion
                for (const agent of [...ctx.heldAgents]) {
                    releaseAgent(row.id, agent);
                }
                // Drop any lingering waiters for this task
                for (const [agent, list] of agentWaiters.entries()) {
                    const kept = [];
                    for (const item of list) {
                        if (item.taskId === row.id) item.reject(Error('任务已结束。'));
                        else kept.push(item);
                    }
                    agentWaiters.set(agent, kept);
                }
                if (ctx.folderKey && activeFolders.get(ctx.folderKey) === row.id) {
                    activeFolders.delete(ctx.folderKey);
                }
                // 在 onFinish 持久化落盘确认前，标记为 saving 并阻止批次提前结束或提前释放下游依赖！
                pendingSaves.add(row.id);
                statusById.set(row.id, 'saving');
                active.delete(row.id);
            }

            const finalState = ctx.cancelled ? 'cancelled' : (outcome?.state || 'failed');
            const normalizedOutcome = { ...outcome, state: finalState };
            let savedOk = true;
            try {
                if (onFinish) {
                    await onFinish(row, ctx, normalizedOutcome);
                }
            } catch (err) {
                savedOk = false;
                paused = true;
                stopped = true;
                if (!persistError) persistError = err instanceof Error ? err : Error(String(err || '保存任务结果失败。'));
                statusById.set(row.id, 'failed');
                failedCount++;
            } finally {
                if (savedOk) {
                    statusById.set(row.id, finalState);
                    if (finalState === 'done') finished++;
                    else if (finalState === 'cancelled') cancelledCount++;
                    else failedCount++;
                }
                pendingSaves.delete(row.id);
                evaluateWaitingReasons();
                onUpdate(snapshot());
                if (!persistError) await pump();
                checkDone();
            }
        }

        async function pump() {
            if (pumping || persistError) return;
            pumping = true;
            try {
                while (!paused && !stopped && !persistError && active.size < cap) {
                    const next = findNextReady();
                    if (!next) break;
                    // Launch asynchronously without awaiting completion so parallel slots fill immediately
                    void launchTask(next.row, next.folderKey);
                }
                evaluateWaitingReasons();
                onUpdate(snapshot());
            } finally {
                pumping = false;
            }
            checkDone();
        }

        function cancelTask(taskId) {
            const ctx = active.get(taskId);
            if (!ctx || ctx.cancelled) return false;
            ctx.cancelled = true;
            ctx.stage = '正在取消…';
            // Reject if waiting on an agent lock
            for (const [agent, list] of agentWaiters.entries()) {
                const kept = [];
                for (const item of list) {
                    if (item.taskId === taskId) item.reject(Error('任务已取消。'));
                    else kept.push(item);
                }
                agentWaiters.set(agent, kept);
            }
            onUpdate(snapshot());
            void onCancelRun(taskId, ctx);
            return true;
        }

        function pause() {
            paused = true;
            evaluateWaitingReasons();
            onUpdate(snapshot());
        }

        function resume() {
            if (stopped) return;
            paused = false;
            void pump();
        }

        function stopAll() {
            stopped = true;
            paused = true;
            for (const taskId of [...active.keys()]) {
                cancelTask(taskId);
            }
            evaluateWaitingReasons();
            onUpdate(snapshot());
            checkDone();
        }

        function snapshot() {
            const running = {};
            for (const [id, ctx] of active.entries()) {
                running[id] = {
                    runId: ctx.runId,
                    stage: ctx.stage,
                    agent: ctx.agent,
                    folder: ctx.folder,
                    startedAt: ctx.startedAt,
                    waitingFor: ctx.waitingFor,
                    cancelled: ctx.cancelled
                };
            }
            return {
                started,
                paused,
                stopped,
                maxConcurrency: cap,
                activeCount: active.size,
                finished,
                failedCount,
                cancelledCount,
                totalTargets: targetSet.size,
                running,
                waitReasons: Object.fromEntries(waitReasons.entries()),
                agentOwner: Object.fromEntries(agentOwner.entries()),
                timeline: timeline.slice()
            };
        }

        function start() {
            if (started) return donePromise;
            started = true;
            validateGraph(allRows);
            donePromise = new Promise((resolve, reject) => { doneResolve = resolve; doneReject = reject; });
            void pump();
            return donePromise;
        }

        return { start, pause, resume, cancelTask, stopAll, snapshot };
    }

    return { create, validateGraph, detectCycle, normalizeFolder };
})();
