(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    const projects = document.getElementById('projectDialog');
    if (!desktop || !projects) return;

    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];
    const byId = id => document.getElementById(id);

    const rulesTabBtn = byId('projectRulesTab');
    const rulesSection = byId('projectRules');
    const rulesStatusEl = byId('rulesStatus');
    const ruleFilesBar = byId('ruleFilesBar');
    const rulesEditor = byId('rulesEditor');
    const rulesSyncBtn = byId('rulesSyncBtn');
    const rulesRefreshBtn = byId('rulesRefresh');
    const mcpRefreshBtn = byId('mcpRefresh');
    const mcpGrid = byId('mcpGrid');

    function make(tag, className, content) {
        const element = document.createElement(tag);
        if (className) element.className = className;
        if (content !== undefined) element.textContent = content;
        return element;
    }

    function renderRuleFiles(res) {
        if (!ruleFilesBar || !rulesStatusEl || !rulesEditor || !rulesSyncBtn) return;
        ruleFilesBar.replaceChildren();
        rulesStatusEl.textContent = res.status || '';
        const enabled = Boolean(res.ok && res.folder);
        rulesEditor.disabled = !enabled;
        rulesSyncBtn.disabled = !enabled;
        if (!enabled) {
            rulesEditor.value = '';
            return;
        }
        rulesEditor.value = res.content ?? '';
        const existingHashes = new Set((res.files ?? []).filter(f => f.exists && f.hash).map(f => f.hash));
        for (const f of (res.files ?? [])) {
            const state = !f.exists ? 'missing' : (res.allSynced || existingHashes.size <= 1 ? 'synced' : 'diff');
            const label = !f.exists ? `${f.fileName} · 未创建`
                : state === 'synced' ? `${f.fileName} · ${f.length} 字`
                : `${f.fileName} · 有差异 (${f.length} 字)`;
            const chip = make('span', 'rule-chip', label);
            chip.dataset.state = state;
            chip.dataset.file = f.fileName;
            ruleFilesBar.append(chip);
        }
    }

    function renderMcpGrid(res) {
        if (!mcpGrid) return;
        mcpGrid.replaceChildren();
        if (!res?.ok) {
            mcpGrid.append(make('p', 'desk-empty', '暂时无法读取本机 MCP 配置。'));
            return;
        }
        for (const agent of (res.agents ?? [])) {
            const idx = ids.indexOf(agent.id);
            const card = make('div', 'mcp-card');
            card.dataset.agent = agent.id;
            const head = make('div', 'mcp-card-head');
            const title = make('strong', '', `${agent.name} (${agent.servers.length})`);
            if (idx >= 0) title.style.color = colors[idx];
            head.append(title, make('small', '', agent.sourceHint || ''));
            card.append(head);
            if (!agent.servers.length) {
                card.append(make('p', 'desk-empty', '未检测到已配置的 MCP Server'));
            } else {
                const ul = make('ul', 'mcp-list');
                for (const srv of agent.servers) {
                    const li = make('li', 'mcp-item');
                    li.dataset.enabled = String(srv.enabled);
                    li.append(
                        make('span', 'mcp-item-name', srv.name + (srv.enabled ? '' : '（已停用）')),
                        make('span', 'mcp-item-meta', `${srv.transport} · ${srv.endpointSummary}`)
                    );
                    ul.append(li);
                }
                card.append(ul);
            }
            mcpGrid.append(card);
        }
        if (Array.isArray(res.projectServers) && res.projectServers.length > 0) {
            const card = make('div', 'mcp-card');
            const head = make('div', 'mcp-card-head');
            head.append(make('strong', '', `项目级 .mcp.json (${res.projectServers.length})`), make('small', '', '当前目录'));
            const ul = make('ul', 'mcp-list');
            for (const srv of res.projectServers) {
                const li = make('li', 'mcp-item');
                li.dataset.enabled = String(srv.enabled);
                li.append(make('span', 'mcp-item-name', srv.name), make('span', 'mcp-item-meta', `${srv.transport} · ${srv.endpointSummary}`));
                ul.append(li);
            }
            card.append(head, ul);
            mcpGrid.append(card);
        }
    }

    async function refreshRulesPanel() {
        const res = await desktop.request('rulesInspect', { folder: desktop.workingFolder });
        renderRuleFiles(res);
    }

    async function refreshMcpPanel() {
        const res = await desktop.request('mcpInspect', { folder: desktop.workingFolder });
        renderMcpGrid(res);
    }

    async function openRulesTab() {
        if (!rulesSection) return;
        byId('projectTasks').hidden = true;
        byId('projectGit').hidden = true;
        rulesSection.hidden = false;
        projects.classList.add('show-git');
        byId('projectTasksTab')?.setAttribute('aria-pressed', 'false');
        byId('projectGitTab')?.setAttribute('aria-pressed', 'false');
        rulesTabBtn?.setAttribute('aria-pressed', 'true');
        await Promise.all([refreshRulesPanel(), refreshMcpPanel()]);
    }

    if (rulesTabBtn) rulesTabBtn.onclick = () => void openRulesTab();
    if (rulesRefreshBtn) rulesRefreshBtn.onclick = () => void refreshRulesPanel();
    if (mcpRefreshBtn) mcpRefreshBtn.onclick = () => void refreshMcpPanel();
    if (rulesSyncBtn) rulesSyncBtn.onclick = async () => {
        const targets = [...projects.querySelectorAll('.rule-target-check:checked')].map(el => el.value);
        if (!targets.length) {
            if (rulesStatusEl) rulesStatusEl.textContent = '请至少勾选 1 个同步目标文件。';
            return;
        }
        rulesSyncBtn.disabled = true;
        try {
            const res = await desktop.request('rulesSync', { folder: desktop.workingFolder, content: rulesEditor.value, targets });
            renderRuleFiles(res);
        } finally {
            rulesSyncBtn.disabled = false;
        }
    };
    document.addEventListener('tetra-project-view', () => {
        if (projects.open && rulesSection && !rulesSection.hidden) {
            void Promise.all([refreshRulesPanel(), refreshMcpPanel()]);
        }
    });
})();
