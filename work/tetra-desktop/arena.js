(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    if (!desktop) return;

    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const names = M?.names ?? ['哈基米', '大白龙', '大肥鱼', '大小姐'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];

    const byId = id => document.getElementById(id);
    const openBtn = byId('openArena');
    const dialog = byId('arenaDialog');
    const closeBtn = byId('closeArena');
    const arenaSelect = byId('arenaSelect');
    const arenaStatusEl = byId('arenaStatus');
    const arenaBody = byId('arenaBody');
    const arenaEmpty = byId('arenaEmpty');
    const arenaSummary = byId('arenaSummary');
    const slotsGrid = byId('arenaSlotsGrid');
    const testCmdInput = byId('arenaTestCommand');
    const runTestsBtn = byId('arenaRunTestsBtn');
    const refreshDiffBtn = byId('arenaRefreshDiffBtn');
    const leftAgentSel = byId('arenaLeftAgent');
    const rightAgentSel = byId('arenaRightAgent');
    const diffFileSel = byId('arenaDiffFile');
    const leftDiffHead = byId('arenaLeftDiffHead');
    const rightDiffHead = byId('arenaRightDiffHead');
    const leftDiffPre = byId('arenaLeftDiff');
    const rightDiffPre = byId('arenaRightDiff');
    const reviewerSel = byId('arenaReviewer');
    const reviewFocusInput = byId('arenaReviewFocus');
    const runReviewBtn = byId('arenaRunReviewBtn');
    const reviewOutputBox = byId('arenaReviewOutput');
    const adoptionBar = byId('arenaAdoptionBar');
    const forceCleanupCheck = byId('arenaForceCleanup');
    const cleanupBtn = byId('arenaCleanupBtn');

    if (!dialog || !slotsGrid) return;

    let selectedArenaId = '';
    // 运行态缓存（存放大段 diff patch，不写入 4 MiB 工作区 JSON）
    const diffCache = new Map();
    let busyAction = false;

    function make(tag, className, text) {
        const el = document.createElement(tag);
        if (className) el.className = className;
        if (text !== undefined) el.textContent = text;
        return el;
    }

    function agentIndex(agentId) { return ids.indexOf(agentId); }
    function agentName(agentId) {
        const idx = agentIndex(agentId);
        return idx >= 0 ? names[idx] : agentId;
    }

    function setStatus(msg, isError = false) {
        if (!arenaStatusEl) return;
        arenaStatusEl.textContent = msg || '';
        arenaStatusEl.dataset.state = isError ? 'error' : '';
    }

    function projectArenas() {
        const proj = desktop.project;
        return Array.isArray(proj?.arenas) ? proj.arenas : [];
    }

    function currentArena() {
        const list = projectArenas();
        if (!list.length) return null;
        return list.find(a => a.arenaId === selectedArenaId) ?? list[0];
    }

    function syncTriggerBadge() {
        if (!openBtn) return;
        const list = projectArenas();
        const activeCount = list.filter(a => !a.cleanedAt).length;
        openBtn.textContent = activeCount > 0 ? `竞技台 (${activeCount})` : '竞技台';
        openBtn.classList.toggle('is-active', activeCount > 0);
        document.dispatchEvent(new Event('tetra-hub-sync'));
    }

    async function mutateArena(arenaId, updater) {
        const projId = desktop.project?.id;
        if (!projId) return null;
        let updated = null;
        await desktop.updateWorkspace(state => {
            const proj = state.projects.find(p => p.id === projId);
            if (!proj || !Array.isArray(proj.arenas)) return;
            const target = proj.arenas.find(a => a.arenaId === arenaId);
            if (!target) return;
            updater(target);
            updated = target;
        });
        syncTriggerBadge();
        return updated;
    }

    function renderPatchInto(preEl, patch, truncated, fileHint = '') {
        if (!preEl) return;
        if (!patch || !patch.trim()) {
            preEl.textContent = '（当前基线下暂无代码差异）';
            return;
        }
        const lines = patch.split('\n');
        if (lines.at(-1) === '') lines.pop();
        const frag = document.createDocumentFragment();
        const limit = Math.min(lines.length, 3000);
        let currentLang = window.TetraHighlight?.detectLang?.(fileHint) ?? '';
        for (let i = 0; i < limit; i++) {
            const line = lines[i];
            if (line.startsWith('+++ b/')) {
                currentLang = window.TetraHighlight?.detectLang?.(line.slice(6).trim()) ?? '';
            }
            const row = document.createElement('span');
            let isCode = false;
            if (line.startsWith('@@')) row.className = 'diff-hunk';
            else if (/^(diff |index |--- |\+\+\+ )/u.test(line)) row.className = 'diff-meta';
            else if (line.startsWith('+')) { row.className = 'diff-add'; isCode = true; }
            else if (line.startsWith('-')) { row.className = 'diff-remove'; isCode = true; }
            else if (line.startsWith(' ')) isCode = true;

            if (isCode && currentLang && i < 600 && line.length > 1 && window.TetraHighlight?.highlightLine) {
                row.append(document.createTextNode(line[0]), window.TetraHighlight.highlightLine(line.slice(1), currentLang));
            } else {
                row.textContent = line || ' ';
            }
            frag.append(row);
        }
        if (truncated || lines.length > 3000) {
            frag.append(make('span', 'diff-meta', '其余差异行超出预览上限。'));
        }
        preEl.replaceChildren(frag);
        preEl.scrollTop = 0;
    }

    function renderSideBySide(arena) {
        if (!arena) return;
        const cached = diffCache.get(arena.arenaId) ?? [];
        const byAgent = new Map(cached.map(item => [item.agent, item]));
        const leftAgent = leftAgentSel?.value || arena.slots[0]?.agent || '';
        const rightAgent = rightAgentSel?.value || arena.slots[1]?.agent || arena.slots[0]?.agent || '';
        const fileFilter = diffFileSel?.value || '';

        function renderPane(headEl, preEl, agentId) {
            const diff = byAgent.get(agentId);
            const slot = arena.slots.find(s => s.agent === agentId);
            if (headEl) {
                headEl.replaceChildren();
                const title = make('strong', '', agentName(agentId));
                const idx = agentIndex(agentId);
                if (idx >= 0) title.style.color = colors[idx];
                const statText = diff
                    ? `${diff.files.length} 个文件 · +${diff.totalAdditions} / -${diff.totalDeletions}`
                    : (slot ? `${slot.branch} · 点击刷新 Diff` : '');
                headEl.append(title, make('small', '', statText));
            }
            if (!diff) {
                if (preEl) preEl.textContent = '点击「刷新并排 Diff」读取此槽位代码差异。';
                return;
            }
            let patch = diff.patch || '';
            if (fileFilter && patch) {
                patch = extractSingleFilePatch(patch, fileFilter);
            }
            renderPatchInto(preEl, patch, diff.truncated, fileFilter);
        }

        renderPane(leftDiffHead, leftDiffPre, leftAgent);
        renderPane(rightDiffHead, rightDiffPre, rightAgent);
    }

    function extractSingleFilePatch(fullPatch, targetFile) {
        const blocks = fullPatch.split(/(?=^diff --git )/m);
        const matched = blocks.filter(b =>
            b.includes(` b/${targetFile}\n`) ||
            b.includes(` a/${targetFile} `) ||
            b.includes(`/${targetFile}\n`)
        );
        return matched.join('');
    }

    function renderReviewSection(arena) {
        if (!reviewOutputBox) return;
        reviewOutputBox.replaceChildren();
        if (!arena?.review) {
            reviewOutputBox.append(make('p', 'desk-empty', '尚未发起指定评审。运行统一测试并刷新 Diff 后，可指定任意成员综合评判各方案。'));
            return;
        }
        const rev = arena.review;
        const head = make('div', 'arena-review-head');
        const who = make('strong', '', `评审成员：${agentName(rev.reviewer)}`);
        const idx = agentIndex(rev.reviewer);
        if (idx >= 0) who.style.color = colors[idx];
        const stateText = rev.status === 'running' ? '评审中…'
            : rev.status === 'waiting_receipt' ? '待录入桌面评审回执'
            : rev.status === 'failed' ? '评审失败'
            : '评审完成';
        const pill = make('span', 'record-state', stateText);
        pill.dataset.state = rev.status === 'done' ? 'received' : rev.status === 'failed' ? 'failed' : 'sent';
        head.append(who, pill);
        reviewOutputBox.append(head);

        if (rev.status === 'waiting_receipt') {
            const ta = make('textarea', 'receipt-input');
            ta.id = 'arenaManualReview';
            ta.rows = 3;
            ta.placeholder = `粘贴 ${agentName(rev.reviewer)} 桌面客户端返回的评审结论…`;
            const saveBtn = make('button', 'desk-button pipeline-continue-btn', '保存评审结论');
            saveBtn.type = 'button';
            saveBtn.onclick = async () => {
                const text = ta.value.trim();
                if (!text) { ta.focus(); return; }
                await mutateArena(arena.arenaId, target => {
                    if (target.review) {
                        target.review.status = 'done';
                        target.review.output = text;
                        target.review.completedAt = Date.now();
                    }
                });
                render();
            };
            reviewOutputBox.append(ta, saveBtn);
            return;
        }
        if (rev.output) {
            reviewOutputBox.append(make('pre', 'pipeline-card-output', rev.output));
        }
        if (rev.error) {
            reviewOutputBox.append(make('div', 'record-error', rev.error));
        }
    }

    function renderAdoptionSection(arena) {
        if (!adoptionBar) return;
        adoptionBar.replaceChildren();
        const ad = arena?.adoption;
        if (!ad) {
            adoptionBar.hidden = true;
            return;
        }
        adoptionBar.hidden = false;
        const rolledBack = Boolean(ad.rolledBackAt);
        const appliedOnly = ad.autoCommit === false || !ad.adoptedCommit;
        adoptionBar.dataset.state = rolledBack ? 'rolledback' : 'adopted';
        const text = ad.restorePending && !rolledBack
            ? `HEAD 已回到 ${ad.preHead?.slice(0, 7)}。原有改动恢复未完成，请检查 Stash 和 Git 状态。`
            : rolledBack
            ? `已回滚：曾采纳 ${agentName(ad.agent)}（${ad.adoptedCommit?.slice(0, 7)}），已安全恢复至 ${ad.preHead?.slice(0, 7)}。`
            : appliedOnly
            ? `已应用到工作区（暂未提交）：${agentName(ad.agent)}（${ad.branch}）· 影响 ${ad.changedFiles ?? 0} 个文件。` +
                (ad.backupStashHash ? ` 原有改动暂存在 Stash ${ad.backupStashHash.slice(0, 7)}。` : '')
            : `已采纳方案：${agentName(ad.agent)}（${ad.branch}）· 提交 ${ad.adoptedCommit?.slice(0, 7)}（基线 ${ad.preHead?.slice(0, 7)}，影响 ${ad.changedFiles ?? 0} 个文件）` +
                (ad.backupStashHash ? `。原有改动暂存在 Stash ${ad.backupStashHash.slice(0, 7)}。` : '');
        adoptionBar.append(make('span', '', text));
        if (!rolledBack) {
            if (appliedOnly) {
                const gitBtn = make('button', 'desk-button', '打开 Git 面板审阅提交');
                gitBtn.type = 'button';
                gitBtn.onclick = () => {
                    dialog.close();
                    byId('desktopGit')?.click();
                };
                adoptionBar.append(gitBtn);
            } else {
                const rbBtn = make('button', 'desk-button desk-danger', ad.restorePending ? '重试恢复 Stash' : '↶ 安全回滚采纳');
                rbBtn.id = 'arenaRollbackBtn';
                rbBtn.type = 'button';
                rbBtn.disabled = busyAction;
                rbBtn.onclick = () => void handleRollback(arena);
                adoptionBar.append(rbBtn);
            }
        }
    }

    function render() {
        syncTriggerBadge();
        const list = projectArenas();
        if (arenaSelect) {
            arenaSelect.replaceChildren(...list.map(item => {
                const opt = make('option', '',
                    `${item.arenaId} · ${item.task.slice(0, 26)}${item.task.length > 26 ? '…' : ''}${item.cleanedAt ? '（已清理）' : ''}`);
                opt.value = item.arenaId;
                return opt;
            }));
        }
        const arena = currentArena();
        if (!arena) {
            if (arenaEmpty) arenaEmpty.hidden = false;
            if (arenaBody) arenaBody.hidden = true;
            return;
        }
        selectedArenaId = arena.arenaId;
        if (arenaSelect) arenaSelect.value = arena.arenaId;
        if (arenaEmpty) arenaEmpty.hidden = true;
        if (arenaBody) arenaBody.hidden = false;

        if (arenaSummary) {
            const parts = [
                `场次 ${arena.arenaId}`,
                arena.baseBranch ? `基线分支 ${arena.baseBranch}` : '',
                arena.baseCommit ? `基线 ${arena.baseCommit.slice(0, 7)}` : '',
                arena.cleanedAt ? '已清理 Worktree' : `${arena.slots.length} 个隔离槽位`
            ].filter(Boolean);
            arenaSummary.textContent = `${parts.join(' · ')} — ${arena.task}`;
        }

        if (testCmdInput && !testCmdInput.value && arena.lastTestCommand) {
            testCmdInput.value = arena.lastTestCommand;
        }

        const cachedDiffs = diffCache.get(arena.arenaId) ?? [];
        const diffMap = new Map(cachedDiffs.map(d => [d.agent, d]));

        // 渲染各竞技成员槽位卡片
        slotsGrid.replaceChildren();
        for (const slot of arena.slots) {
            const idx = agentIndex(slot.agent);
            const card = make('article', 'arena-slot-card');
            card.dataset.agent = slot.agent;
            const head = make('div', 'arena-slot-head');
            const nameEl = make('strong', '', agentName(slot.agent));
            if (idx >= 0) nameEl.style.color = colors[idx];
            const branchTag = make('span', 'record-branch', slot.branch);
            head.append(nameEl, branchTag);

            if (slot.testResult) {
                const tBadge = make('span', 'record-state arena-test-badge', slot.testResult.summary);
                tBadge.dataset.state = slot.testResult.ok ? 'received' : 'failed';
                head.append(tBadge);
            }
            card.append(head);

            const diffInfo = diffMap.get(slot.agent);
            const diffSummary = diffInfo
                ? `代码改动：${diffInfo.files.length} 个文件（+${diffInfo.totalAdditions} / -${diffInfo.totalDeletions}）`
                : (slot.diffStats ? `代码改动：${slot.diffStats.files} 个文件（+${slot.diffStats.additions} / -${slot.diffStats.deletions}）` : '尚未读取代码差异');
            card.append(make('small', 'arena-slot-meta', diffSummary));

            if (slot.reply) {
                card.append(make('p', 'arena-slot-reply', slot.reply.slice(0, 260) + (slot.reply.length > 260 ? '…' : '')));
            }
            if (slot.testResult?.output) {
                const det = make('details', 'arena-test-log');
                det.append(make('summary', '', `查看测试输出（退出码 ${slot.testResult.exitCode}）`),
                    make('pre', 'pipeline-card-output', slot.testResult.output));
                card.append(det);
            }

            const actions = make('div', 'arena-slot-actions');
            const openGitBtn = make('button', 'desk-button', 'Git 详情');
            openGitBtn.type = 'button';
            openGitBtn.disabled = Boolean(arena.cleanedAt);
            openGitBtn.onclick = () => {
                dialog.close();
                window.tetraGit?.openWorktree?.(slot.path);
            };
            const adoptBtn = make('button', 'desk-button pipeline-continue-btn arena-adopt-btn',
                arena.adoption && !arena.adoption.rolledBackAt && arena.adoption.agent === slot.agent ? '✓ 已采纳' : '采纳此方案');
            adoptBtn.type = 'button';
            adoptBtn.dataset.agent = slot.agent;
            adoptBtn.disabled = busyAction || Boolean(arena.cleanedAt) ||
                Boolean(arena.adoption && !arena.adoption.rolledBackAt);
            adoptBtn.onclick = () => void handleAdopt(arena, slot);
            actions.append(openGitBtn, adoptBtn);
            card.append(actions);
            slotsGrid.append(card);
        }

        // 同步并排 Diff 选择器
        const prevLeft = leftAgentSel?.value;
        const prevRight = rightAgentSel?.value;
        const prevFile = diffFileSel?.value;
        const slotAgents = arena.slots.map(s => s.agent);
        if (leftAgentSel) {
            leftAgentSel.replaceChildren(...slotAgents.map(a => {
                const o = make('option', '', agentName(a));
                o.value = a;
                return o;
            }));
            leftAgentSel.value = slotAgents.includes(prevLeft) ? prevLeft : (slotAgents[0] ?? '');
        }
        if (rightAgentSel) {
            rightAgentSel.replaceChildren(...slotAgents.map(a => {
                const o = make('option', '', agentName(a));
                o.value = a;
                return o;
            }));
            rightAgentSel.value = slotAgents.includes(prevRight) ? prevRight : (slotAgents[1] ?? slotAgents[0] ?? '');
        }
        if (diffFileSel) {
            const allFiles = [...new Set(cachedDiffs.flatMap(d => (d.files ?? []).map(f => f.path)))].sort();
            diffFileSel.replaceChildren(
                (() => { const o = make('option', '', `全部变更文件 (${allFiles.length})`); o.value = ''; return o; })(),
                ...allFiles.map(f => { const o = make('option', '', f); o.value = f; return o; })
            );
            diffFileSel.value = allFiles.includes(prevFile) ? prevFile : '';
        }

        // 评审成员默认推荐未参赛成员或大小姐
        if (reviewerSel && !reviewerSel.dataset.touched) {
            const nonParticipant = ids.find(id => !slotAgents.includes(id));
            reviewerSel.value = nonParticipant ?? 'claude';
        }

        const cleaned = Boolean(arena.cleanedAt);
        if (runTestsBtn) runTestsBtn.disabled = busyAction || cleaned;
        if (refreshDiffBtn) refreshDiffBtn.disabled = busyAction || cleaned;
        if (runReviewBtn) runReviewBtn.disabled = busyAction || cleaned;
        if (cleanupBtn) cleanupBtn.disabled = busyAction || cleaned;

        renderSideBySide(arena);
        renderReviewSection(arena);
        renderAdoptionSection(arena);
    }

    async function refreshDiffs(arena, silent = false) {
        if (!arena || arena.cleanedAt) return [];
        const folder = desktop.project?.folder || arena.folder;
        if (!folder) return [];
        if (!silent) setStatus('正在读取各竞技槽位的完整代码 Diff…');
        const res = await desktop.request('gitArenaDiff', {
            folder,
            baseCommit: arena.baseCommit,
            baseBranch: arena.baseBranch,
            slots: arena.slots.map(s => ({ agent: s.agent, branch: s.branch, path: s.path }))
        });
        if (!res.ok) {
            if (!silent) setStatus(res.status || '读取竞技 Diff 失败。', true);
            return [];
        }
        const list = Array.isArray(res.slots) ? res.slots : [];
        diffCache.set(arena.arenaId, list);
        await mutateArena(arena.arenaId, target => {
            for (const item of list) {
                const slot = target.slots.find(s => s.agent === item.agent);
                if (slot) {
                    if (slot.testResult && (!item.snapshot || item.truncated || slot.testResult.snapshot !== item.snapshot)) {
                        slot.testResult.ok = false;
                        slot.testResult.summary = '测试已过期，请重测';
                    }
                    slot.diffStats = {
                        files: (item.files ?? []).length,
                        additions: item.totalAdditions ?? 0,
                        deletions: item.totalDeletions ?? 0
                    };
                }
            }
        });
        if (!silent) setStatus(`已刷新 ${list.length} 个竞技槽位的并排 Diff。`);
        render();
        return list;
    }

    async function handleRunTests() {
        const arena = currentArena();
        if (!arena || arena.cleanedAt || busyAction) return;
        const command = (testCmdInput?.value ?? '').trim();
        if (!command) {
            setStatus('请输入统一测试命令（例如 dotnet test 或 npm test）。', true);
            testCmdInput?.focus();
            return;
        }
        const folder = desktop.project?.folder || arena.folder;
        busyAction = true;
        setStatus(`正在对 ${arena.slots.length} 个竞技槽位统一运行测试：${command}…`);
        render();
        try {
            const before = await refreshDiffs(arena, true);
            if (!before.length) return setStatus('无法读取测试前快照。', true);
            const res = await desktop.request('arenaRunTests', {
                folder,
                command,
                slots: arena.slots.map(s => ({ agent: s.agent, branch: s.branch, path: s.path }))
            });
            if (!res.ok) {
                setStatus(res.status || '统一测试启动失败。', true);
                return;
            }
            const after = await refreshDiffs(arena, true);
            await mutateArena(arena.arenaId, target => {
                target.lastTestCommand = command;
                for (const r of (res.results ?? [])) {
                    const slot = target.slots.find(s => s.agent === r.agent);
                    if (slot) {
                        const start = before.find(d => d.agent === r.agent);
                        const end = after.find(d => d.agent === r.agent);
                        const valid = start?.snapshot && !start.truncated && !end?.truncated && start.snapshot === end?.snapshot;
                        slot.testResult = {
                            snapshot: valid ? start.snapshot : null,
                            ok: Boolean(valid && r.ok),
                            exitCode: r.exitCode,
                            durationMs: r.durationMs,
                            timedOut: Boolean(r.timedOut),
                            summary: valid ? r.summary : '无法验证测试快照，请重测',
                            output: String(r.output ?? '').slice(0, 6000)
                        };
                    }
                }
            });
            setStatus(res.status || '统一测试已完成。');
        } finally {
            busyAction = false;
            render();
        }
    }

    async function handleRunReview() {
        const arena = currentArena();
        if (!arena || arena.cleanedAt || busyAction) return;
        const reviewer = reviewerSel?.value || 'claude';
        const reviewerIdx = agentIndex(reviewer);
        const focus = (reviewFocusInput?.value ?? '').trim();
        const execMode = desktop.getExecutionMode();

        busyAction = true;
        setStatus(`正在汇总测试结果与并排 Diff，并交由 ${agentName(reviewer)} 进行指定评审…`);
        render();
        try {
            const diffs = await refreshDiffs(arena, true);
            let reviewPrompt;
            try {
                const sections = arena.slots.map(slot => {
                    const d = diffs.find(item => item.agent === slot.agent);
                    if (!d?.snapshot || d.truncated) throw new Error('候选 Diff 缺失或被截断，请检查后重试。');
                    const t = slot.testResult;
                    const state = !t ? '尚未运行统一测试' : t.snapshot !== d.snapshot ? '测试已过期' : t.ok ? '通过' : '失败';
                    return {
                        label: `=== 候选成员：${agentName(slot.agent)} (${slot.branch}) ===\n统一测试：${state} · ${d.files.length} 个文件`,
                        body: [t?.snapshot === d.snapshot && t.output ? '测试日志摘录：' + t.output.slice(-220) : '', d.patch || '无改动'].join('\n')
                    };
                });
                reviewPrompt = composeContext(`[隔离竞技评审] ${arena.arenaId}\n原始任务：${arena.task}\n评审重点：${focus}`,
                    sections, '请对比每个候选方案的正确性、测试结果、代码简洁度与风险，给出推荐采纳的胜出成员与理由。证据不足时不要判胜。',
                    execMode === 'app' ? 3900 : 11500);
            } catch (error) { return setStatus(error.message, true); }
            if (execMode === 'app') {
                const openRes = await desktop.request('open', { agent: reviewer, draft: reviewPrompt });
                await mutateArena(arena.arenaId, target => {
                    target.review = {
                        reviewer,
                        mode: 'app',
                        status: openRes.ok ? 'waiting_receipt' : 'failed',
                        output: '',
                        error: openRes.ok ? '' : (openRes.status || '桌面评审交接失败。'),
                        at: Date.now()
                    };
                });
                setStatus(openRes.ok ? `已向 ${agentName(reviewer)} 桌面端发起评审交接，请在下方录入评审结论。` : (openRes.status || '评审失败。'), !openRes.ok);
                return;
            }

            const runId = crypto.randomUUID();
            const itemId = crypto.randomUUID();
            await mutateArena(arena.arenaId, target => {
                target.review = { reviewer, mode: 'cli', status: 'running', output: '', error: '', at: Date.now() };
            });
            desktop.registerExternalRun(runId, { index: reviewerIdx, agent: reviewer, projectId: desktop.project.id, itemId });
            desktop.flashTransfer(0, reviewerIdx);
            try {
                const res = await desktop.request('cliRun', {
                    runId,
                    agent: reviewer,
                    prompt: reviewPrompt,
                    permissionMode: 'readonly',
                    folder: desktop.project?.folder || arena.folder,
                    enableSession: false
                });
                const reply = (res.output ?? '').trim();
                await mutateArena(arena.arenaId, target => {
                    target.review = {
                        reviewer,
                        mode: 'cli',
                        status: res.ok ? 'done' : 'failed',
                        output: reply,
                        error: res.ok ? '' : (res.status || '指定评审失败。'),
                        at: Date.now()
                    };
                });
                await desktop.updateWorkspace(state => {
                    state.handoffs.unshift({
                        id: itemId,
                        projectId: desktop.project.id,
                        agent: reviewer,
                        task: `[竞技评审 · ${arena.arenaId}] ${arena.task}`,
                        mode: 'cli',
                        at: Date.now(),
                        sentAt: Date.now(),
                        cliState: res.ok ? 'ok' : 'failed',
                        durationMs: res.durationMs || 0,
                        receipt: reply || undefined,
                        error: res.ok ? undefined : (res.status || '评审失败')
                    });
                });
                desktop.renderRecords();
                if (res.ok) desktop.flashTransfer(reviewerIdx, 0);
                setStatus(res.ok ? `${agentName(reviewer)} 已完成指定评审，可确认后采纳胜出方案。` : (res.status || '指定评审失败。'), !res.ok);
            } finally {
                desktop.unregisterExternalRun(runId);
            }
        } finally {
            busyAction = false;
            render();
        }
    }

    async function handleAdopt(arena, slot) {
        if (busyAction || arena.cleanedAt) return;
        const diff = (await refreshDiffs(arena, true)).find(d => d.agent === slot.agent);
        if (!diff?.snapshot || diff.truncated) return setStatus('无法核实完整差异，已停止采纳。', true);
        const test = slot.testResult;
        const warning = !test ? '尚未测试' : test.snapshot !== diff.snapshot ? '测试已过期' : !test.ok ? '测试失败' : '';
        if (warning && !confirm(warning + '，仍要强制采纳吗？')) return;
        const fileCount = diff ? diff.files.length : (slot.diffStats?.files ?? '若干');
        const autoCommitBox = byId('arenaAutoCommit');
        const autoCommit = autoCommitBox ? autoCommitBox.checked : true;
        const tip = `确定采纳「${agentName(slot.agent)}」的竞技方案吗？\n\n` +
            `分支：${slot.branch}\n变更文件：${fileCount} 个\n模式：${autoCommit ? '自动创建本地提交（支持一键回滚）' : '仅应用到主工作区（暂不提交）'}\n\n` +
            `说明：采纳前将自动预检冲突（若有未提交改动会先安全 Stash 留底）。`;
        if (!confirm(tip)) return;

        busyAction = true;
        setStatus(`正在预检并采纳 ${agentName(slot.agent)} 的方案到主工作区…`);
        render();
        try {
            const folder = desktop.project?.folder || arena.folder;
            const res = await desktop.request('gitArenaAdopt', {
                folder,
                agent: slot.agent,
                slotPath: slot.path,
                baseCommit: arena.baseCommit,
                baseBranch: arena.baseBranch,
                expectedSnapshot: diff.snapshot,
                autoCommit
            });
            if (!res.ok) {
                setStatus(res.status || '采纳方案失败。', true);
                return;
            }
            await mutateArena(arena.arenaId, target => {
                target.adoption = {
                    agent: slot.agent,
                    branch: res.branch || slot.branch,
                    preHead: res.preHead,
                    adoptedCommit: res.adoptedCommit || '',
                    autoCommit: res.autoCommit !== false,
                    backupStashHash: res.backupStashHash || '',
                    changedFiles: res.changedFiles ?? 0,
                    adoptedAt: Date.now()
                };
            });
            setStatus(res.status || '已成功采纳方案。');
            desktop.announce(res.status || `已采纳 ${agentName(slot.agent)} 的竞技方案。`);
        } finally {
            busyAction = false;
            render();
        }
    }

    async function handleRollback(arena) {
        if (busyAction || !arena.adoption || arena.adoption.rolledBackAt) return;
        const ad = arena.adoption;
        if (!confirm(`确定安全回滚对「${agentName(ad.agent)}」的采纳吗？\n主工作区将恢复至采纳前提交 ${ad.preHead?.slice(0, 7)}（若采纳后有新修改会被安全拦截）。`)) return;

        busyAction = true;
        setStatus('正在执行安全回滚…');
        render();
        try {
            const folder = desktop.project?.folder || arena.folder;
            const res = await desktop.request('gitArenaRollback', {
                folder,
                preHead: ad.preHead,
                adoptedCommit: ad.adoptedCommit,
                backupStashHash: ad.backupStashHash || undefined
            });
            if (!res.ok) {
                if (res.restoredHead) {
                    await mutateArena(arena.arenaId, target => {
                        if (target.adoption) target.adoption.restorePending = true;
                    });
                }
                setStatus(res.status || '安全回滚未执行。', true);
                return;
            }
            await mutateArena(arena.arenaId, target => {
                if (target.adoption) target.adoption.rolledBackAt = Date.now();
            });
            setStatus(res.status || '已安全回滚采纳。');
            desktop.announce(res.status || '已安全回滚竞技采纳。');
        } finally {
            busyAction = false;
            render();
        }
    }

    async function handleCleanup() {
        const arena = currentArena();
        if (!arena || arena.cleanedAt || busyAction) return;
        const force = Boolean(forceCleanupCheck?.checked);
        const msg = force
            ? `确定清理本次竞技（${arena.arenaId}）的全部 ${arena.slots.length} 个隔离 Worktree 与 tetra/arena-* 分支吗？（包含未提交的废弃竞技改动；绝不触碰主工作区或其他分支）`
            : `确定安全清理本次竞技（${arena.arenaId}）的干净隔离 Worktree 与已合并分支吗？（含未提交改动的槽位将自动跳过保留）`;
        if (!confirm(msg)) return;

        busyAction = true;
        setStatus('正在安全清理竞技 Worktree 与临时分支…');
        render();
        try {
            const folder = desktop.project?.folder || arena.folder;
            const res = await desktop.request('gitArenaCleanup', {
                folder,
                force,
                slots: arena.slots.map(s => ({ agent: s.agent, branch: s.branch, path: s.path }))
            });
            if (!res.ok) {
                setStatus(res.status || '安全清理失败。', true);
                return;
            }
            const skipped = Array.isArray(res.skipped) ? res.skipped : [];
            if (skipped.length === 0) {
                diffCache.delete(arena.arenaId);
                await mutateArena(arena.arenaId, target => { target.cleanedAt = Date.now(); });
            }
            setStatus(skipped.length ? `${res.status}（${skipped.join('；')}）` : res.status);
            desktop.announce(res.status || '竞技环境清理完成。');
        } finally {
            busyAction = false;
            render();
        }
    }

    function openDialog(arenaId = '') {
        if (arenaId) selectedArenaId = arenaId;
        render();
        if (!dialog.open) dialog.showModal();
        const arena = currentArena();
        if (arena && !arena.cleanedAt && !diffCache.has(arena.arenaId)) {
            void refreshDiffs(arena, true);
        }
    }

    if (openBtn) openBtn.onclick = () => openDialog();
    if (closeBtn) closeBtn.onclick = () => dialog.close();
    if (arenaSelect) arenaSelect.onchange = () => {
        selectedArenaId = arenaSelect.value;
        render();
        const arena = currentArena();
        if (arena && !arena.cleanedAt && !diffCache.has(arena.arenaId)) void refreshDiffs(arena, true);
    };
    if (runTestsBtn) runTestsBtn.onclick = () => void handleRunTests();
    if (refreshDiffBtn) refreshDiffBtn.onclick = () => { const a = currentArena(); if (a) void refreshDiffs(a, false); };
    if (leftAgentSel) leftAgentSel.onchange = () => renderSideBySide(currentArena());
    if (rightAgentSel) rightAgentSel.onchange = () => renderSideBySide(currentArena());
    if (diffFileSel) diffFileSel.onchange = () => renderSideBySide(currentArena());
    if (reviewerSel) reviewerSel.onchange = () => { reviewerSel.dataset.touched = '1'; };
    if (runReviewBtn) runReviewBtn.onclick = () => void handleRunReview();
    if (cleanupBtn) cleanupBtn.onclick = () => void handleCleanup();
    dialog.addEventListener('keydown', event => { if (event.key === 'Escape') event.stopPropagation(); });
    document.addEventListener('tetra-project-view', () => {
        selectedArenaId = '';
        render();
    });

    window.tetraArena = {
        open: openDialog,
        get current() { return currentArena(); },
        async registerArena(info) {
            if (!info?.arenaId || !Array.isArray(info.slots) || !info.slots.length) return;
            const projId = info.projectId || desktop.project?.id;
            if (!projId) return;
            const entry = {
                arenaId: info.arenaId,
                folder: info.folder || '',
                task: info.task || '',
                baseBranch: info.baseBranch || '',
                baseCommit: info.baseCommit || '',
                createdAt: Date.now(),
                slots: info.slots.map(s => ({
                    agent: s.agent,
                    branch: s.branch,
                    path: s.path,
                    reply: '',
                    ok: null
                }))
            };
            await desktop.updateWorkspace(state => {
                const proj = state.projects.find(p => p.id === projId);
                if (!proj) return;
                if (!Array.isArray(proj.arenas)) proj.arenas = [];
                proj.arenas = [entry, ...proj.arenas.filter(a => a.arenaId !== entry.arenaId)].slice(0, 12);
            });
            selectedArenaId = entry.arenaId;
            syncTriggerBadge();
            if (dialog.open) render();
        },
        async recordSlotReply(arenaId, agent, reply, ok) {
            if (!arenaId || !agent) return;
            await mutateArena(arenaId, target => {
                const slot = target.slots.find(s => s.agent === agent);
                if (slot) {
                    slot.reply = String(reply ?? '').slice(0, 1200);
                    slot.ok = Boolean(ok);
                }
            });
            if (dialog.open) render();
        }
    };
    syncTriggerBadge();
})();
