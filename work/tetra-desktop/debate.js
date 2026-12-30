(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    if (!desktop) return;

    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const names = M?.names ?? ['哈基米', '大白龙', '大肥鱼', '大小姐'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];
    const seatSpec = [
        { agent: 'codex', seat: '正方 · 落地实现派', prompt: '请从工程落地速度、代码简洁度与实用收益出发，阐述支持或可行方案，并在末尾明确标注 [立场: 赞成] 或 [立场: 反对] 或 [立场: 保留]。' },
        { agent: 'dsh', seat: '反方 · 风险深挖派', prompt: '请针对议题及前序发言，重点质疑隐蔽风险、性能瓶颈、边缘场景与维护成本，并在末尾明确标注 [立场: 赞成] 或 [立场: 反对] 或 [立场: 保留]。' },
        { agent: 'claude', seat: '质询 · 架构把关派', prompt: '请结合正反双方观点，从架构边界、安全性与长期可维护性给出独立评判与反驳，并在末尾明确标注 [立场: 赞成] 或 [立场: 反对] 或 [立场: 保留]。' },
        { agent: 'gemini', seat: '裁判 · 总指挥裁决', prompt: '请汇总以上三位成员的圆桌交锋与分歧点，给出最终可执行推荐方案与落地优先级，并在末尾明确标注 [立场: 赞成] 或 [立场: 反对] 或 [立场: 保留]。' }
    ];

    const byId = id => document.getElementById(id);
    const openBtn = byId('openDebate');
    const dialog = byId('debateDialog');
    const closeBtn = byId('closeDebate');
    const topicInput = byId('debateTopic');
    const startBtn = byId('debateStart');
    const cancelBtn = byId('debateCancel');
    const resetBtn = byId('debateReset');
    const statusEl = byId('debateStatus');
    const tallyBar = byId('debateTally');
    const board = byId('debateBoard');
    const editor = byId('message');

    if (!dialog || !board) return;

    let session = null;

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

    function parseVote(text) {
        const src = String(text ?? '');
        const tag = /\[立场\s*[:：]\s*(赞成|支持|反对|否决|保留|弃权|中立)\]/u.exec(src);
        const token = tag ? tag[1] : '';
        if (token === '赞成' || token === '支持') return 'approve';
        if (token === '反对' || token === '否决') return 'reject';
        if (token === '保留' || token === '弃权' || token === '中立') return 'abstain';
        if (/建议采纳|强烈支持|赞成该方案|推荐执行/u.test(src)) return 'approve';
        if (/不建议|反对该方案|应当否决|风险过高/u.test(src)) return 'reject';
        return 'abstain';
    }

    function voteLabel(vote) {
        return vote === 'approve' ? '👍 赞成'
            : vote === 'reject' ? '👎 反对'
            : vote === 'abstain' ? '⚖️ 保留'
            : '待投票';
    }

    function setStatus(msg, isError = false) {
        if (!statusEl) return;
        statusEl.textContent = msg || '';
        statusEl.dataset.state = isError ? 'error' : '';
    }

    function isRunning() {
        return Boolean(session && (session.status === 'running' || session.status === 'waiting_receipt'));
    }

    function render() {
        if (startBtn) startBtn.disabled = isRunning();
        if (topicInput) topicInput.disabled = isRunning();
        if (cancelBtn) cancelBtn.hidden = !isRunning();
        if (resetBtn) resetBtn.hidden = !session || isRunning();

        if (!session) {
            if (tallyBar) tallyBar.hidden = true;
            board.replaceChildren(make('p', 'desk-empty', '输入一个需要决策的技术议题或方案二选一，四颗星球将依次交锋并给出投票徽章与总指挥裁决。'));
            return;
        }

        const counts = { approve: 0, reject: 0, abstain: 0 };
        for (const turn of session.turns) {
            if (turn.vote && counts[turn.vote] !== undefined) counts[turn.vote]++;
        }
        if (tallyBar) {
            tallyBar.hidden = false;
            tallyBar.replaceChildren(
                make('span', 'debate-tally-pill is-approve', `👍 赞成 ${counts.approve}`),
                make('span', 'debate-tally-pill is-reject', `👎 反对 ${counts.reject}`),
                make('span', 'debate-tally-pill is-abstain', `⚖️ 保留 ${counts.abstain}`),
                make('small', 'debate-tally-mode', session.executionMode === 'cli' ? 'CLI 自动交锋' : '桌面 App 交接')
            );
        }

        board.replaceChildren();
        session.turns.forEach((turn, idx) => {
            const aIdx = agentIndex(turn.agent);
            const card = make('article', 'debate-card');
            card.dataset.agent = turn.agent;
            card.dataset.state = turn.status;
            if (aIdx >= 0) card.style.setProperty('--member-color', colors[aIdx]);

            const head = make('div', 'debate-card-head');
            const nameEl = make('strong', '', agentName(turn.agent));
            if (aIdx >= 0) nameEl.style.color = colors[aIdx];
            const seatTag = make('span', 'debate-seat-tag', turn.seat);
            const voteBtn = make('button', 'debate-vote-badge', voteLabel(turn.vote));
            voteBtn.type = 'button';
            voteBtn.dataset.vote = turn.vote || 'pending';
            voteBtn.title = '点击可手动切换该成员投票立场';
            voteBtn.disabled = turn.status !== 'done';
            voteBtn.onclick = () => {
                const order = ['approve', 'reject', 'abstain'];
                const next = order[(order.indexOf(turn.vote) + 1) % order.length];
                turn.vote = next;
                render();
            };
            head.append(nameEl, seatTag, voteBtn);
            card.append(head);

            if (turn.status === 'running') {
                card.append(make('p', 'desk-empty', `${agentName(turn.agent)}正在整理圆桌论点…`));
            } else if (turn.status === 'waiting_receipt') {
                const wrap = make('div', 'pipeline-handoff-box');
                const ta = make('textarea', 'receipt-input');
                ta.id = 'debateManualReceipt';
                ta.rows = 3;
                ta.placeholder = `粘贴 ${agentName(turn.agent)} 的圆桌发言内容…`;
                const btn = make('button', 'desk-button pipeline-continue-btn', '提交本轮发言');
                btn.id = 'debateSubmitReceipt';
                btn.type = 'button';
                btn.onclick = () => {
                    const text = ta.value.trim();
                    if (!text) { ta.focus(); return; }
                    turn.output = text;
                    turn.vote = parseVote(text);
                    turn.status = 'done';
                    void advanceTurn(idx + 1);
                };
                wrap.append(make('small', '', `已向 ${agentName(turn.agent)} 桌面端发起圆桌交接：`), ta, btn);
                card.append(wrap);
            } else if (turn.output) {
                card.append(make('pre', 'pipeline-card-output', turn.output));
            } else if (turn.status === 'pending') {
                card.append(make('p', 'desk-empty', '等待前序成员发言结束…'));
            }
            if (turn.error) card.append(make('div', 'record-error', turn.error));

            board.append(card);
        });

        const doneTurns = session.turns.filter(t => t.status === 'done' && t.output);
        if (!isRunning() && doneTurns.length > 0) {
            const verdictTurn = doneTurns.find(t => t.agent === 'gemini') || doneTurns[doneTurns.length - 1];
            const verdictSummary = verdictTurn.output.length > 520
                ? verdictTurn.output.slice(0, 520) + '…'
                : verdictTurn.output;
            const brief = `基于四体圆桌辩论结论推进执行：\n[议题] ${session.topic}\n[投票] 赞成 ${counts.approve} / 反对 ${counts.reject} / 保留 ${counts.abstain}\n[裁决摘要（${agentName(verdictTurn.agent)}）]\n${verdictSummary}`;

            const handoffBar = make('div', 'debate-handoff-bar');
            handoffBar.append(make('span', 'debate-handoff-label', '一键转入执行落盘：'));

            const toPipeBtn = make('button', 'desk-button pipeline-start-btn', '⚡ 转为接力流水线');
            toPipeBtn.id = 'debateToPipeline';
            toPipeBtn.type = 'button';
            toPipeBtn.onclick = () => {
                if (brief.length > 3900) return setStatus("交接内容超限，请精简议题后重试。", true);
                dialog.close();
                window.tetraPipeline?.open?.();
                const taskBox = byId('pipelineTask');
                if (taskBox) {
                    taskBox.value = brief;
                    taskBox.focus();
                }
                desktop.announce('已将圆桌裁决预填至接力流水线，可直接编排步骤并执行。');
            };

            const toArenaBtn = make('button', 'desk-button pipeline-continue-btn', '⚔️ 送入隔离竞技');
            toArenaBtn.id = 'debateToArena';
            toArenaBtn.type = 'button';
            toArenaBtn.onclick = () => {
                if (brief.length + 12 > 3900) return setStatus("交接内容超限，请精简议题后重试。", true);
                dialog.close();
                const arenaBox = byId('arenaWorktrees');
                if (arenaBox) {
                    arenaBox.checked = true;
                    document.dispatchEvent(new Event('tetra-hub-sync'));
                }
                if (editor) {
                    const draft = `@大白龙 @大小姐 ${brief}`;
                    editor.value = draft;
                    editor.focus();
                }
                desktop.announce('已开启「隔离竞技」并装填圆桌裁决任务，确认后发送即可双分支并行实现。');
            };

            handoffBar.append(toPipeBtn, toArenaBtn);
            board.append(handoffBar);
        }
    }

    function buildTurnPrompt(idx) {
        const turn = session.turns[idx];
        const lines = [
            `[四体圆桌辩论 · 第 ${idx + 1}/${session.turns.length} 轮 · ${agentName(turn.agent)}（${turn.seat}）]`,
            `议题：${session.topic}`,
            ''
        ];
        const prior = session.turns.slice(0, idx).filter(t => t.status === 'done' && t.output);
        return composeContext(lines.join('\n'), prior.map(p => ({
            label: `- ${agentName(p.agent)}（${p.seat} · ${voteLabel(p.vote)}）：`,
            body: p.output
        })), `[你的任务] ${turn.prompt}`, session.executionMode === 'app' ? 3900 : 11400);
    }

    async function advanceTurn(idx) {
        if (!session || session.cancelled) return;
        if (idx >= session.turns.length) {
            session.status = 'completed';
            setStatus('四体圆桌辩论已结束，结果已同步录入任务记录。');
            desktop.announce('四体圆桌辩论已完成，可查看投票与裁决结论。');
            render();
            return;
        }
        const turn = session.turns[idx];
        const curIdx = agentIndex(turn.agent);
        const prevIdx = idx > 0 ? agentIndex(session.turns[idx - 1].agent) : 0;
        let prompt;
        try { prompt = buildTurnPrompt(idx); }
        catch (error) {
            turn.status = session.status = 'failed';
            turn.error = error.message;
            session.currentIndex = idx;
            setStatus(turn.error, true);
            render();
            return;
        }
        session.currentIndex = idx;
        desktop.flashTransfer(prevIdx >= 0 ? prevIdx : 0, curIdx >= 0 ? curIdx : 0);

        if (session.executionMode === 'app') {
            turn.status = 'waiting_receipt';
            session.status = 'waiting_receipt';
            setStatus(`已向 ${agentName(turn.agent)} 桌面端发起第 ${idx + 1} 轮圆桌发言，请录入回执。`);
            render();
            const openRes = await desktop.request('open', { agent: turn.agent, draft: prompt });
            if (!openRes.ok) {
                turn.status = 'failed';
                turn.error = openRes.status || '桌面交接失败。';
                session.status = 'failed';
                setStatus(turn.error, true);
                render();
            }
            return;
        }

        turn.status = 'running';
        session.status = 'running';
        const runId = crypto.randomUUID();
        const itemId = crypto.randomUUID();
        turn.runId = runId;
        setStatus(`圆桌第 ${idx + 1}/4 轮：${agentName(turn.agent)}（${turn.seat}）发言中…`);
        desktop.registerExternalRun(runId, { index: curIdx, agent: turn.agent, projectId: desktop.project.id, itemId });
        render();

        try {
            const res = await desktop.request('cliRun', {
                runId,
                agent: turn.agent,
                prompt,
                permissionMode: 'readonly',
                folder: desktop.workingFolder || '',
                enableSession: false
            });
            const reply = (res.output ?? '').trim();
            if (session.cancelled || res.cancelled) {
                turn.status = 'cancelled';
                turn.error = '圆桌辩论已中止。';
                session.status = 'cancelled';
                setStatus('已中止圆桌辩论。');
                render();
                return;
            }
            if (!res.ok) {
                turn.status = 'failed';
                turn.error = res.status || '发言执行失败。';
                session.status = 'failed';
                setStatus(`${agentName(turn.agent)} 发言失败：${turn.error}`, true);
                render();
                return;
            }
            turn.status = 'done';
            turn.output = reply;
            turn.vote = parseVote(reply);
            try {
                await desktop.updateWorkspace(state => {
                    state.handoffs.unshift({
                        id: itemId,
                        projectId: desktop.project.id,
                        agent: turn.agent,
                        task: `[圆桌辩论 · ${turn.seat}] ${session.topic}`,
                        mode: 'cli',
                        at: Date.now(),
                        sentAt: Date.now(),
                        cliState: 'ok',
                        durationMs: res.durationMs || 0,
                        receipt: reply
                    });
                });
                desktop.renderRecords();
            } catch { /* ignore */ }
            render();
            await advanceTurn(idx + 1);
        } finally {
            desktop.unregisterExternalRun(runId);
        }
    }

    async function startDebate() {
        const topic = (topicInput?.value ?? '').trim();
        if (!topic) {
            setStatus('请先输入需要四体辩论的议题。', true);
            topicInput?.focus();
            return;
        }
        session = {
            id: crypto.randomUUID(),
            topic,
            executionMode: desktop.getExecutionMode(),
            status: 'running',
            currentIndex: 0,
            cancelled: false,
            turns: seatSpec.map(s => ({
                agent: s.agent,
                seat: s.seat,
                prompt: s.prompt,
                status: 'pending',
                output: '',
                error: '',
                vote: '',
                runId: ''
            }))
        };
        render();
        await advanceTurn(0);
    }

    async function cancelDebate() {
        if (!session || !isRunning()) return;
        session.cancelled = true;
        const cur = session.turns[session.currentIndex];
        if (cur?.status === 'running' && cur.runId) {
            await desktop.request('cliCancel', { runId: cur.runId });
        }
        if (cur && (cur.status === 'running' || cur.status === 'waiting_receipt')) {
            cur.status = 'cancelled';
            cur.error = '用户已取消圆桌辩论。';
        }
        session.status = 'cancelled';
        setStatus('已取消圆桌辩论。');
        render();
    }

    function openDialog(prefillTopic = '') {
        if (topicInput) {
            if (prefillTopic) topicInput.value = prefillTopic;
            else if (!topicInput.value.trim() && editor?.value.trim()) topicInput.value = editor.value.trim();
        }
        render();
        if (!dialog.open) dialog.showModal();
        topicInput?.focus();
    }

    if (openBtn) openBtn.onclick = () => openDialog();
    if (closeBtn) closeBtn.onclick = () => dialog.close();
    if (startBtn) startBtn.onclick = () => void startDebate();
    if (cancelBtn) cancelBtn.onclick = () => void cancelDebate();
    if (resetBtn) resetBtn.onclick = () => { session = null; setStatus(''); render(); };
    dialog.addEventListener('keydown', e => { if (e.key === 'Escape') e.stopPropagation(); });

    window.tetraDebate = {
        open: openDialog,
        get session() { return session; }
    };
})();
