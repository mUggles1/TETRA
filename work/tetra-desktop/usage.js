(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    const usagePopover = document.getElementById('usagePopover');
    if (!desktop || !usagePopover) return;

    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const names = M?.names ?? ['哈基米', '大白龙', '大肥鱼', '大小姐'];
    const roles = M?.workRoles ?? ['总指挥拆解与汇总', '代码实现与执行', '深度分析与排障', '架构与代码审查'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];
    const icons = window.TetraAvatars ?? [];

    let usageSeq = 0;
    let activeUsageIndex = -1;
    let lastUsageAnchor = { x: 24, y: 80 };

    function make(tag, className, content) {
        const element = document.createElement(tag);
        if (className) element.className = className;
        if (content !== undefined) element.textContent = content;
        return element;
    }

    function formatShortChars(count) {
        if (count >= 10000) return (count / 10000).toFixed(1) + '万字';
        return `${count} 字`;
    }

    function formatResetTime(iso) {
        if (!iso) return '';
        const target = new Date(iso);
        if (Number.isNaN(target.getTime())) return '';
        const diffMs = target.getTime() - Date.now();
        const clockText = target.toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' });
        if (diffMs <= 0) return `即将重置 · ${clockText}`;
        const mins = Math.round(diffMs / 60000);
        if (mins < 60) return `约 ${mins} 分钟后重置 · ${clockText}`;
        const hours = Math.floor(mins / 60);
        const remMins = mins % 60;
        if (hours < 24) return `约 ${hours} 小时${remMins ? ` ${remMins} 分` : ''}后重置 · ${clockText}`;
        const days = Math.floor(hours / 24);
        const remHours = hours % 24;
        return `约 ${days} 天${remHours ? ` ${remHours} 小时` : ''}后重置 · ${clockText}`;
    }

    function computeLocalAgentStats(agentId) {
        const ws = desktop.workspace ?? { handoffs: [] };
        const activeId = desktop.project?.id ?? '';
        const all = (ws.handoffs ?? []).filter(item => item.agent === agentId);
        const inProject = all.filter(item => item.projectId === activeId);
        const receivedAll = all.filter(item => Boolean(item.receipt)).length;
        let inChars = 0, outChars = 0;
        let cliRuns = 0, cliOk = 0, durationSum = 0, durationCount = 0;
        for (const item of all) {
            inChars += (item.task ?? '').length;
            outChars += (item.receipt ?? '').length;
            if (item.cliState) {
                cliRuns++;
                if (item.cliState === 'ok') cliOk++;
            }
            if (typeof item.durationMs === 'number' && item.durationMs > 0) {
                durationSum += item.durationMs;
                durationCount++;
            }
        }
        const latest = all[0]?.at ?? null;
        return {
            projectCount: inProject.length,
            totalCount: all.length,
            receivedAll,
            inChars,
            outChars,
            cliRuns,
            cliOk,
            avgDurationMs: durationCount > 0 ? Math.round(durationSum / durationCount) : 0,
            latest
        };
    }

    function positionUsagePopover(x, y) {
        if (!usagePopover || usagePopover.hidden) return;
        const margin = 14;
        const rect = usagePopover.getBoundingClientRect();
        const w = rect.width || 348;
        const h = rect.height || 300;
        let left = x + 12;
        let top = y + 12;
        if (left + w > window.innerWidth - margin) left = x - w - 12;
        if (top + h > window.innerHeight - margin) top = y - h - 12;
        left = Math.max(margin, Math.min(left, window.innerWidth - w - margin));
        top = Math.max(margin, Math.min(top, window.innerHeight - h - margin));
        usagePopover.style.left = `${Math.round(left)}px`;
        usagePopover.style.top = `${Math.round(top)}px`;
    }

    function closeUsagePopover() {
        if (!usagePopover || usagePopover.hidden) return;
        usagePopover.hidden = true;
        activeUsageIndex = -1;
        usageSeq++;
    }

    function formatCompactNumber(value) {
        if (value >= 1_000_000_000) return (value / 1_000_000_000).toFixed(2) + 'B';
        if (value >= 1_000_000) return (value / 1_000_000).toFixed(2) + 'M';
        if (value >= 1_000) return (value / 1_000).toFixed(1) + 'K';
        return String(value);
    }

    function buildLocalDailyFallback(agentId) {
        const ws = desktop.workspace ?? { handoffs: [] };
        const now = new Date();
        const buckets = new Map();
        for (let offset = 6; offset >= 0; offset--) {
            const d = new Date(now.getFullYear(), now.getMonth(), now.getDate() - offset);
            const key = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
            buckets.set(key, 0);
        }
        for (const item of (ws.handoffs ?? [])) {
            if (item.agent !== agentId || !item.at) continue;
            const d = new Date(item.at);
            const key = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
            if (buckets.has(key)) buckets.set(key, buckets.get(key) + 1);
        }
        return [...buckets.entries()].map(([date, count]) => ({ date, value: count, unit: '次派单' }));
    }

    function renderUsagePopover(index, report, loading) {
        const agentId = ids[index];
        const color = colors[index];
        const local = computeLocalAgentStats(agentId);
        const configuredModel = desktop.settings?.agentModels?.[agentId] || '';
        usagePopover.style.setProperty('--usage-accent', color);
        usagePopover.replaceChildren();

        const head = make('div', 'usage-head');
        const avatar = make('img');
        avatar.src = icons[index];
        avatar.alt = '';
        const title = make('div', 'usage-title');
        const nameEl = make('strong', '', names[index]);
        nameEl.style.color = color;
        const subParts = [roles[index]];
        if (report?.latestModel) subParts.push(report.latestModel);
        else if (configuredModel) subParts.push(`覆写: ${configuredModel}`);
        title.append(nameEl, make('small', '', subParts.join(' · ')));

        const headActions = make('div', 'usage-head-actions');
        const refreshBtn = make('button', 'usage-icon-btn usage-refresh', loading ? '刷新中' : '刷新');
        refreshBtn.type = 'button';
        refreshBtn.disabled = loading;
        refreshBtn.addEventListener('click', () => void openUsagePopover(index, lastUsageAnchor.x, lastUsageAnchor.y, true));
        const closeBtn = make('button', 'usage-icon-btn usage-close', '✕');
        closeBtn.type = 'button';
        closeBtn.setAttribute('aria-label', '关闭用量浮卡');
        closeBtn.addEventListener('click', closeUsagePopover);
        headActions.append(refreshBtn, closeBtn);
        head.append(avatar, title, headActions);
        usagePopover.append(head);

        const extSection = make('section', 'usage-section');
        const extHead = make('div', 'usage-section-head');
        extHead.append(make('span', '', report?.sourceLabel || '实时配额与本地用量'));
        const headPills = make('span', '');
        headPills.style.display = 'inline-flex';
        headPills.style.gap = '5px';
        if (typeof report?.estimatedCostUsd === 'number' && report.estimatedCostUsd > 0) {
            const costPill = make('span', 'usage-cost-pill', `7 日估算 $${report.estimatedCostUsd.toFixed(2)}`);
            costPill.title = '按公开 API 费率估算近 7 日等效消耗（仅供参考）';
            headPills.append(costPill);
        }
        if (report?.planLabel) headPills.append(make('span', 'usage-pill', report.planLabel));
        if (headPills.hasChildNodes()) extHead.append(headPills);
        extSection.append(extHead);

        if (loading) {
            extSection.append(make('div', 'usage-loading', '正在读取本机用量与配额数据…'));
        } else if (report) {
            if (Array.isArray(report.quotas) && report.quotas.length > 0) {
                const list = make('div', 'usage-quota-list');
                for (const q of report.quotas) {
                    const pct = Math.max(0, Math.min(100, Number(q.remainingPercent) || 0));
                    const row = make('div', 'usage-quota-item');
                    row.dataset.level = pct <= 20 ? 'low' : pct <= 40 ? 'warn' : 'ok';
                    const top = make('div', 'usage-quota-top');
                    top.append(
                        make('span', '', q.group ? `${q.group} · ${q.label}` : q.label),
                        make('strong', '', `${pct.toFixed(pct % 1 === 0 ? 0 : 1)}% 剩余`)
                    );
                    const bar = make('div', 'usage-quota-bar');
                    const fill = make('div', 'usage-quota-fill');
                    fill.style.width = `${pct}%`;
                    bar.append(fill);
                    row.append(top, bar);
                    const subText = [formatResetTime(q.resetAt), q.note].filter(Boolean).join(' · ');
                    if (subText) row.append(make('div', 'usage-quota-sub', subText));
                    list.append(row);
                }
                extSection.append(list);
            }
            if (report.ok && !report.quotas?.length) {
                extSection.append(make('small', 'usage-quota-sub', '本地用量记录 · 未提供账户余额或剩余额度'));
            }
            if (Array.isArray(report.metrics) && report.metrics.length > 0) {
                const grid = make('div', 'usage-metrics-grid');
                if (report.quotas?.length) grid.style.marginTop = '8px';
                for (const m of report.metrics) {
                    const box = make('div', 'usage-metric-box');
                    box.append(make('span', '', m.label), make('strong', '', m.value));
                    if (m.sub) box.append(make('small', '', m.sub));
                    grid.append(box);
                }
                extSection.append(grid);
            }
            const rawSeries = Array.isArray(report.dailySeries) && report.dailySeries.length === 7
                ? report.dailySeries.map(p => ({ date: p.date, value: Number(p.tokens) || 0, cost: Number(p.estimatedCostUsd) || 0, unit: 'Tokens' }))
                : buildLocalDailyFallback(agentId);
            const maxVal = Math.max(...rawSeries.map(item => item.value), 0);
            if (maxVal > 0 || (Array.isArray(report.dailySeries) && report.dailySeries.length === 7)) {
                const chart = make('div', 'usage-chart');
                chart.setAttribute('aria-label', '近 7 日消耗趋势');
                for (const [idx, point] of rawSeries.entries()) {
                    const col = make('div', 'usage-bar-col');
                    const track = make('div', 'usage-bar-track');
                    const bar = make('div', 'usage-bar');
                    const pct = maxVal > 0 ? Math.max(8, Math.round((point.value / maxVal) * 100)) : 0;
                    bar.style.height = point.value > 0 ? `${pct}%` : '3px';
                    if (point.value <= 0) bar.dataset.empty = 'true';
                    const valueText = point.unit === 'Tokens' ? `${formatCompactNumber(point.value)} Tokens` : `${point.value} ${point.unit}`;
                    const costText = point.cost > 0 ? ` · 约 $${point.cost.toFixed(2)}` : '';
                    col.title = `${point.date}: ${valueText}${costText}`;
                    track.append(bar);
                    const dayLabel = idx === rawSeries.length - 1 ? '今' : point.date.slice(8);
                    col.append(track, make('span', 'usage-bar-day', dayLabel));
                    chart.append(col);
                }
                extSection.append(chart);
            }
            if (report.note) extSection.append(make('p', 'usage-note', report.note));
        }
        usagePopover.append(extSection);

        const tetraSection = make('section', 'usage-section');
        const tetraHead = make('div', 'usage-section-head');
        tetraHead.append(make('span', '', 'TETRA 调度统计'));
        if (configuredModel) tetraHead.append(make('span', 'usage-pill', `模型: ${configuredModel}`));
        tetraSection.append(tetraHead);
        const tetraGrid = make('div', 'usage-metrics-grid');
        const box1 = make('div', 'usage-metric-box');
        const sub1 = local.cliRuns > 0
            ? `CLI 成功率 ${Math.round(local.cliOk * 100 / local.cliRuns)}%${local.avgDurationMs > 0 ? ` · 均耗 ${(local.avgDurationMs / 1000).toFixed(1)}s` : ''}`
            : `已录回执 ${local.receivedAll} 条`;
        box1.append(make('span', '', '当前项目 / 全部派发'), make('strong', '', `${local.projectCount} / ${local.totalCount} 次`),
            make('small', '', sub1));
        const box2 = make('div', 'usage-metric-box');
        box2.append(make('span', '', '累计收发字数'), make('strong', '', formatShortChars(local.inChars + local.outChars)),
            make('small', '', `发 ${formatShortChars(local.inChars)} · 收 ${formatShortChars(local.outChars)}`));
        tetraGrid.append(box1, box2);
        tetraSection.append(tetraGrid);
        usagePopover.append(tetraSection);

        const footer = make('div', 'usage-footer');
        const updatedText = report?.updatedAt
            ? '数据时间 ' + new Date(report.updatedAt).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' })
            : (local.latest ? '最近交接 ' + new Date(local.latest).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' }) : '右键任意星球可随时查看');
        const openChatBtn = make('button', 'desk-button', '进入对话');
        openChatBtn.type = 'button';
        openChatBtn.addEventListener('click', () => {
            closeUsagePopover();
            document.dispatchEvent(new CustomEvent('tetra-focus-agent', { detail: { index } }));
        });
        footer.append(make('span', '', updatedText), openChatBtn);
        usagePopover.append(footer);
    }

    async function openUsagePopover(index, x, y, force = false) {
        if (index < 0 || index >= ids.length) return;
        const seq = ++usageSeq;
        activeUsageIndex = index;
        lastUsageAnchor = { x, y };
        usagePopover.hidden = false;
        renderUsagePopover(index, null, true);
        positionUsagePopover(x, y);

        const report = await desktop.request('agentUsage', { agent: ids[index], force });
        if (seq !== usageSeq || activeUsageIndex !== index || usagePopover.hidden) return;
        renderUsagePopover(index, report, false);
        positionUsagePopover(x, y);
    }

    document.addEventListener('tetra-planet-context', ({ detail }) => {
        if (!detail || typeof detail.index !== 'number') return;
        void openUsagePopover(detail.index, detail.x ?? 24, detail.y ?? 80, false);
    });
    document.addEventListener('pointerdown', event => {
        if (usagePopover.hidden) return;
        if (usagePopover.contains(event.target)) return;
        closeUsagePopover();
    });
    document.addEventListener('keydown', event => {
        if (event.key === 'Escape' && !usagePopover.hidden) {
            event.preventDefault();
            closeUsagePopover();
        }
    });
    window.addEventListener('resize', closeUsagePopover);
})();

(() => {
    const api=window.tetraDesktop, get=id=>document.getElementById(id);
    const budget=get('costBudget'), summary=get('costSummary'), rows=get('costRows');
    const key='tetra-cost-settings-v1';
    const settings={codex:0,gemini:0,dsh:1,claude:1,budget:0};
    try {Object.assign(settings,JSON.parse(localStorage.getItem(key)));}catch{}
    budget.value=settings.budget||'';
    const reports=new Map();
    let total=0;
    function calculate() {
        total=0;
        let known=0;
        for(const [id,report] of reports){
            const amount=report?.estimatedCostUsd;
            if(typeof amount==='number' && settings[id]>0) {total+=amount*settings[id];known++;}
        }
        const hit=settings.budget>0 && total>=settings.budget;
        summary.textContent=(known?'近七日估算 $'+total.toFixed(2)+' · 已计入 '+known+' 位':'暂无可计费数据')+
            (hit?' · 已达到预算，后续付费成员 CLI 调用需确认':'')+' · 仅本次刷新快照，非实时扣款上限';
        summary.style.color=hit?'#ffb477':'#a8bbdc';
    }
    function save(){
        settings.budget=Math.max(0,Number(budget.value)||0);
        localStorage.setItem(key,JSON.stringify(settings));
        calculate();
    }
    budget.onchange=save;
    async function refresh(){
        const btn=get('refreshCosts');
        if(btn.disabled)return;
        btn.disabled=true;
        try {
            save();
            summary.textContent='正在读取本机用量…';
            const items=await Promise.all(api.members.map(m=>api.request('agentUsage',{agent:m.id,force:false})));
            rows.replaceChildren();
            api.members.forEach(({id,name},i)=>{
                const r=items[i];
                reports.set(id,r);
                const label=document.createElement('label');
                const quota=r.quotas?.map(q=>q.label+' '+q.remainingPercent+'%').join(' · ');
                const tokens=r.dailySeries?.reduce((sum,p)=>sum+p.tokens,0);
                label.textContent=name+' · '+(quota || (tokens!=null?tokens.toLocaleString()+' tokens':'用量未知'))+
                    (typeof r.estimatedCostUsd==='number'?' · $'+r.estimatedCostUsd.toFixed(2):' · 无费用数据')+'　费率倍数 ';
                label.title=r.note||r.sourceLabel||'';
                const input=document.createElement('input');
                input.type='number';input.min='0';input.step='0.01';input.value=settings[id];input.className='desk-field';
                input.onchange=()=>{settings[id]=Math.max(0,Number(input.value)||0);input.value=settings[id];save();};
                label.append(input);rows.append(label);
            });
            calculate();
        }finally{btn.disabled=false;}
    }
    window.tetraCosts={warn:id=>settings[id]>0 && settings.budget>0 && total>=settings.budget};
    get('refreshCosts').onclick=refresh;
    get('resourceCenter').ontoggle=e=>{if(e.target.open&&!reports.size)void refresh();};
    if(settings.budget>0)void refresh();
})();
