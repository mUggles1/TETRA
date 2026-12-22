(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    if (!desktop) return;

    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const names = M?.names ?? ['哈基米', '大白龙', '大肥鱼', '大小姐'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];
    const defaultInstructions = {
        gemini: '梳理需求目标、关键约束与分步实施方案。',
        codex: '根据前序方案完成具体实现、代码改动与自测说明。',
        dsh: '深入排查根因、边界风险与技术方案权衡。',
        claude: '审查代码质量、边界条件、安全隐患与回归测试覆盖。'
    };
    const presets = {
        four: [
            { agent: 'gemini', instruction: defaultInstructions.gemini, pauseAfter: false },
            { agent: 'dsh', instruction: defaultInstructions.dsh, pauseAfter: false },
            { agent: 'codex', instruction: defaultInstructions.codex, pauseAfter: false },
            { agent: 'claude', instruction: defaultInstructions.claude, pauseAfter: false }
        ],
        devReview: [
            { agent: 'codex', instruction: defaultInstructions.codex, pauseAfter: false },
            { agent: 'claude', instruction: defaultInstructions.claude, pauseAfter: false }
        ],
        debugFix: [
            { agent: 'dsh', instruction: defaultInstructions.dsh, pauseAfter: false },
            { agent: 'codex', instruction: '根据排障结论编写最小必要修复并补充测试。', pauseAfter: false },
            { agent: 'claude', instruction: defaultInstructions.claude, pauseAfter: false }
        ]
    };
    const MAX_STEPS = 12;
    const PROMPT_BUDGET = 11600;
    const APP_DRAFT_LIMIT = 3900;

    const byId = id => document.getElementById(id);
    const openBtn = byId('openPipeline');
    const dialog = byId('pipelineDialog');
    const closeBtn = byId('closePipeline');
    const taskInput = byId('pipelineTask');
    const handoffModeSelect = byId('pipelineHandoffMode');
    const execHint = byId('pipelineExecHint');
    const stepsConfigEl = byId('pipelineStepsConfig');
    const addStepBtn = byId('pipelineAddStep');
    const startBtn = byId('pipelineStart');
    const cancelBtn = byId('pipelineCancel');
    const resetBtn = byId('pipelineReset');
    const statusEl = byId('pipelineStatus');
    const runPanel = byId('pipelineRunPanel');
    const editor = byId('message');

    if (!dialog || !stepsConfigEl) return;

    let draftConfig = defaultConfig();
    let loadedProjectId = '';
    // 当前窗口内存中的活跃流水线（按项目存储，切换项目不丢状态）
    const runsByProject = new Map();

    function make(tag, className, text) {
        const el = document.createElement(tag);
        if (className) el.className = className;
        if (text !== undefined) el.textContent = text;
        return el;
    }

    function agentIndex(agentId) {
        return ids.indexOf(agentId);
    }

    function agentName(agentId) {
        const idx = agentIndex(agentId);
        return idx >= 0 ? names[idx] : agentId;
    }

    function defaultConfig() {
        return {
            handoffMode: 'auto',
            steps: presets.four.map((s, i) => ({
                id: `step-${i + 1}`,
                agent: s.agent,
                instruction: s.instruction,
                pauseAfter: Boolean(s.pauseAfter)
            }))
        };
    }

    function normalizeConfig(raw) {
        const mode = raw?.handoffMode === 'manual' ? 'manual' : 'auto';
        const steps = [];
        if (Array.isArray(raw?.steps)) {
            for (const step of raw.steps) {
                if (steps.length >= MAX_STEPS) break;
                const agent = String(step?.agent ?? '').trim().toLowerCase();
                if (!ids.includes(agent)) continue;
                steps.push({
                    id: String(step?.id || `step-${steps.length + 1}`),
                    agent,
                    instruction: String(step?.instruction ?? '').slice(0, 2000),
                    gitContext: step.gitContext === true,
                    readOnly: step.readOnly === true,
                    pauseAfter: Boolean(step?.pauseAfter)
                });
            }
        }
        return steps.length ? { handoffMode: mode, steps } : defaultConfig();
    }

    const checkpointKey = id => 'tetra-pipeline-v1:' + id;
    function restoreRun(project) {
        if (runsByProject.has(project.id)) return;
        try {
            const run = JSON.parse(localStorage.getItem(checkpointKey(project.id)));
            if (!run || run.projectId !== project.id || !Array.isArray(run.steps) ||
                !Number.isInteger(run.currentIndex) || !run.steps[run.currentIndex] ||
                !run.steps.every(s => ids.includes(s.agent))) return;
            if (run.status === 'running') {
                run.status = 'failed';
                const step = run.steps[run.currentIndex];
                step.status = 'failed';
                step.cliRunId = '';
                step.error = '上次执行中断，请检查实际修改后手动重试。';
            }
            run.restored = true;
            runsByProject.set(project.id, run);
        } catch { desktop.announce('无法恢复本项目流水线，请检查本地存储。'); }
    }

    function activeRun() {
        const proj = desktop.project;
        return proj ? (runsByProject.get(proj.id) ?? null) : null;
    }

    function setActiveRun(projectId, run) {
        const key = checkpointKey(projectId);
        try {
            if (run && run.status !== 'completed') localStorage.setItem(key, JSON.stringify(run));
            else localStorage.removeItem(key);
        } catch {
            try { localStorage.removeItem(key); } catch {}
            desktop.announce('流水线检查点保存失败，关闭窗口前请备份结果。');
        }
        if (run) runsByProject.set(projectId, run);
        else runsByProject.delete(projectId);
        syncTriggerBadge();
        if (desktop.project?.id === projectId) renderRunPanel();
    }

    function loadProjectConfig() {
        const proj = desktop.project;
        if (!proj) return;
        refreshTemplates();
        restoreRun(proj);
        loadedProjectId = proj.id;
        draftConfig = normalizeConfig(proj.pipelineConfig);
        if (handoffModeSelect) handoffModeSelect.value = draftConfig.handoffMode;
        renderConfigSteps();
        renderRunPanel();
        syncTriggerBadge();
    }

    let saveConfigTimer = 0;
    function scheduleSaveConfig() {
        const projId = desktop.project?.id;
        if (!projId) return;
        const snapshot = normalizeConfig(draftConfig);
        clearTimeout(saveConfigTimer);
        saveConfigTimer = setTimeout(() => {
            void desktop.updateWorkspace(state => {
                const proj = state.projects.find(item => item.id === projId);
                if (proj) proj.pipelineConfig = snapshot;
            }).catch(() => { /* ignore */ });
        }, 180);
    }

    function setStatus(message, isError = false) {
        if (!statusEl) return;
        statusEl.textContent = message || '';
        statusEl.dataset.state = isError ? 'error' : '';
    }

    function syncExecHint() {
        if (!execHint) return;
        const mode = desktop.getExecutionMode();
        const perm = desktop.getPermissionMode();
        const ctx = desktop.getIncludeContext();
        execHint.textContent = mode === 'cli'
            ? `执行通道：CLI 直连（${perm === 'write' ? '工作区写入' : '只读分析'}）${ctx ? ' · 附带项目上下文' : ''}`
            : `执行通道：桌面 App 交接（每步生成交接草稿并录入回执）${ctx ? ' · 附带项目上下文' : ''}`;
    }

    function syncTriggerBadge() {
        if (!openBtn) return;
        const run = activeRun();
        if (!run) {
            openBtn.textContent = '接力流水线';
            openBtn.classList.remove('is-active', 'is-waiting', 'is-error');
            document.dispatchEvent(new Event('tetra-hub-sync'));
            return;
        }
        const doneCount = run.steps.filter(s => s.status === 'done').length;
        const total = run.steps.length;
        openBtn.classList.toggle('is-active', run.status === 'running');
        openBtn.classList.toggle('is-waiting', run.status === 'waiting_handoff' || run.status === 'waiting_receipt');
        openBtn.classList.toggle('is-error', run.status === 'failed' || run.status === 'cancelled');
        if (run.status === 'running') openBtn.textContent = `流水线 ${doneCount + 1}/${total}`;
        else if (run.status === 'waiting_handoff') openBtn.textContent = `待交接 ${doneCount}/${total}`;
        else if (run.status === 'waiting_receipt') openBtn.textContent = `待回执 ${doneCount + 1}/${total}`;
        else if (run.status === 'failed') openBtn.textContent = `流水线失败 ${doneCount}/${total}`;
        else if (run.status === 'completed') openBtn.textContent = `流水线完成 ${total}/${total}`;
        else openBtn.textContent = '接力流水线';
        document.dispatchEvent(new Event('tetra-hub-sync'));
    }

    function isRunActive(run) {
        return Boolean(run && (run.status === 'running' || run.status === 'waiting_handoff' || run.status === 'waiting_receipt'));
    }

    const flowSelect=byId('flowTemplates');
    function refreshTemplates(id){
        const templates=desktop.project?.flowTemplates||[];
        flowSelect.replaceChildren(...templates.map(t=>new Option(t.name,t.id)));
        if(id)flowSelect.value=id;
    }
    byId('saveFlow').onclick=async()=>{
        const name=byId('flowName').value.trim(),pid=desktop.project.id;
        if(!name)return setStatus('请填写模板名。',true);
        const id=crypto.randomUUID();
        const config=normalizeConfig(draftConfig);
        try {
            await desktop.updateWorkspace(s=>{
                const p=s.projects.find(p=>p.id===pid);
                if(p.flowTemplates?.some(t=>t.name===name))throw Error('同名模板已存在，请换一个名称。');
                (p.flowTemplates??=[]).push({name,id,config});
            });
            refreshTemplates(id);setStatus('模板已保存。');
        } catch(e){setStatus(e.message,true);}
    };
    byId('loadFlow').onclick=()=>{
        const t=desktop.project.flowTemplates?.find(t=>t.id===flowSelect.value);
        if(!t||isRunActive(activeRun()))return;
        draftConfig=normalizeConfig(t.config);handoffModeSelect.value=draftConfig.handoffMode;
        renderConfigSteps();scheduleSaveConfig();
    };
    byId('deleteFlow').onclick=async()=>{
        const id=flowSelect.value,pid=desktop.project.id;
        if(!id||!confirm('删除此工作流模板？'))return;
        await desktop.updateWorkspace(s=>{
            const p=s.projects.find(p=>p.id===pid);
            p.flowTemplates=p.flowTemplates.filter(t=>t.id!==id);
        });
        refreshTemplates();
    };
    function drawGraph(locked){
        const graph=byId('flowGraph');
        graph.replaceChildren();
        draftConfig.steps.forEach((step,i)=>{
            if(i)graph.append(make('span','',draftConfig.steps[i-1].pauseAfter?'确认 →':'→'));
            const card=make('div','flow-node');
            card.style.borderColor=colors[agentIndex(step.agent)];
            card.draggable=!locked;
            card.ondragstart=e=>e.dataTransfer.setData('application/x-tetra-step',String(i));
            card.ondragover=e=>e.preventDefault();
            card.ondrop=e=>{
                e.preventDefault();
                const raw=e.dataTransfer.getData('application/x-tetra-step');
                if(locked||!/^\d+$/.test(raw)||!draftConfig.steps[Number(raw)])return;
                draftConfig.steps.splice(i,0,draftConfig.steps.splice(Number(raw),1)[0]);
                renderConfigSteps();scheduleSaveConfig();
            };
            card.append(make('strong','',(i+1)+' '+agentName(step.agent)));
            for(const [key,text] of [['gitContext','读取 Git'],['readOnly','CLI 只读']]){
                const label=make('label','',text);
                const check=make('input','');
                check.type='checkbox';check.checked=!!step[key];check.disabled=locked;
                check.onchange=()=>{step[key]=check.checked;renderConfigSteps();scheduleSaveConfig();};
                label.prepend(check);card.append(label);
            }
            graph.append(card);
        });
    }
    function renderConfigSteps() {
        const run = activeRun();
        const locked = isRunActive(run);
        drawGraph(locked);
        stepsConfigEl.replaceChildren();
        draftConfig.steps.forEach((step, idx) => {
            const row = make('div', 'pipeline-step-config');
            row.dataset.index = String(idx);

            const badge = make('span', 'pipeline-step-num', String(idx + 1));
            const colorIdx = agentIndex(step.agent);
            if (colorIdx >= 0) badge.style.borderColor = colors[colorIdx];

            const agentSel = make('select', 'desk-field pipeline-step-agent');
            agentSel.setAttribute('aria-label', `第 ${idx + 1} 步成员`);
            agentSel.disabled = locked;
            for (const [i, id] of ids.entries()) {
                const opt = make('option', '', names[i]);
                opt.value = id;
                agentSel.append(opt);
            }
            agentSel.value = step.agent;
            agentSel.onchange = () => {
                const prevDefault = defaultInstructions[step.agent];
                step.agent = agentSel.value;
                if (!step.instruction.trim() || step.instruction.trim() === prevDefault) {
                    step.instruction = defaultInstructions[step.agent] ?? '';
                }
                scheduleSaveConfig();
                renderConfigSteps();
            };

            const instrInput = make('input', 'desk-field pipeline-step-instruction');
            instrInput.type = 'text';
            instrInput.maxLength = 2000;
            instrInput.disabled = locked;
            instrInput.placeholder = defaultInstructions[step.agent] || '输入本步专属指令…';
            instrInput.value = step.instruction;
            instrInput.setAttribute('aria-label', `第 ${idx + 1} 步指令`);
            instrInput.addEventListener('input', () => {
                step.instruction = instrInput.value;
                scheduleSaveConfig();
            });

            const pauseLabel = make('label', 'desk-check pipeline-step-pause');
            pauseLabel.title = '勾选后，此步完成时会暂停等待人工确认再交给下一步';
            const pauseCheck = make('input');
            pauseCheck.type = 'checkbox';
            pauseCheck.checked = Boolean(step.pauseAfter);
            pauseCheck.disabled = locked || idx === draftConfig.steps.length - 1;
            pauseCheck.onchange = () => {
                step.pauseAfter = pauseCheck.checked;
                scheduleSaveConfig();
            };
            pauseLabel.append(pauseCheck, make('span', '', '停下确认'));

            const ops = make('div', 'pipeline-step-ops');
            const upBtn = make('button', 'desk-button pipeline-move-up', '↑');
            upBtn.type = 'button';
            upBtn.title = '上移一步';
            upBtn.disabled = locked || idx === 0;
            upBtn.onclick = () => {
                if (idx <= 0) return;
                [draftConfig.steps[idx - 1], draftConfig.steps[idx]] = [draftConfig.steps[idx], draftConfig.steps[idx - 1]];
                scheduleSaveConfig();
                renderConfigSteps();
            };

            const downBtn = make('button', 'desk-button pipeline-move-down', '↓');
            downBtn.type = 'button';
            downBtn.title = '下移一步';
            downBtn.disabled = locked || idx === draftConfig.steps.length - 1;
            downBtn.onclick = () => {
                if (idx >= draftConfig.steps.length - 1) return;
                [draftConfig.steps[idx], draftConfig.steps[idx + 1]] = [draftConfig.steps[idx + 1], draftConfig.steps[idx]];
                scheduleSaveConfig();
                renderConfigSteps();
            };

            const removeBtn = make('button', 'desk-button desk-danger pipeline-remove-step', '✕');
            removeBtn.type = 'button';
            removeBtn.title = '移除此步';
            removeBtn.disabled = locked || draftConfig.steps.length <= 1;
            removeBtn.onclick = () => {
                if (draftConfig.steps.length <= 1) return;
                draftConfig.steps.splice(idx, 1);
                scheduleSaveConfig();
                renderConfigSteps();
            };

            ops.append(upBtn, downBtn, removeBtn);
            if (step.readOnly) badge.title = '规划或审查 · CLI 强制只读';
            const route = desktop.getExecutionMode() === 'app' || desktop.latest?.desktopOnly?.includes(step.agent) ? '桌面' : step.readOnly ? '只读' : 'CLI';
            agentSel.selectedOptions[0].textContent += ' · '+route;
            row.append(badge, agentSel, instrInput, pauseLabel, ops);
            stepsConfigEl.append(row);
        });

        if (addStepBtn) addStepBtn.disabled = locked || draftConfig.steps.length >= MAX_STEPS;
        if (handoffModeSelect) handoffModeSelect.disabled = locked;
        if (taskInput) taskInput.disabled = locked;
        if (startBtn) startBtn.disabled = locked;
        if (cancelBtn) cancelBtn.hidden = !locked;
        if (resetBtn) resetBtn.hidden = !run || locked;
        for (const btn of dialog.querySelectorAll('.pipeline-preset-btn')) {
            btn.disabled = locked;
        }
    }

    function buildStepPrompt(run, stepIndex, maxChars = PROMPT_BUDGET) {
        const current = run.steps[stepIndex];
        const stepInstruction = (current.instruction || '').trim() || defaultInstructions[current.agent] || '推进当前步骤并给出明确结论。';
        const headerParts = [];
        const projectInfo=current.freshContext||run.projectContext;
        if (projectInfo) headerParts.push(projectInfo.trim(), '');
        headerParts.push(`[多成员接力流水线 · 第 ${stepIndex + 1}/${run.steps.length} 步 · 当前负责：${agentName(current.agent)}]`);
        headerParts.push('总任务：', run.task, '');
        headerParts.push('成员次序：' + run.steps.map((s, i) =>
            `${i + 1}.${agentName(s.agent)}${i === stepIndex ? '（当前）' : s.status === 'done' ? '（已完成）' : ''}`
        ).join(' → '));
        const header = headerParts.join('\n');

        const footerParts = [
            '',
            `[本步指令（第 ${stepIndex + 1} 步 · ${agentName(current.agent)}）]`,
            stepInstruction
        ];
        if (stepIndex > 0 && run.steps[stepIndex - 1].handoffNote) {
            footerParts.push('', '[人工交接补充说明]', run.steps[stepIndex - 1].handoffNote);
        }
        footerParts.push('', '请基于以上上下文直接产出本步结果，供后续交接或最终汇总使用。');
        const footer = footerParts.join('\n');

        const prevDone = [];
        for (let i = 0; i < stepIndex; i++) {
            if (run.steps[i].status === 'done') prevDone.push({ index: i, step: run.steps[i] });
        }
        const required = `${header}
${footer}`.trim();
        const prevCount = prevDone.length;
        if (required.length > maxChars) {
            return { prompt: '', complete: false, prevCount,
                error: `第 ${stepIndex + 1} 步必需内容共 ${required.length} 字，超过 ${maxChars} 字。请缩短总任务、本步指令或交接说明，或关闭附带项目上下文。` };
        }
        if (!prevCount) return { prompt: required, complete: true, prevCount };

        const formatPrev = (idx, step, body) => {
            const instr = (step.instruction || '').trim() || defaultInstructions[step.agent] || '';
            const lines = [`--- 第 ${idx + 1} 步 · ${agentName(step.agent)}（指令：${instr}）---`, body];
            if (step.handoffNote) lines.push(`[交接补充] ${step.handoffNote}`);
            return lines.join('\n');
        };

        const fullPrev = ['\n[前序步骤完整上下文]', ...prevDone.map(p => formatPrev(p.index, p.step, p.step.output || ''))].join('\n');
        const fullPrompt = `${header}${fullPrev}\n${footer}`.trim();
        if (fullPrompt.length <= maxChars) {
            return { prompt: fullPrompt, complete: true, prevCount: prevDone.length };
        }

        const notice = '\n[前序上下文已裁剪，原文保留在流水线面板]';
        let remaining = maxChars - required.length - notice.length;
        if (remaining < 0) return { prompt: required, complete: false, prevCount };
        const blocks = [];
        const marker = '\n…[已省略]…\n';
        for (const [i, p] of prevDone.entries()) {
            const block = formatPrev(p.index, p.step, p.step.output || '');
            const cap = Math.floor(remaining / (prevCount - i)) - 1;
            if (cap < marker.length + 2) continue;
            let body = block;
            if (block.length > cap) {
                const keep = cap - marker.length;
                const head = Math.ceil(keep / 2);
                const tail = keep - head;
                // Avoid cutting a Unicode surrogate pair at either boundary.
                body = block.slice(0, head).replace(/[\uD800-\uDBFF]$/, '') + marker +
                    block.slice(-tail).replace(/^[\uDC00-\uDFFF]/, '');
            }
            blocks.push(body);
            remaining -= body.length + 1;
        }
        return { prompt: `${header}${notice}${blocks.map(b => '\n' + b).join('')}\n${footer}`.trim(),
            complete: false, prevCount };
    }

    function stepStateText(status) {
        return {
            pending: '待执行',
            running: '执行中…',
            waiting_receipt: '待录入回执',
            done: '已完成',
            failed: '执行失败',
            cancelled: '已取消'
        }[status] ?? status;
    }

    function runStateText(status) {
        return {
            running: '流水线执行中',
            waiting_handoff: '等待人工确认交接',
            waiting_receipt: '等待桌面客户端回执',
            failed: '步骤失败（可原地重试）',
            cancelled: '已取消（可从中断步重试）',
            completed: '流水线全部完成'
        }[status] ?? status;
    }

    function renderRunPanel() {
        renderConfigSteps();
        const run = activeRun();
        runPanel.replaceChildren();
        if (!run) {
            runPanel.hidden = true;
            return;
        }
        runPanel.hidden = false;
        if (run.restored) runPanel.append(make('p', 'pipeline-note', '已恢复上次进度。继续前请核对项目目录及已完成的改动。'));

        const doneCount = run.steps.filter(s => s.status === 'done').length;
        const head = make('div', 'pipeline-run-head');
        const badge = make('span', 'pipeline-run-badge', `${runStateText(run.status)} · ${doneCount}/${run.steps.length}`);
        badge.dataset.state = run.status;
        const meta = make('span', 'pipeline-run-meta',
            `${run.executionMode === 'cli' ? 'CLI 直连' : '桌面 App'} · ${run.handoffMode === 'manual' ? '手动交接' : '自动交接'}`);
        head.append(badge, meta);
        runPanel.append(head);

        const list = make('div', 'pipeline-run-steps');
        run.steps.forEach((step, idx) => {
            const card = make('article', 'pipeline-run-card');
            card.dataset.stepIndex = String(idx);
            card.dataset.state = step.status;

            const top = make('div', 'pipeline-card-top');
            const num = make('span', 'pipeline-step-num', String(idx + 1));
            const title = make('strong', '', agentName(step.agent));
            const cIdx = agentIndex(step.agent);
            if (cIdx >= 0) title.style.color = colors[cIdx];
            const statePill = make('span', 'record-state pipeline-step-state', stepStateText(step.status));
            statePill.dataset.state = step.status === 'done' ? 'received'
                : step.status === 'running' || step.status === 'waiting_receipt' ? 'sent'
                : step.status === 'failed' || step.status === 'cancelled' ? step.status
                : 'pending';
            top.append(num, title);
            if (step.durationMs > 0) top.append(make('small', 'pipeline-step-time', `${(step.durationMs / 1000).toFixed(1)}s`));
            if (step.attempts > 1) top.append(make('small', 'pipeline-step-time', `第 ${step.attempts} 次尝试`));
            if (step.contextMeta) top.append(make('span', 'pipeline-ctx-tag', step.contextMeta));
            top.append(statePill);
            card.append(top);

            const instrLine = make('p', 'pipeline-card-instr',
                `指令：${(step.instruction || '').trim() || defaultInstructions[step.agent] || ''}`);
            card.append(instrLine);

            if (step.output) {
                const out = make('pre', 'pipeline-card-output', step.output);
                card.append(out);
            }
            if (step.error) {
                card.append(make('div', 'record-error', step.error));
            }

            // 桌面 App 模式：等待当前步人工录入回执
            if (run.status === 'waiting_receipt' && run.currentIndex === idx && step.status === 'waiting_receipt') {
                const box = make('div', 'pipeline-handoff-box');
                const tip = make('small', '', `已向 ${agentName(step.agent)} 桌面端发起交接，收到回复后粘贴到下方以继续流水线：`);
                const receiptInput = make('textarea', 'receipt-input pipeline-manual-receipt');
                receiptInput.id = 'pipelineManualReceipt';
                receiptInput.rows = 3;
                receiptInput.maxLength = 12000;
                receiptInput.placeholder = `粘贴 ${agentName(step.agent)} 的完整回复内容…`;
                const btnRow = make('div', 'pipeline-handoff-actions');
                const copyPromptBtn = make('button', 'desk-button', '复制完整交接文本');
                copyPromptBtn.type = 'button';
                copyPromptBtn.onclick = () => {
                    if (step.sentPrompt && window.TetraMarkdown?.copy) {
                        void window.TetraMarkdown.copy(step.sentPrompt, copyPromptBtn, '复制完整交接文本');
                    }
                };
                const submitBtn = make('button', 'desk-button pipeline-submit-receipt', '提交回执并推进');
                submitBtn.id = 'pipelineSubmitReceipt';
                submitBtn.type = 'button';
                submitBtn.onclick = () => {
                    const text = receiptInput.value.trim();
                    if (!text) { receiptInput.focus(); setStatus('请先粘贴本步回执内容。', true); return; }
                    void completeManualAppReceipt(run, idx, text);
                };
                btnRow.append(copyPromptBtn, submitBtn);
                box.append(tip, receiptInput, btnRow);
                card.append(box);
            }

            // 失败或取消步骤：支持微调本步指令并原地重试（保留全部前序上下文）
            if ((step.status === 'failed' || step.status === 'cancelled') && !isRunActive(run)) {
                const prevAllDone = run.steps.slice(0, idx).every(s => s.status === 'done');
                if (prevAllDone) {
                    const retryBox = make('div', 'pipeline-retry-box');
                    const editInstr = make('input', 'desk-field pipeline-retry-instr');
                    editInstr.type = 'text';
                    editInstr.value = step.instruction || '';
                    editInstr.placeholder = '可微调本步指令后原地重试…';
                    editInstr.setAttribute('aria-label', `重试第 ${idx + 1} 步指令`);
                    const retryBtn = make('button', 'desk-button pipeline-retry-step', `↻ 重试第 ${idx + 1} 步（保留前序上下文）`);
                    retryBtn.type = 'button';
                    retryBtn.onclick = () => {
                        step.instruction = editInstr.value.trim();
                        void executeStep(run, idx, true);
                    };
                    retryBox.append(editInstr, retryBtn);
                    card.append(retryBox);
                }
            }

            list.append(card);
        });
        runPanel.append(list);

        // 等待手动交接确认卡片
        if (run.status === 'waiting_handoff' && run.currentIndex > 0 && run.currentIndex < run.steps.length) {
            const prevStep = run.steps[run.currentIndex - 1];
            const nextStep = run.steps[run.currentIndex];
            const preview = buildStepPrompt(run, run.currentIndex, (run.steps[run.currentIndex]?.channel || run.executionMode) === 'app' ? APP_DRAFT_LIMIT : PROMPT_BUDGET);
            const box = make('div', 'pipeline-handoff-box is-handoff');
            const heading = make('strong', '',
                `等待手动交接：第 ${run.currentIndex} 步（${agentName(prevStep.agent)}） → 第 ${run.currentIndex + 1} 步（${agentName(nextStep.agent)}）`);
            const summary = make('small', '',
                preview.error || `前序 ${preview.prevCount} 步（共 ${preview.prompt.length} 字 · ${preview.complete ? '完整上下文' : '部分历史已省略'}）`);
            const noteInput = make('textarea', 'receipt-input pipeline-handoff-note');
            noteInput.id = 'pipelineHandoffNote';
            noteInput.rows = 2;
            noteInput.maxLength = 1500;
            noteInput.placeholder = `可选：给 ${agentName(nextStep.agent)} 补充人工交接意见或修正重点…`;
            noteInput.value = prevStep.handoffNote || '';

            const actions = make('div', 'pipeline-handoff-actions');
            const contBtn = make('button', 'desk-button pipeline-continue-btn',
                `确认交接给 ${agentName(nextStep.agent)} ▸`);
            contBtn.id = 'pipelineContinue';
            contBtn.type = 'button';
            contBtn.onclick = () => {
                prevStep.handoffNote = noteInput.value.trim();
                run.status = 'running';
                setActiveRun(run.projectId, run);
                void executeStep(run, run.currentIndex, false);
            };
            actions.append(contBtn);
            box.append(heading, summary, noteInput, actions);
            runPanel.append(box);
        }
    }

    async function completeManualAppReceipt(run, stepIndex, receiptText) {
        const step = run.steps[stepIndex];
        step.status = 'done';
        step.output = receiptText;
        step.error = '';
        if (step.itemId) {
            try {
                await desktop.updateWorkspace(state => {
                    const entry = state.handoffs.find(r => r.id === step.itemId);
                    if (entry) {
                        entry.sentAt ??= Date.now();
                        entry.receipt = receiptText;
                    }
                });
                desktop.renderRecords();
            } catch { /* ignore */ }
        }
        const curIdx = agentIndex(step.agent);
        if (stepIndex + 1 < run.steps.length) {
            const nextIdx = agentIndex(run.steps[stepIndex + 1].agent);
            desktop.flashTransfer(curIdx, nextIdx >= 0 ? nextIdx : 0);
        } else {
            desktop.flashTransfer(curIdx, 0);
        }
        await finishStepTransition(run, stepIndex);
    }

    async function finishStepTransition(run, stepIndex) {
        if (run.cancelled) return;
        const step = run.steps[stepIndex];
        const hasNext = stepIndex + 1 < run.steps.length;
        if (!hasNext) {
            run.status = 'completed';
            run.currentIndex = stepIndex;
            setStatus(`流水线已完成全部 ${run.steps.length} 步接力。`);
            desktop.announce(`接力流水线已完成全部 ${run.steps.length} 步。`);
            setActiveRun(run.projectId, run);
            return;
        }
        run.currentIndex = stepIndex + 1;
        const shouldPause = run.handoffMode === 'manual' || Boolean(step.pauseAfter);
        if (shouldPause) {
            run.status = 'waiting_handoff';
            setStatus(`第 ${stepIndex + 1} 步已完成，等待人工确认后交接给 ${agentName(run.steps[run.currentIndex].agent)}。`);
            desktop.announce(`流水线暂停待交接：请确认后转交 ${agentName(run.steps[run.currentIndex].agent)}。`);
            setActiveRun(run.projectId, run);
            return;
        }
        run.status = 'running';
        setActiveRun(run.projectId, run);
        await executeStep(run, run.currentIndex, false);
    }

    async function executeStep(run, stepIndex, isRetry) {
        if (run.restored) {
            if (desktop.project?.id !== run.projectId || (desktop.workingFolder || '') !== run.workFolder) {
                run.status = run.steps[stepIndex].status = 'cancelled';
                setActiveRun(run.projectId, run);
                setStatus('工作目录已变化，请切回原工作区再继续。', true);
                return;
            }
            if (!confirm('继续恢复的流水线？执行权限：' + run.permissionMode + '，目录：' + (run.workFolder || '默认'))) {
                run.status = run.steps[stepIndex].status = 'cancelled';
                setActiveRun(run.projectId, run);
                return;
            }
            run.restored = false;
        }
        const step = run.steps[stepIndex];
        const memberIdx = agentIndex(step.agent);
        if (memberIdx < 0) return;

        run.cancelled = false;
        run.currentIndex = stepIndex;
        step.attempts = (step.attempts || 0) + 1;
        step.error = '';

        const prevIdx = stepIndex > 0 ? agentIndex(run.steps[stepIndex - 1].agent) : 0;
        const promptLimit = (step.channel || run.executionMode) === 'app' ? APP_DRAFT_LIMIT : PROMPT_BUDGET;
        if(step.gitContext){
            const data=run.workFolder?await desktop.request('projectContext',{folder:run.workFolder}):null;
            if(run.cancelled)return;
            if(!data?.ok||!data.context){
                run.status=step.status='failed';
                step.error='未获取 Git 上下文，请关联有效项目并重试。';
                setActiveRun(run.projectId,run);return;
            }
            step.freshContext=data.context;
        }
        const built = buildStepPrompt(run, stepIndex, promptLimit);
        step.sentPrompt = built.prompt;
        if (built.error) {
            step.status = 'failed';
            step.error = built.error;
            step.contextMeta = '';
            run.status = 'failed';
            setStatus(built.error, true);
            setActiveRun(run.projectId, run);
            return;
        }
        step.contextMeta = stepIndex === 0
            ? '首棒启动'
            : (built.complete
                ? `完整继承前 ${built.prevCount} 步 (${built.prompt.length} 字)`
                : `前序 ${built.prevCount} 步历史已裁剪 (${built.prompt.length} 字)`);

        const itemId = crypto.randomUUID();
        const cliRunId = crypto.randomUUID();
        step.itemId = itemId;
        step.cliRunId = cliRunId;

        const shortTask = `[流水线 ${stepIndex + 1}/${run.steps.length}${isRetry ? ' · 重试' : ''}] ${run.task}`;
        desktop.flashTransfer(prevIdx >= 0 ? prevIdx : 0, memberIdx);

        if ((step.channel || run.executionMode) === 'app') {
            step.status = 'waiting_receipt';
            run.status = 'waiting_receipt';
            setStatus(`正在向 ${agentName(step.agent)} 桌面 App 发起第 ${stepIndex + 1} 步交接…`);
            setActiveRun(run.projectId, run);

            const openRes = await desktop.request('open', { agent: step.agent, draft: built.prompt });
            if (run.cancelled) return;
            if (!openRes.ok) {
                step.status = 'failed';
                step.error = openRes.status || '桌面 App 交接失败。';
                run.status = 'failed';
                setStatus(step.error, true);
                setActiveRun(run.projectId, run);
                return;
            }
            try {
                await desktop.updateWorkspace(state => {
                    state.handoffs.unshift({
                        id: itemId,
                        projectId: run.projectId,
                        agent: step.agent,
                        task: shortTask,
                        mode: openRes.mode || 'draft',
                        at: Date.now(),
                        pipelineId: run.id,
                        pipelineStep: stepIndex + 1,
                        pipelineTotal: run.steps.length
                    });
                });
                desktop.renderRecords();
            } catch { /* ignore */ }
            setStatus(`第 ${stepIndex + 1} 步已交接给 ${agentName(step.agent)} 桌面端（${openRes.status || '待回执'}），请粘贴回执继续。`);
            setActiveRun(run.projectId, run);
            return;
        }

        // CLI 直连模式
        if (run.permissionMode === 'write' && !run.workFolder) {
            step.status = 'failed';
            step.error = '工作区写入模式需要先为当前项目关联本地文件夹。';
            run.status = 'failed';
            setStatus(step.error, true);
            setActiveRun(run.projectId, run);
            return;
        }

        step.status = 'running';
        run.status = 'running';
        setStatus(`正在执行第 ${stepIndex + 1}/${run.steps.length} 步：${agentName(step.agent)}…`);
        desktop.registerExternalRun(cliRunId, { index: memberIdx, agent: step.agent, projectId: run.projectId, itemId });
        setActiveRun(run.projectId, run);

        try {
            await desktop.updateWorkspace(state => {
                state.handoffs.unshift({
                    id: itemId,
                    runId: cliRunId,
                    projectId: run.projectId,
                    agent: step.agent,
                    task: shortTask,
                    mode: 'cli',
                    at: Date.now(),
                    sentAt: Date.now(),
                    pipelineId: run.id,
                    pipelineStep: stepIndex + 1,
                    pipelineTotal: run.steps.length
                });
            });
            desktop.renderRecords();
        } catch {
            desktop.unregisterExternalRun(cliRunId);
            step.status = 'failed';
            step.error = '工作区保存失败，已停止当前步骤。';
            run.status = 'failed';
            setStatus(step.error, true);
            setActiveRun(run.projectId, run);
            return;
        }

        try {
            const res = await desktop.request('cliRun', {
                runId: cliRunId,
                agent: step.agent,
                prompt: built.prompt,
                permissionMode: step.readOnly ? 'readonly' : run.permissionMode,
                folder: run.workFolder,
                enableSession: false
            });
            const replyText = (res.output ?? '').trim();
            const cliState = res.ok ? 'ok'
                : (res.cancelled || run.cancelled) ? 'cancelled'
                : res.timedOut ? 'timeout'
                : 'failed';
            const durationMs = Math.max(0, Number(res.durationMs) || 0);
            const errText = res.ok ? '' : (res.status || (cliState === 'cancelled' ? '已取消流水线。' : cliState === 'timeout' ? '步骤执行超时。' : '步骤执行失败。'));

            try {
                await desktop.updateWorkspace(state => {
                    const entry = state.handoffs.find(r => r.id === itemId);
                    if (!entry) return;
                    entry.cliState = cliState;
                    if (durationMs > 0) entry.durationMs = durationMs;
                    if (typeof res.exitCode === 'number') entry.exitCode = res.exitCode;
                    if (replyText) entry.receipt = res.truncated ? `${replyText}\n\n[输出已截断]` : replyText;
                    if (errText) entry.error = errText;
                    else delete entry.error;
                });
                desktop.renderRecords();
            } catch { /* ignore */ }

            if (run.cancelled || res.cancelled) {
                step.status = 'cancelled';
                step.durationMs = durationMs;
                if (replyText) step.output = replyText;
                step.error = '已取消当前步骤（可点击重试继续）。';
                run.status = 'cancelled';
                setStatus('流水线已取消，前序已完成步骤均已保留。');
                setActiveRun(run.projectId, run);
                return;
            }

            if (!res.ok) {
                step.status = 'failed';
                step.durationMs = durationMs;
                if (replyText) step.output = replyText;
                step.error = errText;
                run.status = 'failed';
                setStatus(`第 ${stepIndex + 1} 步（${agentName(step.agent)}）执行失败，可原地重试。`, true);
                desktop.announce(`流水线第 ${stepIndex + 1} 步失败：${errText}`);
                setActiveRun(run.projectId, run);
                return;
            }

            step.status = 'done';
            step.durationMs = durationMs;
            step.output = res.truncated ? `${replyText}\n\n[输出已截断]` : replyText;
            step.error = '';
            desktop.flashTransfer(memberIdx, stepIndex + 1 < run.steps.length ? agentIndex(run.steps[stepIndex + 1].agent) : 0);
            await finishStepTransition(run, stepIndex);
        } finally {
            desktop.unregisterExternalRun(cliRunId);
        }
    }

    async function startPipeline() {
        const task = (taskInput?.value ?? '').trim();
        if (!task) {
            setStatus('请先输入流水线总任务。', true);
            taskInput?.focus();
            return;
        }
        const project = desktop.project;
        if (!project) return;
        const norm = normalizeConfig({
            handoffMode: handoffModeSelect?.value || draftConfig.handoffMode,
            steps: draftConfig.steps
        });
        draftConfig = norm;
        scheduleSaveConfig();

        const execMode = desktop.getExecutionMode();
        const permissionMode = desktop.getPermissionMode();
        const workFolder = desktop.workingFolder || '';
        if (execMode === 'cli' && permissionMode === 'write' && !workFolder) {
            setStatus('工作区写入模式需要先为当前项目关联本地文件夹。', true);
            return;
        }

        let projectContext = '';
        if (desktop.getIncludeContext() && workFolder) {
            const ctxRes = await desktop.request('projectContext', { folder: workFolder });
            if (ctxRes.ok && ctxRes.context) projectContext = ctxRes.context;
        }

        const run = {
            id: crypto.randomUUID(),
            projectId: project.id,
            task,
            handoffMode: norm.handoffMode,
            executionMode: execMode,
            permissionMode,
            workFolder,
            projectContext,
            status: 'running',
            currentIndex: 0,
            cancelled: false,
            steps: norm.steps.map(s => ({
                id: s.id,
                agent: s.agent,
                instruction: s.instruction,
                gitContext: s.gitContext,
                readOnly: s.readOnly,
                channel: execMode === 'app' || desktop.latest?.desktopOnly?.includes(s.agent) ? 'app' : 'cli',
                pauseAfter: Boolean(s.pauseAfter),
                status: 'pending',
                output: '',
                error: '',
                handoffNote: '',
                durationMs: 0,
                attempts: 0,
                itemId: '',
                cliRunId: '',
                contextMeta: '',
                sentPrompt: ''
            }))
        };
        setActiveRun(project.id, run);
        await executeStep(run, 0, false);
    }

    async function cancelPipeline() {
        const run = activeRun();
        if (!run || !isRunActive(run)) return;
        run.cancelled = true;
        const curStep = run.steps[run.currentIndex];
        if (curStep && curStep.status === 'running' && curStep.cliRunId) {
            setStatus('正在取消当前步骤…');
            await desktop.request('cliCancel', { runId: curStep.cliRunId });
        }
        if (curStep && (curStep.status === 'running' || curStep.status === 'waiting_receipt' || curStep.status === 'pending')) {
            curStep.status = 'cancelled';
            curStep.error = '用户已取消流水线。';
        }
        run.status = 'cancelled';
        setStatus('流水线已取消，前序已完成步骤产出已保留。');
        desktop.announce('已取消接力流水线。');
        setActiveRun(run.projectId, run);
    }

    function openDialog() {
        if (loadedProjectId !== desktop.project?.id) loadProjectConfig();
        syncExecHint();
        if (taskInput && !taskInput.value.trim() && editor?.value.trim()) {
            taskInput.value = editor.value.trim();
        }
        renderRunPanel();
        if (!dialog.open) dialog.showModal();
        taskInput?.focus();
    }

    if (openBtn) openBtn.onclick = openDialog;
    if (closeBtn) closeBtn.onclick = () => dialog.close();
    if (handoffModeSelect) handoffModeSelect.onchange = () => {
        draftConfig.handoffMode = handoffModeSelect.value === 'manual' ? 'manual' : 'auto';
        scheduleSaveConfig();
    };
    if (addStepBtn) addStepBtn.onclick = () => {
        if (draftConfig.steps.length >= MAX_STEPS) return;
        const nextAgent = ids[draftConfig.steps.length % ids.length];
        draftConfig.steps.push({
            id: `step-${Date.now()}-${draftConfig.steps.length + 1}`,
            agent: nextAgent,
            instruction: defaultInstructions[nextAgent] ?? '',
            pauseAfter: false
        });
        scheduleSaveConfig();
        renderConfigSteps();
    };
    for (const btn of dialog.querySelectorAll('.pipeline-preset-btn')) {
        btn.addEventListener('click', () => {
            const key = btn.dataset.preset;
            if (!presets[key]) return;
            draftConfig.steps = presets[key].map((s, i) => ({
                id: `step-${i + 1}`,
                agent: s.agent,
                instruction: s.instruction,
                pauseAfter: Boolean(s.pauseAfter)
            }));
            scheduleSaveConfig();
            renderConfigSteps();
        });
    }
    byId('autoTeam').onclick=()=>{
        if(isRunActive(activeRun()))return;
        const task=taskInput.value.trim();
        if(!task)return setStatus('请先填写总任务，再生成分工。',true);
        const fix=/修复|故障|报错|bug|崩溃|异常/i.test(task);
        const review=/审查|审计|只读|评估|review/i.test(task)&&!fix;
        const parts=task.split(/[；;\n]+/u).map(v=>v.trim()).filter(Boolean);
        const planned=[];
        function assign(agent,instruction,readOnly=true,pauseAfter=false){
            planned.push({id:crypto.randomUUID(),agent,instruction,readOnly,pauseAfter});
        }
        if(fix)assign('dsh','定位根因，提出可复现步骤、最小修复建议及边界测试。不要修改文件。');
        if(parts.length>1||!fix)assign('claude','分析需求依赖，列出执行顺序和可验证的验收条件，不改文件。');
        if(parts.length>MAX_STEPS-planned.length-1 || parts.some(t=>t.length>1800))
            return setStatus('子任务过多或过长，请拆成多条流水线。',true);
        for(const part of parts)assign('codex',(review?'只读复核并列举证据：':'根据总任务及前序结论，完成此部分并给出可复现的测试记录：')+part,review);
        assign('claude','独立交叉审查各子任务，逐条核查证据。输出通过项、未通过项和下一步，禁止修改文件。');
        draftConfig={steps:planned,handoffMode:handoffModeSelect.value};
        renderConfigSteps();scheduleSaveConfig();
        setStatus('已按任务类型生成 '+planned.length+' 步，桌面步骤需手动回执。确认分工和权限后启动。');
    };
    if (startBtn) startBtn.onclick = () => void startPipeline();
    if (cancelBtn) cancelBtn.onclick = () => void cancelPipeline();
    if (resetBtn) resetBtn.onclick = () => {
        const proj = desktop.project;
        if (!proj) return;
        setActiveRun(proj.id, null);
        setStatus('已重置流水线状态，可调整步骤后重新开始。');
    };
    dialog.addEventListener('keydown', event => { if (event.key === 'Escape') event.stopPropagation(); });
    document.addEventListener('tetra-project-view', () => {
        if (loadedProjectId !== desktop.project?.id) loadProjectConfig();
        else syncExecHint();
    });

    window.tetraPipeline = {
        open: openDialog,
        get activeRun() { return activeRun(); },
        get config() { return normalizeConfig(draftConfig); }
    };
    loadProjectConfig();
})();
