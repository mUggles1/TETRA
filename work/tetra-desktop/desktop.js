(() => {
    'use strict';
    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const names = M?.names ?? ['哈基米', '大白龙', '大肥鱼', '大小姐'];
    const roles = M?.workRoles ?? ['总指挥拆解与汇总', '代码实现与执行', '深度分析与排障', '架构与代码审查'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];
    const icons = window.TetraAvatars ?? [];
    const bridge = window.chrome?.webview;
    const byId = id => document.getElementById(id);
    const modal = byId('connections'), projects = byId('projectDialog');
    const drawer = byId('recordsList'), toast = byId('desktopToast');
    const editor = byId('message'), compose = byId('composer');
    const waiting = new Map();
    const store = window.TetraWorkspace;
    const projectSelect = byId('projectSelect'), projectForm = byId('projectForm');
    const renameProjectBtn = byId('renameProject'), deleteProjectBtn = byId('deleteProject');
    const projectFormSubmit = byId('projectFormSubmit');
    const recordSearch = byId('recordSearch'), recordAgentFilter = byId('recordAgentFilter');
    const recordsCount = byId('recordsCount');
    const executionMode = byId('executionMode'), cliPermission = byId('cliPermission');
    const includeContext = byId('includeContext'), includeHistory = byId('includeHistory');
    const arenaWorktrees = byId('arenaWorktrees');
    const resetSessionBtn = byId('resetSession');
    const cancelCliBtn = byId('cancelCliRun');
    const projectDrafts = new Map(), receiptDrafts = new Map(), liveStreams = new Map();
    const EXEC_MODE_KEY = 'tetra-exec-mode';
    const INCLUDE_HISTORY_KEY = 'tetra-include-history';
    let workspace = { projects: [store.defaultProject], handoffs: [] };
    let activeId = store.defaultProject.id;
    const activeRuns = new Map();
    let toastTimer = 0, appDispatching = false, connectionData = null;
    let appSettings = { minimizeToTray: true, cliTimeoutSeconds: 180, agentModels: {} };
    const pingResults = new Map();
    const cliTimeoutInput = byId('cliTimeoutInput');
    const connectionSettingsStatus = byId('connectionSettingsStatus');

    function focusedMemberIndex() {
        const btn = document.querySelector('.node[aria-pressed="true"]');
        return btn ? Number(btn.dataset.member) : -1;
    }

    function syncRunningIndicators() {
        const busyCounts = [0, 0, 0, 0];
        for (const run of activeRuns.values()) {
            if (run.index >= 0 && run.index < busyCounts.length) busyCounts[run.index]++;
        }
        document.dispatchEvent(new CustomEvent('tetra-member-states', { detail: { busyCounts } }));
        if (!activeRuns.size) {
            cancelCliBtn.hidden = true;
            cancelCliBtn.disabled = false;
            cancelCliBtn.textContent = '中止';
            return;
        }
        cancelCliBtn.hidden = false;
        const focusedIdx = focusedMemberIndex();
        if (focusedIdx >= 0 && busyCounts[focusedIdx] > 0 && activeRuns.size > busyCounts[focusedIdx]) {
            cancelCliBtn.textContent = `中止${names[focusedIdx]}`;
        } else {
            cancelCliBtn.textContent = activeRuns.size > 1 ? `中止全部 (${activeRuns.size})` : '中止';
        }
    }

    function getProjectSession(projectId, agentId) {
        const proj = workspace.projects.find(item => item.id === projectId);
        const value = proj?.sessions?.[agentId];
        return typeof value === 'string' && value.trim() ? value.trim() : '';
    }

    async function setProjectSession(projectId, agentId, sessionId) {
        try {
            workspace = await store.update(state => {
                const proj = state.projects.find(item => item.id === projectId);
                if (!proj) return;
                if (!proj.sessions || typeof proj.sessions !== 'object') proj.sessions = {};
                if (sessionId) {
                    proj.sessions[agentId] = sessionId;
                    if (proj.freshSessions) delete proj.freshSessions[agentId];
                } else {
                    delete proj.sessions[agentId];
                    proj.freshSessions ??= {};
                    proj.freshSessions[agentId] = true;
                }
            });
            syncSessionControls();
        } catch { /* ignore */ }
    }

    function syncSessionControls() {
        if (!resetSessionBtn) return;
        const isCli = executionMode.value === 'cli' && includeHistory.checked;
        if (!isCli) { resetSessionBtn.hidden = true; return; }
        const project = activeProject();
        const focusedIdx = focusedMemberIndex();
        if (focusedIdx >= 0) {
            const agentId = ids[focusedIdx];
            const hasSession = Boolean(getProjectSession(project.id, agentId));
            resetSessionBtn.hidden = !hasSession;
            resetSessionBtn.title = `清除${names[focusedIdx]}在当前项目的原生会话 ID，开启全新上下文`;
        } else {
            const activeAgents = ids.filter(id => Boolean(getProjectSession(project.id, id)));
            resetSessionBtn.hidden = activeAgents.length === 0;
            const who = activeAgents.map(id => names[ids.indexOf(id)]).join('、');
            resetSessionBtn.title = `清除当前项目的原生会话（${who}），下次发送将以全新上下文开始`;
        }
    }

    const hubBtn = byId('composerHubBtn');
    const hubMenu = byId('composerHubMenu');
    const hubBadge = byId('composerHubBadge');
    const hubOptionsDivider = byId('hubOptionsDivider');
    const hubOptionsTitle = byId('hubOptionsTitle');

    function setHubMenu(open) {
        if (!hubMenu || !hubBtn) return;
        hubMenu.hidden = !open;
        hubBtn.setAttribute('aria-expanded', String(open));
    }

    function syncComposerHubBadge() {
        if (!hubBtn || !hubBadge) return;
        const pipeBtn = byId('openPipeline');
        const arenaBtn = byId('openArena');
        const pipeWaiting = Boolean(pipeBtn?.classList.contains('is-waiting'));
        const pipeActive = Boolean(pipeBtn?.classList.contains('is-active'));
        const pipeError = Boolean(pipeBtn?.classList.contains('is-error'));
        const arenaOn = Boolean(arenaWorktrees?.checked);
        const arenaActive = Boolean(arenaBtn?.classList.contains('is-active'));
        hubBtn.classList.toggle('is-active', pipeActive || arenaOn || arenaActive);
        hubBtn.classList.toggle('is-waiting', pipeWaiting);
        hubBtn.classList.toggle('is-error', pipeError && !pipeActive && !pipeWaiting);
        let badgeText = '';
        if (pipeWaiting) badgeText = '待交接';
        else if (pipeActive) badgeText = '接力中';
        else if (arenaOn) badgeText = '竞技';
        else if (pipeError) badgeText = '异常';
        else if (arenaActive) badgeText = '•';
        hubBadge.textContent = badgeText;
        hubBadge.hidden = !badgeText;
    }

    if (hubBtn && hubMenu) {
        hubBtn.onclick = () => setHubMenu(hubMenu.hidden);
        hubMenu.addEventListener('click', event => {
            if (event.target.closest('button')) setHubMenu(false);
        });
        document.addEventListener('pointerdown', event => {
            if (!hubMenu.hidden && !event.target.closest('.composer-hub')) setHubMenu(false);
        });
        document.addEventListener('keydown', event => {
            if (event.key === 'Escape' && !hubMenu.hidden) {
                event.stopPropagation();
                setHubMenu(false);
                hubBtn.focus();
            }
        });
    }
    const openSlashBtn = byId('openSlashPalette');
    if (openSlashBtn) {
        openSlashBtn.onclick = () => {
            setHubMenu(false);
            editor.value = '/';
            editor.focus();
            editor.dispatchEvent(new Event('input', { bubbles: true }));
        };
    }
    if (arenaWorktrees) arenaWorktrees.onchange = () => syncComposerHubBadge();
    document.addEventListener('tetra-hub-sync', syncComposerHubBadge);

    function syncExecutionControls() {
        const isCli = executionMode.value === 'cli';
        cliPermission.hidden = !isCli;
        if (includeHistory?.parentElement) includeHistory.parentElement.hidden = !isCli;
        if (arenaWorktrees?.parentElement) arenaWorktrees.parentElement.hidden = !isCli;
        if (hubOptionsDivider) hubOptionsDivider.hidden = !isCli;
        if (hubOptionsTitle) hubOptionsTitle.hidden = !isCli;
        cliPermission.dataset.mode = cliPermission.value;
        syncSessionControls();
        syncComposerHubBadge();
    }
    try {
        const savedMode = localStorage.getItem(EXEC_MODE_KEY);
        if (savedMode === 'app' || savedMode === 'cli') executionMode.value = savedMode;
        const savedHistory = localStorage.getItem(INCLUDE_HISTORY_KEY);
        if (savedHistory === '0') includeHistory.checked = false;
    } catch { /* ignore */ }
    cliPermission.value = 'readonly';
    syncExecutionControls();

    let applyingRemoteSettings = false;
    const defaultPortraits = Array.isArray(window.TetraPortraits) ? [...window.TetraPortraits] : [];
    const customPortraitFlags = new Set();

    async function savePreferences(patch) {
        try {
            const res = await request('savePreferences', patch);
            if (res.ok && res.settings) appSettings = res.settings;
            return res;
        } catch {
            return { ok: false };
        }
    }

    function applyCustomPortraits(map) {
        if (!Array.isArray(window.TetraPortraits) || !map || typeof map !== 'object') return;
        customPortraitFlags.clear();
        ids.forEach((id, idx) => {
            if (typeof map[id] === 'string' && map[id].startsWith('data:image/')) {
                window.TetraPortraits[idx] = map[id];
                customPortraitFlags.add(id);
            } else if (defaultPortraits[idx]) {
                window.TetraPortraits[idx] = defaultPortraits[idx];
            }
        });
        document.dispatchEvent(new CustomEvent('tetra-portraits-changed', {
            detail: { customIds: [...customPortraitFlags] }
        }));
    }

    function applyLoadedSettings(settings, customPortraits = null) {
        if (settings && typeof settings === 'object') appSettings = settings;
        if (customPortraits) applyCustomPortraits(customPortraits);
        const uiPrefs = appSettings.uiPreferences;
        applyingRemoteSettings = true;
        try {
            if (uiPrefs?.executionMode === 'cli' || uiPrefs?.executionMode === 'app') {
                executionMode.value = uiPrefs.executionMode;
                try { localStorage.setItem(EXEC_MODE_KEY, executionMode.value); } catch { /* ignore */ }
            }
            if (typeof uiPrefs?.includeHistory === 'boolean') {
                includeHistory.checked = uiPrefs.includeHistory;
                try { localStorage.setItem(INCLUDE_HISTORY_KEY, includeHistory.checked ? '1' : '0'); } catch { /* ignore */ }
            }
            syncExecutionControls();
            if (typeof uiPrefs?.showConstellations === 'boolean' &&
                window.tetraOrbitControl &&
                window.tetraOrbitControl.constellations !== uiPrefs.showConstellations) {
                window.tetraOrbitControl.toggleConstellations(uiPrefs.showConstellations);
            }
        } finally {
            applyingRemoteSettings = false;
        }
        document.dispatchEvent(new CustomEvent('tetra-settings-loaded', {
            detail: { settings: appSettings }
        }));
    }

    executionMode.onchange = () => {
        try { localStorage.setItem(EXEC_MODE_KEY, executionMode.value); } catch { /* ignore */ }
        syncExecutionControls();
        if (!applyingRemoteSettings) {
            void savePreferences({ uiPreferences: { executionMode: executionMode.value } });
        }
    };
    includeHistory.onchange = () => {
        try { localStorage.setItem(INCLUDE_HISTORY_KEY, includeHistory.checked ? '1' : '0'); } catch { /* ignore */ }
        syncSessionControls();
        if (!applyingRemoteSettings) {
            void savePreferences({ uiPreferences: { includeHistory: includeHistory.checked } });
        }
    };
    if (resetSessionBtn) resetSessionBtn.onclick = async () => {
        const project = activeProject();
        const focusedIdx = focusedMemberIndex();
        if (focusedIdx >= 0) {
            await setProjectSession(project.id, ids[focusedIdx], null);
            announce(`已重置${names[focusedIdx]}的原生会话，下一条将以全新上下文开始。`);
        } else {
            try {
                workspace = await store.update(state => {
                    const proj = state.projects.find(item => item.id === project.id);
                    if (proj) {
                        delete proj.sessions;
                        proj.freshSessions = Object.fromEntries(ids.map(id => [id, true]));
                    }
                });
                syncSessionControls();
                announce('已重置当前项目的全部原生会话，下次发送将以全新上下文开始。');
            } catch { /* ignore */ }
        }
    };
    cliPermission.onchange = () => {
        if (cliPermission.value === 'write') {
            const ok = confirm('切换到「工作区写入」后，本机 CLI 将允许修改关联项目目录中的文件。确定开启吗？');
            if (!ok) cliPermission.value = 'readonly';
        }
        syncExecutionControls();
    };
    cancelCliBtn.onclick = async () => {
        if (!activeRuns.size) return;
        const focusedIdx = focusedMemberIndex();
        const focusedRunIds = focusedIdx >= 0
            ? [...activeRuns.entries()].filter(([, run]) => run.index === focusedIdx).map(([id]) => id)
            : [];
        const targetIds = focusedRunIds.length > 0 ? focusedRunIds : [...activeRuns.keys()];
        cancelCliBtn.disabled = true;
        try {
            await Promise.all(targetIds.map(runId => request('cliCancel', { runId })));
        } finally {
            cancelCliBtn.disabled = false;
            syncRunningIndicators();
        }
    };
    document.addEventListener('click', event => {
        if (event.target?.closest?.('.node, #openChat, #orbitMode, #closePanel')) {
            setTimeout(() => {
                if (activeRuns.size) syncRunningIndicators();
                syncSessionControls();
            }, 0);
        }
    });

    function activeProject() {
        return workspace.projects.find(project => project.id === activeId) ?? store.defaultProject;
    }

    function normalizeFolderPath(folder) {
        return String(folder ?? '').trim().replace(/[\\/]+$/u, '').replace(/\\/gu, '/').toLowerCase();
    }

    function effectiveProjectFolder(project) {
        if (!project?.folder) return '';
        return window.tetraGit?.resolveFolder?.(project) || project.folder;
    }

    function syncWorkingDirectoryBadge(project, branchName = null, changedCount = null) {
        const gitBtn = byId('desktopGit');
        if (!gitBtn) return;
        const primary = project?.folder ?? '';
        const active = effectiveProjectFolder(project);
        const isWorktree = Boolean(primary && active && normalizeFolderPath(primary) !== normalizeFolderPath(active));
        gitBtn.classList.toggle('is-worktree', isWorktree);
        const labelEl = gitBtn.querySelector('.git-btn-label');
        const dotEl = gitBtn.querySelector('.git-dirty-dot');
        const nextLabel = isWorktree
            ? `Git · ${active.split(/[\\/]/u).filter(Boolean).at(-1) || 'Worktree'}`
            : 'Git';
        if (labelEl) labelEl.textContent = nextLabel;
        else gitBtn.textContent = nextLabel;
        if (dotEl && changedCount !== null) {
            dotEl.hidden = changedCount <= 0;
            gitBtn.classList.toggle('is-dirty', changedCount > 0);
        } else if (dotEl && !primary) {
            dotEl.hidden = true;
            gitBtn.classList.remove('is-dirty');
        }
        const dirtyTip = typeof changedCount === 'number' && changedCount > 0 ? ` · ${changedCount} 处未提交改动` : '';
        if (isWorktree) {
            gitBtn.title = `当前生效隔离 Worktree：${active}${branchName ? ` (${branchName})` : ''}${dirtyTip}`;
        } else {
            gitBtn.title = primary ? `当前工作目录：${primary}${branchName ? ` (${branchName})` : ''}${dirtyTip}` : '打开 Git 与 Worktree';
        }
    }

    function renderWorkspace() {
        const project = activeProject();
        byId('activeProjectName').textContent = project.name;
        byId('workspacePicker').title = project.name;
        projectSelect.replaceChildren(...workspace.projects.map(item => {
            const option = make('option', '', item.name);
            option.value = item.id;
            return option;
        }));
        projectSelect.value = project.id;
        const isDefaultProject = project.id === store.defaultProject.id;
        if (deleteProjectBtn) deleteProjectBtn.hidden = isDefaultProject;
        byId('projectFolderPath').textContent = project.folder || '尚未关联文件夹';
        byId('chooseProjectFolder').textContent = project.folder ? '更改文件夹' : '关联文件夹';
        byId('openProjectFolder').hidden = !project.folder;
        syncWorkingDirectoryBadge(project);
        syncSessionControls();
        renderRecords();
        document.dispatchEvent(new CustomEvent('tetra-project-view', { detail: project }));
    }

    async function switchProject(id, change = () => {}) {
        if(window.tetraQueue?.busy) {
            projectSelect.value=activeId;
            announce('请先暂停开发队列，再切换项目。');
            return;
        }
        workspace = await store.update(state => {
            change(state);
            state.activeId = id;
        });
        projectDrafts.set(activeId, editor.value);
        activeId = id;
        editor.value = projectDrafts.get(id) ?? '';
        if (recordSearch) recordSearch.value = '';
        if (recordAgentFilter) recordAgentFilter.value = '';
        renderWorkspace();
        projectStatus('');
    }

    function projectStatus(message) {
        byId('projectStatus').textContent = message;
    }

    function announce(message) {
        toast.textContent = message;
        toast.hidden = false;
        clearTimeout(toastTimer);
        toastTimer = setTimeout(() => { toast.hidden = true; }, 7900);
    }

    function flashTransfer(from, to) {
        document.dispatchEvent(new CustomEvent('tetra-orbit-flow', { detail: { from, to } }));
    }

    function request(type, extras = {}) {
        if(window.tetraQueue?.busy && ((type==='cliRun' && !activeRuns.get(extras.runId)?.developmentTaskId) ||
            type==='arenaRunTests' || type==='cliPing'))
            return Promise.resolve({ok:false,status:'开发队列执行中，请先暂停队列。'});
        if ((type==='cliRun'||type==='cliPing') && window.tetraCosts?.warn(extras.agent) &&
            !confirm('近七日估算已达到预算。仍要调用此成员吗？')) {
            return Promise.resolve({ok:false,cancelled:true,status:'已取消超预算调用。'});
        }
        if (!bridge) return Promise.resolve({ ok: false, status: '请打开 TETRA 桌面程序。' });
        const requestId = crypto.randomUUID();
        return new Promise(resolve => {
            const cliRunTimeoutMs = (Math.max(30, Number(appSettings.cliTimeoutSeconds) || 180) + 30) * 1000;
            const timeout = type === 'cliRun' ? cliRunTimeoutMs
                : type === 'arenaRunTests' || type === 'testRun' ? 330_000
                : type === 'testPrepare' ? 60_000
                : type === 'cliPing' ? 65_000
                : type === 'agentUsage' ? 28_000
                : type.startsWith('git') ? 120_000
                : 9000;
            const noTimeout = type === 'checkUpdates' || type === 'downloadUpdate' || type === 'pickMedia' || type === 'chooseProjectFolder' || type === 'chooseWorktreeParent'
                || type === 'exportWorkspace' || type === 'importWorkspace';
            const timer = noTimeout ? undefined : setTimeout(() => {
                waiting.delete(requestId);
                resolve({ ok: false, status: '桌面操作等待超时，请检查对应客户端。' });
            }, timeout);
            waiting.set(requestId, value => { clearTimeout(timer); resolve(value); });
            bridge.postMessage({ ...extras, type, request: requestId });
        });
    }

    const dirtyStreamRuns = new Set();
    let streamFlushTimer = 0;
    function flushStreamPatches() {
        streamFlushTimer = 0;
        if (!dirtyStreamRuns.size) return;
        const entries = [];
        for (const runId of dirtyStreamRuns) {
            if (!liveStreams.has(runId)) continue;
            entries.push({ runId, text: liveStreams.get(runId) || '正在运行本机 CLI…' });
        }
        dirtyStreamRuns.clear();
        if (entries.length) {
            document.dispatchEvent(new CustomEvent('tetra-stream-patch', { detail: { entries } }));
        }
    }

    bridge?.addEventListener('message', ({ data }) => {
        if (data?.event === 'renderState') {
            document.dispatchEvent(new CustomEvent('tetra-render-state', { detail: data }));
            return;
        }
        if (data?.event === 'windowActivated') document.dispatchEvent(new Event('tetra-window-activated'));
        if (data?.event === 'openConnections') {
            showConnections();
            return;
        }
        if (data?.event === 'cliStream' && data.runId && typeof data.chunk === 'string') {
            const current = liveStreams.get(data.runId) ?? '';
            liveStreams.set(data.runId, (current + data.chunk).slice(-120000));
            dirtyStreamRuns.add(data.runId);
            if (!streamFlushTimer) streamFlushTimer = setTimeout(flushStreamPatches, 80);
            return;
        }
        const pending = waiting.get(data?.request);
        if (pending) {
            waiting.delete(data.request);
            pending(data.result);
        }
    });
    // 星体用量浮卡逻辑已拆分至 usage.js

    document.addEventListener('tetra-launch-dot-app', async () => {
        flashTransfer(1, 1);
        const res = await request('open', { agent: 'dot' });
        if (res.status) announce(res.status);
    });

    document.addEventListener('tetra-checkout-changed', ({ detail }) => {
        const project = activeProject();
        if (!detail || detail.projectId !== project.id) return;
        syncWorkingDirectoryBadge(project, detail.branch ?? null, typeof detail.changedCount === 'number' ? detail.changedCount : null);
    });

    window.TetraMessageSource = projectHistory;
    window.tetraDesktop = {
        request, openProjects: showProjects, projectHistory, switchProject, refreshConnections,
        members: ids.map((id,i)=>({id,name:names[i]})),
        async runQueued(id) {
            const item = activeProject().taskQueue?.find(t=>t.id===id);
            if (!item || !ids.includes(item.agent) || executionMode.value !== 'cli') return false;
            return dispatchCliDirect([ids.indexOf(item.agent)], item.task, null, id);
        },
        runningTasks: () => new Map([...activeRuns].map(([id,meta])=>[id,{...meta,output:liveStreams.get(id)}])),
        renderRecords, flashTransfer, announce, savePreferences,
        async updateWorkspace(change,durable=false) {
            workspace = await store.update(change,durable);
            return workspace;
        },
        getExecutionMode: () => executionMode.value,
        getPermissionMode: () => cliPermission.value,
        getIncludeContext: () => includeContext.checked,
        hasCustomPortrait: agentId => customPortraitFlags.has(agentId),
        setCustomPortrait(agentId, dataUrl) {
            const idx = ids.indexOf(agentId);
            if (idx < 0 || !Array.isArray(window.TetraPortraits)) return;
            if (dataUrl) {
                window.TetraPortraits[idx] = dataUrl;
                customPortraitFlags.add(agentId);
            } else if (defaultPortraits[idx]) {
                window.TetraPortraits[idx] = defaultPortraits[idx];
                customPortraitFlags.delete(agentId);
            }
            document.dispatchEvent(new CustomEvent('tetra-portraits-changed', {
                detail: { customIds: [...customPortraitFlags] }
            }));
        },
        registerExternalRun(runId, meta) {
            activeRuns.set(runId, meta);
            liveStreams.set(runId, '');
            syncRunningIndicators();
        },
        unregisterExternalRun(runId) {
            activeRuns.delete(runId);
            liveStreams.delete(runId);
            dirtyStreamRuns.delete(runId);
            syncRunningIndicators();
            renderRecords();
        },
        get workspace() { return workspace; },
        get settings() { return appSettings; },
        get latest() { return connectionData; },
        get project() { return activeProject(); },
        get workingFolder() { return effectiveProjectFolder(activeProject()); }
    };

    function make(tag, className, content) {
        const element = document.createElement(tag);
        if (className) element.className = className;
        if (content !== undefined) element.textContent = content;
        return element;
    }

    function suggestCliTroubleshoot(agentId, text, cliFound = true) {
        const lower = String(text ?? '').toLowerCase();
        const defaultCmds = {
            gemini: { label: '复制登录命令', cmd: 'agy login' },
            codex: { label: '复制登录命令', cmd: 'codex login' },
            dsh: { label: '复制检查命令', cmd: 'dsh --help' },
            claude: { label: '复制登录命令', cmd: 'claude' }
        };
        if (!cliFound) {
            const check = {
                gemini: 'where agy',
                codex: 'where codex',
                dsh: 'where dsh',
                claude: 'where claude'
            }[agentId] || 'where ' + agentId;
            return { label: '复制路径排查', cmd: check };
        }
        if (/登录|auth|token|unauthorized|401|403|quota|limit|配额/iu.test(lower)) {
            return defaultCmds[agentId] || { label: '复制排查命令', cmd: agentId + ' --version' };
        }
        if (/模型|model|profile|404|not found/iu.test(lower)) {
            if (agentId === 'dsh') return { label: '复制配置检查', cmd: 'dsh profile list' };
            return { label: '复制版本检查', cmd: (agentId === 'gemini' ? 'agy' : agentId) + ' --version' };
        }
        return defaultCmds[agentId] || { label: '复制诊断命令', cmd: agentId + ' --version' };
    }

    function applyPingBadge(badge, state, text, agentId = '', cliFound = true) {
        if (!badge) return;
        badge.replaceChildren();
        badge.hidden = !text;
        badge.dataset.state = state || '';
        if (!text) return;
        badge.append(make('span', 'ping-badge-text', text));
        if (state === 'fail' && agentId) {
            const tip = suggestCliTroubleshoot(agentId, text, cliFound);
            const copyBtn = make('button', 'desk-button ping-fix-btn', `${tip.label}：${tip.cmd}`);
            copyBtn.type = 'button';
            copyBtn.title = `复制排障命令到剪贴板：${tip.cmd}`;
            copyBtn.addEventListener('click', async () => {
                const res = await request('copyText', { text: tip.cmd });
                if (res.ok) {
                    copyBtn.textContent = `✓ 已复制：${tip.cmd}`;
                    announce(`已复制排障命令「${tip.cmd}」，可粘贴到终端执行。`);
                }
            });
            badge.append(copyBtn);
        }
    }

    function readDraftModels() {
        const models = {};
        for (const input of modal.querySelectorAll('.connection-model-input[data-agent]')) {
            if (input.disabled) continue;
            const value = input.value.trim();
            if (value) models[input.dataset.agent] = value;
        }
        return models;
    }

    async function pingSingleCli(agentId, button, badge) {
        const modelInput = modal.querySelector(`.connection-model-input[data-agent="${agentId}"]`);
        const model = modelInput && !modelInput.disabled ? modelInput.value.trim() : '';
        if (button) button.disabled = true;
        applyPingBadge(badge, 'testing', '正在探活，请稍候…');
        try {
            const res = await request('cliPing', { agent: agentId, model });
            if (modelInput && modelInput.value.trim() !== model) return res;
            const sec = ((res.durationMs ?? 0) / 1000).toFixed(1);
            const checkedAt = new Date().toLocaleTimeString();
            if (res.ok) {
                const msg = `✓ ${checkedAt} · ${res.status} (${sec}s)${res.detail ? ' · ' + res.detail : ''}`;
                pingResults.set(agentId, { state: 'ok', text: msg });
                applyPingBadge(badge, 'ok', msg, agentId, true);
            } else {
                const msg = `✕ ${checkedAt} · ${res.status || '连通失败'}${res.detail ? ' · ' + res.detail : ''}`;
                pingResults.set(agentId, { state: 'fail', text: msg });
                applyPingBadge(badge, 'fail', msg, agentId, true);
            }
            return res;
        } finally {
            if (button) button.disabled = false;
        }
    }

    function renderConnections(rows, cliRows = []) {
        const list = byId('connectionList');
        list.replaceChildren();
        const cliById = new Map(cliRows.map(item => [item.id, item]));
        if (cliTimeoutInput) cliTimeoutInput.value = String(appSettings.cliTimeoutSeconds ?? 180);
        for (const item of rows) {
            const index = ids.indexOf(item.id);
            const cliInfo = cliById.get(item.id);
            const card = make('div', 'connection-card');
            card.dataset.agent = item.id;
            const top = make('div', 'connection-top');
            const portrait = make('img');
            portrait.src = icons[index];
            portrait.alt = '';
            const detail = make('div', 'connection-detail');
            const name = make('strong', '', item.name);
            name.style.color = colors[index];
            const cliHint = cliInfo
                ? (cliInfo.found ? `CLI 已安装 (${cliInfo.cliName})` : `CLI 未安装 (${cliInfo.cliName})`)
                : '';
            const appHint = item.found ? (item.mode === 'draft' ? '已检测到草稿入口' : '桌面剪贴板交接') : '未检测到桌面 App';
            detail.append(name, make('span', '', item.appName),
                make('small', '', cliHint ? `${cliHint} · ${appHint}` : appHint));

            const capability = make('small', 'route-capabilities',
                (item.found ? '桌面 · 手动发送及回执' : '桌面 · 未检测到') + '  /  ' +
                (cliInfo?.found ? 'CLI · 自动执行与回传，需测连通' : 'CLI · 未检测到'));
            detail.append(capability);
            const actions = make('div', 'connection-actions');
            const badge = make('div', 'ping-badge');
            badge.dataset.pingAgent = item.id;
            const cachedPing = pingResults.get(item.id);
            if (cachedPing) {
                applyPingBadge(badge, cachedPing.state, cachedPing.text, item.id, Boolean(cliInfo?.found));
            } else if (cliInfo && !cliInfo.found) {
                applyPingBadge(badge, 'fail', `未在 PATH 中找到 ${cliInfo.cliName}，请先安装或检查环境变量。`, item.id, false);
            } else {
                applyPingBadge(badge, '', '');
            }

            const pingBtn = make('button', 'desk-button ping-cli-btn', '测连通');
            pingBtn.type = 'button';
            pingBtn.dataset.agent = item.id;
            pingBtn.disabled = !cliInfo?.found;
            pingBtn.addEventListener('click', () => void pingSingleCli(item.id, pingBtn, badge));

            const open = make('button', 'desk-button', '打开');
            open.type = 'button';
            open.disabled = !item.found;
            open.addEventListener('click', async () => {
                const response = await request('open', { agent: item.id });
                capability.textContent = response.ok ? '已请求启动，请在客户端确认窗口。尚未发送任务。' : response.status;
                announce(response.status);
            });
            const only = make('input','desktop-only');
            only.type = 'checkbox';
            only.checked = connectionData?.desktopOnly?.includes(item.id) || false;
            const toggle = make('label','desk-button','仅桌面');
            toggle.prepend(only);
            if (only.checked) {
                pingBtn.disabled = true;
                capability.textContent = '仅桌面 · CLI 执行和探测均已关闭';
            }
            only.onchange = async () => {
                only.disabled = true;
                const result = await request('setDesktopOnly',{agent:item.id,enabled:only.checked});
                if (!result.ok) announce('无法保存连接方式');
                pingResults.delete(item.id);
                await refreshConnections();
            };
            actions.append(toggle, pingBtn, open);
            top.append(portrait, detail, actions);

            const modelRow = make('div', 'connection-model-row');
            const modelId = `modelInput-${item.id}`;
            const modelLabel = make('label', '', '模型');
            modelLabel.htmlFor = modelId;
            const modelInput = make('input', 'desk-field connection-model-input');
            modelInput.id = modelId;
            modelInput.dataset.agent = item.id;
            modelInput.maxLength = 80;
            if (cliInfo && cliInfo.supportsModelOverride === false) {
                modelInput.disabled = true;
                modelInput.placeholder = '由 DSH profile 配置管理';
            } else {
                modelInput.placeholder = '默认模型（留空沿用 CLI 配置）';
                modelInput.value = appSettings.agentModels?.[item.id] ?? '';
            }
            modelInput.addEventListener('input', () => {
                pingResults.delete(item.id);
                applyPingBadge(badge, '', '');
            });
            modelRow.append(modelLabel, modelInput);

            card.append(top, modelRow, badge);
            list.append(card);
        }
    }

    function projectHistory(agent) {
        return workspace.handoffs.toReversed().flatMap(item => {
            if (item.projectId !== activeId) return [];
            if (agent === 'dot') {
                if (item.agent !== 'dot') return [];
                const task = { from: null, to: 'Dot', toAgent: 'dot', text: item.task };
                if (item.receipt) {
                    return [task, { from: 'dot', task: item.task, text: item.receipt, itemId: item.id }];
                }
                return [task];
            }
            const index = ids.indexOf(item.agent);
            if (index < 0 || (agent !== null && index !== agent)) return [];
            const task = { from: null, to: names[index], toAgent: index, text: item.task };
            const isFailed = item.cliState === 'failed' || item.cliState === 'timeout' || item.cliState === 'cancelled';
            if (isFailed) {
                const statusText = item.error || (item.cliState === 'timeout' ? 'CLI 执行超时。' : item.cliState === 'cancelled' ? '已手动中止任务。' : 'CLI 执行失败。');
                return [task, {
                    from: index,
                    task: item.task,
                    text: item.receipt || statusText,
                    error: item.receipt ? statusText : undefined,
                    failed: true,
                    cliState: item.cliState,
                    durationMs: item.durationMs,
                    worktreePath: item.worktreePath,
                    worktreeBranch: item.worktreeBranch,
                    itemId: item.id
                }];
            }
            if (item.receipt) {
                return [task, {
                    from: index,
                    task: item.task,
                    text: item.receipt,
                    cliState: item.cliState,
                    durationMs: item.durationMs,
                    worktreePath: item.worktreePath,
                    worktreeBranch: item.worktreeBranch,
                    itemId: item.id
                }];
            }
            if (item.runId && liveStreams.has(item.runId)) {
                const live = liveStreams.get(item.runId) || `正在通过本机 CLI 执行（${cliPermission.value === 'write' ? '工作区写入' : '只读分析'}）…`;
                return [task, { from: index, task: item.task, text: live, streaming: true, runId: item.runId, worktreeBranch: item.worktreeBranch }];
            }
            return [task];
        });
    }

    // 一键打开对应竞技 Worktree 的 Git Diff 视图
    window.TetraOnOpenWorktree = path => {
        if (path && window.tetraGit?.openWorktree) window.tetraGit.openWorktree(path);
    };

    // 一键重试失败/超时/中止的 CLI 任务（不覆盖输入框草稿）
    window.TetraOnRetry = item => {
        if (!item || typeof item.from !== 'number' || !item.task) return;
        void dispatchCliDirect([item.from], item.task);
    };

    // 接力流水线：将某位成员的回复整理装填给下一棒（由用户确认或微调后再派发）
    window.TetraOnRelay = (item, nextIndex) => {
        const fromName = names[item.from] ?? '成员';
        const nextName = names[nextIndex] ?? names[0];
        const nextRole = roles[nextIndex] ?? '协作推进';
        const prevTask = trimExcerpt(item.task || '（见下方回执）', 260);
        const prevReply = trimExcerpt(item.text || '', 1000);
        const draft = `@${nextName} 基于${fromName}的回复继续推进（${nextRole}）：\n\n[上一步任务]\n${prevTask}\n\n[${fromName}回执]\n${prevReply}\n\n请接力处理并给出结论：`;
        editor.value = draft;
        editor.focus();
        editor.setSelectionRange(draft.length, draft.length);
        announce(`已将${fromName}的回复装填为给${nextName}的接力任务，确认或补充后发送即可。`);
    };

    // 在 @ 接收人菜单中增加「全员会诊」快捷入口
    const agentsMenu = byId('agentsMenu');
    if (agentsMenu) {
        const allBtn = make('button', '', '✦ 全员会诊（4 位并行）');
        allBtn.type = 'button';
        allBtn.addEventListener('click', () => {
            const stripped = editor.value.replace(/^@(?:全员|all|三体)\s*/iu, '');
            editor.value = '@全员 ' + stripped;
            agentsMenu.hidden = true;
            byId('mention')?.setAttribute('aria-expanded', 'false');
            editor.focus();
        });
        agentsMenu.append(allBtn);
    }

    function appendRecordExtraActions(actions, item, index) {
        if (item.worktreePath) {
            const diffBtn = make('button', 'desk-button record-diff', '查看代码 Diff');
            diffBtn.type = 'button';
            diffBtn.title = `切换到隔离分支 ${item.worktreeBranch || ''} 查看改动`;
            diffBtn.addEventListener('click', () => window.tetraGit?.openWorktree?.(item.worktreePath));
            const cleanBtn = make('button', 'desk-button record-clean-wt', '移除 Worktree');
            cleanBtn.type = 'button';
            cleanBtn.addEventListener('click', async () => {
                if (!confirm(`确定移除隔离 Worktree 吗？\n${item.worktreePath}\n（若内有未提交改动会被安全阻止）`)) return;
                cleanBtn.disabled = true;
                try {
                    const res = await request('gitRemoveWorktree', {
                        folder: activeProject().folder,
                        checkout: item.worktreePath
                    });
                    projectStatus(res.status || (res.ok ? '已移除隔离 Worktree。' : '移除失败。'));
                    if (res.ok) {
                        workspace = await store.update(state => {
                            const entry = state.handoffs.find(r => r.id === item.id);
                            if (entry) { delete entry.worktreePath; }
                        });
                        renderRecords();
                    }
                } finally {
                    cleanBtn.disabled = false;
                }
            });
            actions.append(diffBtn, cleanBtn);
        }
        const resend = make('button', 'desk-button record-resend', '重发到输入框');
        resend.type = 'button';
        resend.addEventListener('click', () => {
            if (item.agent === 'dot') {
                if (projects.open) projects.close();
                document.dispatchEvent(new Event('tetra-open-dot'));
                editor.value = item.task;
                editor.focus();
                editor.setSelectionRange(item.task.length, item.task.length);
                announce('已将给 Dot 的任务装填回输入框，确认后发送即可交接到本机 ChatGPT 桌面端。');
                return;
            }
            const targetName = names[index] ?? names[0];
            const draft = `@${targetName} ${item.task}`;
            editor.value = draft;
            if (projects.open) projects.close();
            editor.focus();
            editor.setSelectionRange(draft.length, draft.length);
            announce(`已将给${targetName}的任务装填回输入框，确认或微调后即可发送。`);
        });
        const del = make('button', 'desk-button desk-danger record-delete', '删除');
        del.type = 'button';
        del.addEventListener('click', async () => {
            if (!confirm('确定删除这条交接记录吗？此操作无法撤销。')) return;
            try {
                workspace = await store.update(state => {
                    state.handoffs = state.handoffs.filter(record => record.id !== item.id);
                });
                receiptDrafts.delete(item.id);
                renderRecords();
                projectStatus('已删除交接记录。');
            } catch {
                projectStatus('暂时未能删除交接记录，请重试。');
            }
        });
        actions.append(resend, del);
    }

    function renderRecords() {
        document.dispatchEvent(new Event('tetra-handoffs-changed'));
        drawer.replaceChildren();
        const allHandoffs = workspace.handoffs.filter(item => item.projectId === activeId);
        const query = (recordSearch?.value ?? '').trim().toLowerCase();
        const agentFilter = recordAgentFilter?.value ?? '';
        const handoffs = allHandoffs.filter(item => {
            if (agentFilter && item.agent !== agentFilter) return false;
            if (!query) return true;
            return (item.task ?? '').toLowerCase().includes(query)
                || (item.receipt ?? '').toLowerCase().includes(query);
        });
        if (recordsCount) {
            if (!allHandoffs.length) recordsCount.textContent = '';
            else if (query || agentFilter) recordsCount.textContent = `匹配 ${handoffs.length} / ${allHandoffs.length} 条`;
            else recordsCount.textContent = `共 ${allHandoffs.length} 条`;
        }
        if (!allHandoffs.length) {
            drawer.append(make('p', 'desk-empty', '当前项目还没有交接记录。回到星盘输入任务即可开始。'));
            return;
        }
        if (!handoffs.length) {
            const row = make('div', 'desk-empty-row');
            const clearBtn = make('button', 'desk-button', '清空筛选');
            clearBtn.type = 'button';
            clearBtn.addEventListener('click', () => {
                if (recordSearch) recordSearch.value = '';
                if (recordAgentFilter) recordAgentFilter.value = '';
                renderRecords();
            });
            row.append(make('p', 'desk-empty', '没有匹配的交接记录。'), clearBtn);
            drawer.append(row);
            return;
        }
        for (const item of handoffs) {
            const index = ids.indexOf(item.agent);
            const card = make('article', 'desk-record');
            const heading = make('div', 'record-heading');
            const cliFailedState = item.cliState === 'failed' || item.cliState === 'timeout' || item.cliState === 'cancelled'
                ? item.cliState : null;
            const stateLabel = item.testResult ? (item.testResult.ok ? '验收通过' : '验收未通过')
                : item.testPending ? '待验收'
                : item.reviewResult ? (item.reviewResult.verdict === 'pass' ? '审查通过'
                    : item.reviewResult.verdict === 'rework' ? '审查退回' : '审查未确认')
                : cliFailedState === 'failed' ? '执行失败'
                : cliFailedState === 'timeout' ? '执行超时'
                : cliFailedState === 'cancelled' ? '已中止'
                : item.receipt ? '已录入回执'
                : item.sentAt ? '已发送 · 待回执'
                : '待在客户端发送';
            const status = make('span', 'record-state', stateLabel);
            status.dataset.state = item.testResult?.ok === false || (item.reviewResult && item.reviewResult.verdict !== 'pass')
                ? 'failed' : item.testPending ? 'pending'
                : cliFailedState ?? (item.receipt ? 'received' : item.sentAt ? 'sent' : 'pending');
            const method = item.mode === 'draft' ? '已交接草稿' : '已复制任务';
            const timeText = new Date(item.at).toLocaleString('zh-CN', { month:'2-digit', day:'2-digit', hour:'2-digit', minute:'2-digit' })
                + (typeof item.durationMs === 'number' && item.durationMs > 0 ? ` · ${(item.durationMs / 1000).toFixed(1)}s` : '');
            heading.append(make('strong', '', item.agent === 'dot' ? 'Dot (ChatGPT)' : (names[index] ?? item.agent)), make('time', '', timeText));
            if (item.worktreeBranch) heading.append(make('span', 'record-branch', item.worktreeBranch));
            heading.append(status);
            card.append(heading, make('p', '', item.task));
            if (item.testResult && window.TetraChecks) card.append(window.TetraChecks.renderResult(item.testResult));
            if (item.receipt) {
                card.append(make('blockquote', '', item.receipt));
                if (cliFailedState && item.error) card.append(make('div', 'record-error', item.error));
                const actions = make('div', 'record-actions');
                if (window.TetraMarkdown?.copy) {
                    const copyReceipt = make('button', 'desk-button', '复制回执');
                    copyReceipt.type = 'button';
                    copyReceipt.addEventListener('click', () => {
                        void window.TetraMarkdown.copy(item.receipt, copyReceipt, '复制回执');
                    });
                    actions.append(copyReceipt);
                }
                if (cliFailedState) {
                    const retryBtn = make('button', 'desk-button record-retry', '↻ 重试');
                    retryBtn.type = 'button';
                    retryBtn.addEventListener('click', () => {
                        if (projects.open) projects.close();
                        void dispatchCliDirect([index], item.task);
                    });
                    actions.append(retryBtn);
                }
                appendRecordExtraActions(actions, item, index);
                card.append(actions);
            } else if (cliFailedState) {
                if (item.error) card.append(make('div', 'record-error', item.error));
                const actions = make('div', 'record-actions');
                const retryBtn = make('button', 'desk-button record-retry', '↻ 重试');
                retryBtn.type = 'button';
                retryBtn.addEventListener('click', () => {
                    if (projects.open) projects.close();
                    void dispatchCliDirect([index], item.task);
                });
                actions.append(retryBtn);
                appendRecordExtraActions(actions, item, index);
                card.append(actions);
            } else {
                const actions = make('div', 'record-actions');
                const button = make('button', 'desk-button', receiptDrafts.has(item.id) ? '继续录入回执' : '录入回执');
                button.type = 'button';
                button.addEventListener('click', () => {
                    const input = make('textarea', 'receipt-input');
                    input.rows = 3;
                    input.maxLength = 4000;
                    input.placeholder = '粘贴从桌面客户端复制的回复';
                    input.setAttribute('aria-label', '回执内容');
                    input.value = receiptDrafts.get(item.id) ?? '';
                    input.addEventListener('input', () => receiptDrafts.set(item.id, input.value));
                    const save = make('button', 'desk-button', '保存回执');
                    save.type = 'button';
                    save.addEventListener('click', async () => {
                        const value = input.value.trim();
                        if (!value) { input.focus(); return; }
                        try {
                            workspace = await store.update(state => {
                                const entry = state.handoffs.find(record => record.id === item.id);
                                if (entry.receipt && entry.receipt !== value) throw new Error('Receipt already exists');
                                entry.receipt = value;
                            });
                            receiptDrafts.delete(item.id);
                            renderRecords();
                            flashTransfer(index, 0);
                            projectStatus('回执已保存在本机。');
                        } catch { projectStatus('回执暂时未能保存，请保留原文重试。'); }
                    });
                    actions.before(input);
                    button.replaceWith(save);
                    input.focus();
                });
                actions.append(button);
                if (!item.sentAt) {
                    const sent = make('button', 'desk-button mark-sent', '标记已发送');
                    sent.type = 'button';
                    sent.title = method + '。在桌面 App 发送后点此更新状态。';
                    sent.addEventListener('click', async () => {
                        try {
                            workspace = await store.update(state => {
                                const entry = state.handoffs.find(record => record.id === item.id);
                                entry.sentAt ??= Date.now();
                            });
                            renderRecords();
                            projectStatus('已标记发送，可以在收到回复后录入回执。');
                        } catch { projectStatus('暂时未能更新任务状态，请重试。'); }
                    });
                    actions.append(sent);
                }
                appendRecordExtraActions(actions, item, index);
                card.append(actions);
            }
            drawer.append(card);
        }
    }

    async function refreshConnections() {
        const result = await request('connections');
        connectionData = result;
        if (result.settings || result.customPortraits) {
            applyLoadedSettings(result.settings, result.customPortraits ?? null);
        }
        if (result.ok) renderConnections(result.connections, result.cliProviders ?? []);
        else byId('connectionList').replaceChildren(make('p', 'desk-empty', result.status));
        return result;
    }

    function showConnections() {
        if (!modal.open) modal.showModal();
        if (!connectionData?.ok) void refreshConnections();
    }

    function showProjects() {
        if (!projects.open) projects.showModal();
        document.dispatchEvent(new CustomEvent('tetra-project-view', { detail: activeProject() }));
        projectSelect.focus();
    }

    // 解析开头的一个或多个 @成员（支持 @大白龙 @大小姐、@全员、@三体）
    function parseTargets(value) {
        const tokenMap = [
            ['哈基米', [0]], ['gemini', [0]],
            ['大白龙', [1]], ['codex', [1]],
            ['大肥鱼', [2]], ['dsh', [2]],
            ['大小姐', [3]], ['claude', [3]],
            ['全员', [0, 1, 2, 3]], ['all', [0, 1, 2, 3]],
            ['三体', [1, 2, 3]]
        ];
        let rest = value.trim();
        const picked = [];
        let matchedAny = false;
        while (rest.startsWith('@')) {
            const m = /^@([^\s@]+)/u.exec(rest);
            if (!m) break;
            const raw = m[1];
            const lower = raw.toLowerCase();
            let hit = tokenMap.find(([k]) => lower === k);
            let consumedLen = m[0].length;
            if (!hit) {
                hit = tokenMap.find(([k]) => lower.startsWith(k) && /[\u4e00-\u9fa5]/u.test(k));
                if (hit) consumedLen = 1 + hit[0].length;
            }
            if (!hit) break;
            matchedAny = true;
            for (const idx of hit[1]) {
                if (!picked.includes(idx)) picked.push(idx);
            }
            rest = rest.slice(consumedLen).trimStart();
        }
        if (!matchedAny) {
            const button = document.querySelector('.node[aria-pressed="true"]');
            picked.push(button ? Number(button.dataset.member) : 0);
        }
        return { targets: picked, draft: rest.trim() };
    }

    function trimExcerpt(text, maxLen) {
        const clean = String(text ?? '').trim();
        if (clean.length <= maxLen) return clean;
        const head = Math.floor(maxLen * 0.65);
        const tail = maxLen - head - 8;
        return clean.slice(0, head) + '\n…[省略]…\n' + clean.slice(-tail);
    }

    // 整理当前项目该成员最近最多 4 轮已完成问答，用于 CLI 多轮追问延续（自动排除失败/超时/中止记录）
    function buildConversationHistory(projectId, agentId, agentName) {
        const recent = workspace.handoffs
            .filter(item => item.projectId === projectId && item.agent === agentId && item.receipt
                && !item.testPending && item.testResult?.ok !== false
                && (!item.reviewResult || item.reviewResult.verdict === 'pass')
                && item.cliState !== 'failed' && item.cliState !== 'timeout' && item.cliState !== 'cancelled')
            .slice(0, 4)
            .reverse();
        if (!recent.length) return '';
        const parts = [];
        let budget = 1800;
        for (const item of recent) {
            const turn = `用户: ${trimExcerpt(item.task, 220)}\n${agentName}: ${trimExcerpt(item.receipt, 360)}`;
            if (turn.length > budget && parts.length > 0) break;
            parts.push(turn);
            budget -= turn.length;
        }
        return parts.length ? `[近期对话历史（仅作延续参考）]\n${parts.join('\n---\n')}` : '';
    }

    async function dispatchCliDirect(targets, draft, originalEditorText = null, queuedId = null) {
        if(window.tetraQueue?.busy) {
            announce('开发队列正在执行，请在队列暂停后再派单。');
            return false;
        }
        const project = activeProject();
        const projectId = project.id;
        const blocked = targets.filter(i=>connectionData?.desktopOnly?.includes(ids[i]));
        if (blocked.length) {
            announce(blocked.map(i=>names[i]).join('、')+'仅使用桌面模式，请分开交接。');
            return false;
        }
        const busyAgents = new Set([...activeRuns.values()].map(run => run.index));
        const freeTargets = targets.filter(index => !busyAgents.has(index));
        const skippedBusy = targets.filter(index => busyAgents.has(index));
        if (!freeTargets.length) {
            const who = skippedBusy.map(idx => names[idx]).join('、');
            announce(`${who}正在执行任务中，可先向其他空闲成员派单或点「中止」。`);
            return;
        }

        const workFolder = effectiveProjectFolder(project);
        let sharedContext = '';
        if (includeContext.checked && workFolder) {
            const ctxRes = await request('projectContext', { folder: workFolder });
            if (ctxRes.ok && ctxRes.context) sharedContext = ctxRes.context;
        }

        // 上下文异步拉取期间可能已有新任务占坑，再做一次兜底去重
        const busyNow = new Set([...activeRuns.values()].map(run => run.index));
        const runnableTargets = freeTargets.filter(index => !busyNow.has(index));
        if (!runnableTargets.length) {
            announce('所选成员已有任务正在执行。');
            return;
        }

        if (queuedId && (projectId !== activeId || executionMode.value !== 'cli' || workFolder !== effectiveProjectFolder(activeProject()))) return false;
        const permissionMode = cliPermission.value;
        if (permissionMode === 'write' && !workFolder) {
            announce('写入任务需要先关联项目文件夹。');
            return;
        }
        const useHistory = includeHistory.checked;
        const useArena = Boolean(arenaWorktrees?.checked && runnableTargets.length >= 2);
        const arenaSlots = new Map();
        let arenaId = '';
        if (useArena) {
            if (!project.folder) {
                announce('「隔离竞技」需要先为当前项目关联本地 Git 仓库文件夹。');
                return;
            }
            announce(`正在为 ${runnableTargets.length} 位成员创建独立隔离 Worktree…`);
            const arenaRes = await request('gitPrepareArena', {
                folder: project.folder,
                checkout: workFolder,
                agents: runnableTargets.map(index => ids[index])
            });
            if (!arenaRes.ok || !Array.isArray(arenaRes.slots)) {
                announce(arenaRes.status || '无法创建隔离竞技 Worktree，已取消派单。');
                return;
            }
            arenaId = arenaRes.arenaId || '';
            for (const slot of arenaRes.slots) arenaSlots.set(slot.agent, slot);
            if (arenaId && window.tetraArena?.registerArena) {
                try {
                    await window.tetraArena.registerArena({
                        arenaId,
                        projectId,
                        folder: project.folder,
                        task: draft,
                        baseBranch: arenaRes.baseBranch || '',
                        baseCommit: arenaRes.baseCommit || '',
                        slots: arenaRes.slots
                    });
                } catch { /* ignore */ }
            }
        }

        const jobs = runnableTargets.map(index => {
            const agent = ids[index];
            const slot = arenaSlots.get(agent);
            return {
                index,
                agent,
                runId: crypto.randomUUID(),
                itemId: crypto.randomUUID(),
                worktreePath: slot?.path || '',
                worktreeBranch: slot?.branch || '',
                arenaId
            };
        });
        for (const job of jobs) {
            activeRuns.set(job.runId, { index: job.index, agent: job.agent, projectId, itemId: job.itemId });
            liveStreams.set(job.runId, '');
            flashTransfer(0, job.index);
        }
        syncRunningIndicators();

        try {
            workspace = await store.update(state => {
                if (queuedId) {
                    const queue = state.projects.find(p=>p.id===projectId)?.taskQueue;
                    const pos = queue?.findIndex(t=>t.id===queuedId);
                    if (!(pos >= 0)) throw new Error('队列已变化');
                    queue.splice(pos,1);
                }
                for (const job of jobs.toReversed()) {
                    const rec = {
                        id: job.itemId, runId: job.runId, projectId, agent: job.agent,
                        task: draft, mode: 'cli', at: Date.now(), sentAt: Date.now()
                    };
                    if (job.worktreePath) rec.worktreePath = job.worktreePath;
                    if (job.worktreeBranch) rec.worktreeBranch = job.worktreeBranch;
                    if (job.arenaId) rec.arenaId = job.arenaId;
                    state.handoffs.unshift(rec);
                }
            });
            if (originalEditorText !== null) {
                if (activeId === projectId) {
                    if (editor.value.trim() === originalEditorText) editor.value = '';
                } else if (projectDrafts.get(projectId)?.trim() === originalEditorText) {
                    projectDrafts.delete(projectId);
                }
            }
            renderRecords();
            if (jobs.length > 1) byId('openChat').click();
            else if (byId('panel').hidden) byId('openChat').click();
        } catch {
            announce('交接记录保存失败，已中止派单。');
            for (const job of jobs) { activeRuns.delete(job.runId); liveStreams.delete(job.runId); }
            syncRunningIndicators();
            return;
        }

        const targetNames = jobs.map(j => names[j.index]).join('、');
        const skippedHint = skippedBusy.length
            ? `（已跳过忙碌中的${skippedBusy.map(i => names[i]).join('、')}）`
            : '';
        announce(jobs.length > 1
            ? `已并行派单给 ${jobs.length} 位成员（${targetNames}）…${skippedHint}`
            : `已通过本机 CLI 派单给${targetNames}…${skippedHint}`);

        // 后台独立执行，不锁死发送栏，允许随时给其他空闲成员继续派单
        void (async () => {
            const results = await Promise.all(jobs.map(async job => {
                const jobFolder = job.worktreePath || workFolder;
                // 隔离竞技模式下各自处于独立新分支，不混用旧会话 ID，避免上下文串台
                const useNativeSession = useHistory && !job.worktreePath;
                let existingSessionId = useNativeSession ? getProjectSession(projectId, job.agent) : '';
                let sessionCleared = false;
                try {
                    const blocks = [];
                    if (sharedContext) blocks.push(sharedContext);
                    // 若已有原生 CLI sessionId，直接走原生续聊（命中缓存、省 Token）；否则平滑回退近期摘要
                    if (useNativeSession && !existingSessionId && !project.freshSessions?.[job.agent]) {
                        const historyBlock = buildConversationHistory(projectId, job.agent, names[job.index]);
                        if (historyBlock) blocks.push(historyBlock);
                    }
                    const payloadText = blocks.length ? `${blocks.join('\n\n')}\n\n[当前任务]\n${draft}` : draft;
                    const res = await request('cliRun', {
                        runId: job.runId,
                        agent: job.agent,
                        prompt: payloadText,
                        permissionMode,
                        folder: jobFolder,
                        sessionId: existingSessionId || undefined,
                        enableSession: useNativeSession
                    });
                    if (res.ok && res.sessionId && useNativeSession) {
                        await setProjectSession(projectId, job.agent, res.sessionId);
                    } else if (!res.ok && existingSessionId && !res.cancelled && !res.timedOut &&
                        /(?:session|conversation|thread).{0,80}(?:not found|unknown|expired|does not exist)|unknown session/i.test(res.output || '')) {
                        // 原生会话可能过期或已被清理，自动清除坏 sessionId，点击重试即可平滑新开
                        await setProjectSession(projectId, job.agent, null);
                        sessionCleared = true;
                    }
                    const replyText = (res.output ?? '').trim();
                    const cliState = res.ok ? 'ok'
                        : res.cancelled ? 'cancelled'
                        : res.timedOut ? 'timeout'
                        : 'failed';
                    const durationMs = Math.max(0, Number(res.durationMs) || 0);
                    const errorText = res.ok
                        ? undefined
                        : (sessionCleared
                            ? `${res.status || '原生会话续聊失败'}（已自动重置会话，可点「重试」新开对话）`
                            : (res.status || (res.cancelled ? '已手动中止任务。' : res.timedOut ? 'CLI 执行超时。' : 'CLI 执行失败。')));
                    try {
                        workspace = await store.update(state => {
                            const entry = state.handoffs.find(record => record.id === job.itemId);
                            if (!entry) return;
                            entry.cliState = cliState;
                            if (durationMs > 0) entry.durationMs = durationMs;
                            if (typeof res.exitCode === 'number') entry.exitCode = res.exitCode;
                            if (replyText) entry.receipt = res.truncated ? replyText + '\n\n[输出已截断]' : replyText;
                            if (errorText) entry.error = errorText;
                            else delete entry.error;
                        });
                        if (res.ok) flashTransfer(job.index, 0);
                    } catch (error) {
                        const status = names[job.index] + '的回执保存失败，请检查工作区容量。';
                        showCapacity('', status);
                        return { ...res, ok: false, saveFailed: true, status };
                    }
                    if (job.arenaId && window.tetraArena?.recordSlotReply) {
                        try { await window.tetraArena.recordSlotReply(job.arenaId, job.agent, replyText, res.ok); } catch { /* ignore */ }
                    }
                    return res;
                } finally {
                    activeRuns.delete(job.runId);
                    liveStreams.delete(job.runId);
                    dirtyStreamRuns.delete(job.runId);
                    syncRunningIndicators();
                    renderRecords();
                }
            }));

            const failedSave = results.find(result => result.saveFailed);
            if (failedSave) {
                announce(failedSave.status);
            } else if (results.length === 1) {
                announce(results[0].status || (results[0].ok ? 'CLI 执行完成。' : 'CLI 执行未成功。'));
            } else {
                const okCount = results.filter(r => r.ok).length;
                announce(`并行会诊结束：${okCount}/${results.length} 位成员已完成回执。`);
            }
        })();
        return true;
    }

    async function handoff(event) {
        event.preventDefault();
        event.stopImmediatePropagation();
        const text = editor.value.trim();
        if (!text) return;
        const project = activeProject();
        const projectId = project.id;
        const isDotPanel = Boolean(byId('workspace')?.classList.contains('is-dot-chat'));

        if (isDotPanel) {
            if (appDispatching) return;
            appDispatching = true;
            const send = compose.querySelector('.send');
            send.disabled = true;
            try {
                const workFolder = effectiveProjectFolder(project);
                let sharedContext = '';
                if (includeContext.checked && workFolder) {
                    const ctxRes = await request('projectContext', { folder: workFolder });
                    if (ctxRes.ok && ctxRes.context) sharedContext = ctxRes.context;
                }
                const payloadText = sharedContext ? `${sharedContext}\n\n[当前任务]\n${text}` : text;
                const result = await request('open', { agent: 'dot', draft: payloadText });
                announce(result.status ?? '');
                if (result.ok) {
                    flashTransfer(1, 1);
                    const item = { id: crypto.randomUUID(), projectId, agent: 'dot', task: text, mode: result.mode || 'draft', at: Date.now() };
                    try {
                        workspace = await store.update(state => state.handoffs.unshift(item));
                        if (activeId === projectId && editor.value.trim() === text) editor.value = '';
                        renderRecords();
                    } catch {
                        announce((result.status ?? '') + ' 交接记录保存失败，任务文字保留在输入框。');
                    }
                }
            } finally {
                appDispatching = false;
                send.disabled = false;
            }
            return;
        }

        const { targets, draft } = parseTargets(text);
        if (!draft) { announce('请补充要交给成员的任务。'); editor.focus(); return; }

        if (executionMode.value === 'cli') {
            await dispatchCliDirect(targets, draft, text);
            return;
        }

        if (appDispatching) return;
        appDispatching = true;
        const send = compose.querySelector('.send');
        send.disabled = true;
        try {
            const workFolder = effectiveProjectFolder(project);
            let sharedContext = '';
            if (includeContext.checked && workFolder) {
                const ctxRes = await request('projectContext', { folder: workFolder });
                if (ctxRes.ok && ctxRes.context) sharedContext = ctxRes.context;
            }
            const index = targets[0];
            const agent = ids[index];
            const payloadText = sharedContext ? `${sharedContext}\n\n[当前任务]\n${draft}` : draft;
            const result = await request('open', { agent, draft: payloadText });
            const extraHint = targets.length > 1 ? '（桌面 App 模式仅交接首位成员，多成员并行请切 CLI 直连）' : '';
            announce((result.status ?? '') + extraHint);
            if (result.ok) {
                flashTransfer(0, index);
                const item = { id: crypto.randomUUID(), projectId, agent, task: draft, mode: result.mode, at: Date.now() };
                try {
                    workspace = await store.update(state => state.handoffs.unshift(item));
                    if (activeId === projectId) {
                        if (editor.value.trim() === text) editor.value = '';
                    } else if (projectDrafts.get(projectId)?.trim() === text) {
                        projectDrafts.delete(projectId);
                    }
                    renderRecords();
                }
                catch {
                    announce(result.status + ' 交接记录保存失败，任务文字保留在输入框。');
                }
            }
        } finally {
            appDispatching = false;
            send.disabled = false;
        }
    }

    byId('desktopConnections').onclick = () => showConnections();
    const toggleSkyBtn = byId('toggleSky');
    if (toggleSkyBtn) {
        const syncSkyBtn = on => {
            toggleSkyBtn.classList.toggle('is-active', Boolean(on));
            toggleSkyBtn.setAttribute('aria-pressed', String(Boolean(on)));
        };
        toggleSkyBtn.onclick = () => {
            const on = window.tetraOrbitControl?.toggleConstellations?.();
            syncSkyBtn(on);
        };
        document.addEventListener('tetra-constellations-changed', ({ detail }) => {
            syncSkyBtn(detail?.enabled);
            if (!applyingRemoteSettings && typeof detail?.enabled === 'boolean') {
                void savePreferences({ uiPreferences: { showConstellations: detail.enabled } });
            }
        });
        syncSkyBtn(window.tetraOrbitControl?.constellations);
    }
    byId('mediaInfo').onclick=async()=>{
        const project=activeId;
        const result=await request('pickMedia');
        if(project!==activeId)return;
        if(!result.ok)return projectStatus(result.status);
        const text=editor.value+'\n[素材参数 · '+result.name+'，未附原文件]\n'+result.content;
        if(text.length>(executionMode.value==='cli'?12000:4000))return projectStatus('超过草稿容量，原草稿已保留。');
        editor.value=text;
        editor.dispatchEvent(new Event('input',{bubbles:true}));
        projects.close();editor.focus();
    };
    byId('openCodeDesk').onclick = async () => {
        const result=await request('openCodeDesk',{folder:effectiveProjectFolder(activeProject())});
        if (!result.ok) projectStatus(result.status);
    };
    const daily=byId('autoUpdateCheck');
    daily.checked=localStorage.getItem('tetra-check-stable')==='1';
    daily.onchange=()=>localStorage.setItem('tetra-check-stable',daily.checked?'1':'0');
    async function checkStable(download=false){
        const update=byId('getStable');
        update.disabled=byId('checkStable').disabled=true;
        try{
            byId('stableInfo').textContent='正在连接 GitHub…';
            const res=await request(download?'downloadUpdate':'checkUpdates');
            byId('stableInfo').textContent=res.status;
            if(res.ok){
                localStorage.setItem('tetra-check-time',String(Date.now()));
                update.hidden=!res.newer;
                if(res.newer)announce(res.status+'，请在桌面连接中下载。');
            }
        } finally{update.disabled=byId('checkStable').disabled=false;}
    }
    byId('checkStable').onclick=()=>checkStable();
    byId('getStable').onclick=()=>checkStable(true);
    if(daily.checked && Date.now()-Number(localStorage.getItem('tetra-check-time'))>86400000)void checkStable();
    byId('rescan').onclick = () => { pingResults.clear(); void refreshConnections(); };
    byId('closeConnections').onclick = () => modal.close();
    const saveCliSettingsBtn = byId('saveCliSettings');
    if (saveCliSettingsBtn) saveCliSettingsBtn.onclick = async () => {
        saveCliSettingsBtn.disabled = true;
        if (connectionSettingsStatus) connectionSettingsStatus.textContent = '正在保存…';
        try {
            const timeoutValue = Number.parseInt(cliTimeoutInput?.value ?? '180', 10);
            const agentModels = readDraftModels();
            const res = await request('saveSettings', {
                cliTimeoutSeconds: Number.isFinite(timeoutValue) ? timeoutValue : 180,
                agentModels
            });
            if (res.ok && res.settings) {
                appSettings = res.settings;
                if (cliTimeoutInput) cliTimeoutInput.value = String(appSettings.cliTimeoutSeconds);
            }
            if (connectionSettingsStatus) connectionSettingsStatus.textContent = res.status ?? '';
        } finally {
            saveCliSettingsBtn.disabled = false;
        }
    };
    const pingAllBtn = byId('pingAllCli');
    if (pingAllBtn) pingAllBtn.onclick = async () => {
        pingAllBtn.disabled = true;
        try {
            const jobs = [];
            for (const btn of modal.querySelectorAll('.ping-cli-btn')) {
                if (btn.disabled) continue;
                const agentId = btn.dataset.agent;
                const badge = modal.querySelector(`.ping-badge[data-ping-agent="${agentId}"]`);
                jobs.push(pingSingleCli(agentId, btn, badge));
            }
            await Promise.all(jobs);
        } finally {
            pingAllBtn.disabled = false;
        }
    };
    byId('workspacePicker').onclick = showProjects;
    byId('closeProjects').onclick = () => projects.close();
    projectSelect.onchange = async () => {
        projectSelect.disabled = true;
        try { await switchProject(projectSelect.value); }
        catch { projectSelect.value = activeId; projectStatus('暂时无法切换项目，请重试。'); }
        finally { projectSelect.disabled = false; }
    };
    const projectName = byId('projectName');
    function openProjectForm(mode) {
        projectForm.dataset.mode = mode;
        if (projectFormSubmit) projectFormSubmit.textContent = mode === 'rename' ? '保存' : '创建';
        projectName.value = mode === 'rename' ? activeProject().name : '';
        projectForm.hidden = false;
        projectName.focus();
        if (mode === 'rename') projectName.select();
    }
    byId('newProject').onclick = () => openProjectForm('create');
    if (renameProjectBtn) renameProjectBtn.onclick = () => openProjectForm('rename');
    if (deleteProjectBtn) deleteProjectBtn.onclick = async () => {
        if(window.tetraQueue?.busy)return announce('请先暂停开发队列，再删除项目。');
        const project = activeProject();
        if (project.id === store.defaultProject.id) return;
        const count = workspace.handoffs.filter(item => item.projectId === project.id).length;
        const tip = count
            ? `确定删除项目「${project.name}」及其下的 ${count} 条交接记录吗？此操作无法撤销。`
            : `确定删除项目「${project.name}」吗？此操作无法撤销。`;
        if (!confirm(tip)) return;
        deleteProjectBtn.disabled = true;
        try {
            const removedId = project.id;
            const removedName = project.name;
            const fallback = workspace.projects.find(item => item.id !== removedId) ?? store.defaultProject;
            projectDrafts.delete(removedId);
            await switchProject(fallback.id, state => {
                state.projects = state.projects.filter(item => item.id !== removedId);
                state.handoffs = state.handoffs.filter(item => item.projectId !== removedId);
            });
            projectForm.hidden = true;
            projectStatus(`已删除项目「${removedName}」。`);
            projectSelect.focus();
        } catch { projectStatus('项目未能删除，请重试。'); }
        finally { deleteProjectBtn.disabled = false; }
    };
    byId('cancelProject').onclick = () => {
        projectForm.reset();
        projectForm.hidden = true;
        byId('newProject').focus();
    };
    projectForm.onsubmit = async event => {
        event.preventDefault();
        const name = projectName.value.trim();
        if (!name) { projectName.focus(); return; }
        const mode = projectForm.dataset.mode === 'rename' ? 'rename' : 'create';
        const submit = event.submitter;
        if (submit) submit.disabled = true;
        try {
            if (mode === 'rename') {
                const targetId = activeId;
                workspace = await store.update(state => {
                    const entry = state.projects.find(item => item.id === targetId);
                    if (entry) entry.name = name;
                });
                renderWorkspace();
                projectStatus(`项目已重命名为「${name}」。`);
            } else {
                const id = crypto.randomUUID();
                await switchProject(id, state => state.projects.push({ id, name }));
            }
            projectForm.reset();
            projectForm.hidden = true;
            projectSelect.focus();
        } catch { projectStatus('项目未能保存，请重试。'); }
        finally { if (submit) submit.disabled = false; }
    };
    if (recordSearch) recordSearch.addEventListener('input', () => renderRecords());
    if (recordAgentFilter) recordAgentFilter.addEventListener('change', () => renderRecords());

    // 规则同步与 MCP 巡检面板已拆分至 rules-mcp.js
    byId('chooseProjectFolder').onclick = async event => {
        if(window.tetraQueue?.busy)return announce('请先暂停开发队列，再更改目录。');
        const button = event.currentTarget;
        const project = activeProject();
        button.disabled = true;
        try {
            const result = await request('chooseProjectFolder', { folder: project.folder });
            if (result.folder) {
                workspace = await store.update(state => {
                    state.projects.find(item => item.id === project.id).folder = result.folder;
                });
                renderWorkspace();
            }
            projectStatus(result.status ?? '');
        } catch { projectStatus('文件夹关联未能保存，请重试。'); }
        finally { button.disabled = false; }
    };
    byId('openProjectFolder').onclick = async () => {
        const result = await request('openProjectFolder', { folder: activeProject().folder });
        projectStatus(result.status ?? '');
    };
    byId('exportWorkspace').onclick = async event => {
        const button = event.currentTarget;
        button.disabled = true;
        try {
            const result = await request('exportWorkspace', { data: JSON.stringify(workspace) });
            if (result.status) projectStatus(result.status);
        } finally { button.disabled = false; }
    };
    byId('importWorkspace').onclick = async event => {
        if(window.tetraQueue?.busy)return announce('请先暂停开发队列，再导入工作区。');
        if(window.tetraDevelopment?.saving || window.tetraDevelopment?.planning)
            return announce('请等待当前开发计划保存或只读规划完成，再导入工作区。');
        const button = event.currentTarget;
        button.disabled = true;
        try {
            const result = await request('importWorkspace');
            if (result.ok && result.data) {
                workspace = await store.replace(JSON.parse(result.data), false);
                activeId = workspace.activeId;
                if (result.recovered) announce('工作区文件异常，已读取上一份有效备份，请核对最近修改。');
            showCapacity(result.data);
                projectDrafts.clear();
                receiptDrafts.clear();
                editor.value = '';
                if (result.settings) applyLoadedSettings(result.settings);
                document.dispatchEvent(new Event('tetra-workspace-imported'));
                renderWorkspace();
            }
            if (result.status) projectStatus(result.status);
        } catch {
            projectStatus('导入的工作区数据无效，已保留当前数据。');
        } finally { button.disabled = false; }
    };
    byId('runDemo').addEventListener('click', event => { event.stopImmediatePropagation(); showConnections(); }, true);
    byId('openTasks').addEventListener('click', event => { event.stopImmediatePropagation(); showProjects(); }, true);
    compose.addEventListener('submit', event => void handoff(event), true);
    for (const dialog of [modal, projects]) {
        dialog.addEventListener('keydown', event => { if (event.key === 'Escape') event.stopPropagation(); });
    }
    window.addEventListener('storage', event => {
        if (event.key !== store.key) return;
        try { workspace = store.read(); renderWorkspace(); }
        catch { projectStatus('无法读取本机项目记录。'); }
    });
    let diskSaveSeq = 0;
    let diskSaveInFlight = false;
    let pendingDiskSave = null;
    async function flushDiskSaveQueue() {
        if (diskSaveInFlight) return;
        diskSaveInFlight = true;
        try {
            while (pendingDiskSave) {
                const job = pendingDiskSave;
                pendingDiskSave = null;
                const result = await request('workspaceSave', { data: job.data, revision: job.seq })
                    .catch(()=>({ok:false,status:'工作区磁盘保存失败。'}));
                for(const resolve of job.waiters)resolve(result.ok===true && !result.skipped);
                if (!pendingDiskSave && job.seq === diskSaveSeq) {
                    const error = result.ok && !result.skipped ? '' : result.status || '工作区未保存到磁盘。';
                    showCapacity(job.data, error);
                    if (error) announce(error);
                }
            }
        } finally {
            diskSaveInFlight = false;
            if (pendingDiskSave) void flushDiskSaveQueue();
        }
    }
    function showCapacity(data, error = '') {
        const bytes = new TextEncoder().encode(data).length;
        const percent = Math.floor(bytes * 100 / (4 * 1024 * 1024));
        const label = byId('workspaceCapacity');
        const warning = percent >= 85 ? ' · 请备份并清理历史记录' : '';
        label.textContent = error || ('工作区 ' + percent + '% / 4 MiB' + warning);
        label.style.color = error || warning ? '#ffb876' : '';
    }
    function enqueueDiskSave(state) {
        const seq = ++diskSaveSeq;
        const waiters=pendingDiskSave?.waiters || [];
        const ack=new Promise(resolve=>waiters.push(resolve));
        pendingDiskSave = { seq, data: JSON.stringify(state), waiters };
        void flushDiskSaveQueue();
        return ack;
    }
    store.setPersister(enqueueDiskSave);
    async function hydrateWorkspaceFromDisk() {
        const startSeq = diskSaveSeq;
        const result = await request('workspaceLoad');
        if (!result.ok || startSeq !== diskSaveSeq) return false;
        if (result.found && result.data) {
            showCapacity(result.data);
            if(result.recovered)announce('主工作区文件异常，已读取上一份可用备份。请核对开发队列与文件改动。');
            try {
                const diskState = JSON.parse(result.data);
                if (JSON.stringify(diskState) !== JSON.stringify(workspace)) {
                    workspace = await store.replace(diskState, false);
                    activeId = workspace.activeId;
                    renderWorkspace();
                }
            } catch { return false; }
        } else {
            return enqueueDiskSave(workspace);
        }
        return true;
    }
    try {
        workspace = store.read();
        activeId = workspace.activeId;
    } catch { announce('无法读取本机项目记录。'); }
    renderWorkspace();
    window.tetraDesktop.ready=hydrateWorkspaceFromDisk();
    void refreshConnections();
})();
