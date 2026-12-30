(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    const container = document.getElementById('rosterView');
    if (!desktop || !container) return;

    const STORAGE_KEY = 'tetra-ai-roster-profiles-v1';
    const M = window.TetraMembers;
    const ids = M?.ids ?? ['gemini', 'codex', 'dsh', 'claude'];
    const names = M?.names ?? ['哈基米', '大白龙', '大肥鱼', '大小姐'];
    const providers = M?.providers ?? ['Gemini', 'Codex', 'DSH', 'Claude'];
    const colors = M?.colors ?? ['#b794ff', '#f2f6ff', '#669bff', '#ffa068'];
    const defaultProfiles = [
        {
            role: '总指挥',
            species: '星尘猫娘 · 粉金异瞳',
            personality: '元气敏锐、大局观在线，擅长把模糊想法迅速拆成清晰路线，协调全员并行与汇总拍板。',
            skills: '方案拆解、任务统筹、多模态理解、全局汇总',
            quote: '「交给我统筹吧，四体同频，出发喵！」'
        },
        {
            role: '主力执行',
            species: '雪发白龙娘 · 双角龙尾',
            personality: '冷静干练、手速惊人、写完就测，偏爱直接落地可运行代码与最小必要改动。',
            skills: '代码实现、功能重构、工程构建、单元测试',
            quote: '「方案我收下了，代码和测试马上落地。」'
        },
        {
            role: '深度分析',
            species: '深海鲸鱼娘 · 蓝裙女仆',
            personality: '好奇细致、推理扎实，最擅长顺藤摸瓜挖出藏在深处的根因与边界漏洞。',
            skills: '根因排障、性能剖析、复杂推演、方案权衡',
            quote: '「先别急着动手，让我潜到最底层看看真相～」'
        },
        {
            role: '架构审查',
            species: '橘发古典千金 · 雏菊丝带',
            personality: '审美挑剔、原则分明、言语犀利但不失体面，对安全红线与工程洁癖绝不妥协。',
            skills: '代码审查、架构把关、安全审计、文档润色',
            quote: '「哼，这种边界漏洞可逃不过本小姐的眼睛。」'
        }
    ];

    let editingIndex = -1;
    let lightboxIndex = -1;

    function make(tag, className, text) {
        const el = document.createElement(tag);
        if (className) el.className = className;
        if (text !== undefined) el.textContent = text;
        return el;
    }

    function loadCustomProfiles() {
        try {
            const raw = localStorage.getItem(STORAGE_KEY);
            const parsed = raw ? JSON.parse(raw) : null;
            return parsed && typeof parsed === 'object' ? parsed : {};
        } catch {
            return {};
        }
    }

    function saveCustomProfiles(map, syncRemote = true) {
        try { localStorage.setItem(STORAGE_KEY, JSON.stringify(map)); } catch { /* ignore */ }
        if (syncRemote && typeof desktop.savePreferences === 'function') {
            void desktop.savePreferences({ rosterProfiles: map });
        }
    }

    function getProfile(index) {
        const custom = loadCustomProfiles()[ids[index]] ?? {};
        const base = defaultProfiles[index];
        return {
            role: String(custom.role || base.role).trim() || base.role,
            species: String(custom.species || base.species).trim() || base.species,
            personality: String(custom.personality || base.personality).trim() || base.personality,
            skills: String(custom.skills || base.skills).trim() || base.skills,
            quote: String(custom.quote || base.quote).trim() || base.quote
        };
    }

    function broadcastRoleTitles() {
        const titles = ids.map((_, idx) => getProfile(idx).role);
        document.dispatchEvent(new CustomEvent('tetra-roster-updated', { detail: { titles } }));
    }

    function formatChars(count) {
        if (count >= 10000) return (count / 10000).toFixed(1) + '万字';
        return `${count} 字`;
    }

    function computeStats() {
        const ws = desktop.workspace ?? { projects: [], handoffs: [] };
        const handoffs = Array.isArray(ws.handoffs) ? ws.handoffs : [];
        const projects = Array.isArray(ws.projects) ? ws.projects : [];
        const perAgent = ids.map(id => ({
            id,
            dispatches: 0,
            cliRuns: 0,
            cliOk: 0,
            durationSum: 0,
            durationCount: 0,
            chars: 0,
            arenaEntries: 0,
            arenaWins: 0,
            reviews: 0
        }));
        const byId = new Map(perAgent.map(item => [item.id, item]));

        for (const h of handoffs) {
            const st = byId.get(h.agent);
            if (!st) continue;
            st.dispatches++;
            st.chars += (h.task?.length ?? 0) + (h.receipt?.length ?? 0);
            if (h.cliState) {
                st.cliRuns++;
                if (h.cliState === 'ok') st.cliOk++;
            }
            if (typeof h.durationMs === 'number' && h.durationMs > 0) {
                st.durationSum += h.durationMs;
                st.durationCount++;
            }
        }

        let totalArenas = 0;
        for (const proj of projects) {
            for (const arena of (proj.arenas ?? [])) {
                totalArenas++;
                for (const slot of (arena.slots ?? [])) {
                    const st = byId.get(slot.agent);
                    if (st) st.arenaEntries++;
                }
                if (arena.adoption?.agent && !arena.adoption.rolledBackAt) {
                    const win = byId.get(arena.adoption.agent);
                    if (win) win.arenaWins++;
                }
                if (arena.review?.reviewer && arena.review.status === 'done') {
                    const rev = byId.get(arena.review.reviewer);
                    if (rev) rev.reviews++;
                }
            }
        }

        // 计算全局冠军标尺用于解锁趣味勋章
        const avgDurations = perAgent
            .filter(s => s.durationCount > 0)
            .map(s => ({ id: s.id, avg: s.durationSum / s.durationCount }))
            .sort((a, b) => a.avg - b.avg);
        const fastestId = avgDurations[0]?.id ?? '';
        const topChars = [...perAgent].sort((a, b) => b.chars - a.chars)[0];
        const topWinner = [...perAgent].sort((a, b) => b.arenaWins - a.arenaWins)[0];

        return {
            perAgent,
            totalDispatches: handoffs.length,
            totalArenas,
            totalChars: perAgent.reduce((s, x) => s + x.chars, 0),
            fastestId,
            topCharsId: topChars && topChars.chars > 0 ? topChars.id : '',
            topWinnerId: topWinner && topWinner.arenaWins > 0 ? topWinner.id : ''
        };
    }

    function computeBadges(stat, global) {
        const list = [];
        if (stat.arenaWins > 0 && stat.id === global.topWinnerId) {
            list.push({ icon: '🏆', label: `竞技常胜 (${stat.arenaWins}胜)`, tone: 'gold' });
        } else if (stat.arenaWins > 0) {
            list.push({ icon: '⚔️', label: `竞技胜出 ×${stat.arenaWins}`, tone: 'gold' });
        }
        if (stat.id === global.fastestId && stat.durationCount > 0) {
            list.push({ icon: '⚡', label: '极速先锋', tone: 'cyan' });
        }
        if (stat.cliRuns >= 3 && stat.cliOk === stat.cliRuns) {
            list.push({ icon: '🛡️', label: '零失误执行', tone: 'green' });
        }
        if (stat.id === global.topCharsId && stat.chars >= 200) {
            list.push({ icon: '📚', label: '高产担当', tone: 'purple' });
        }
        if (stat.reviews > 0) {
            list.push({ icon: '🔍', label: `铁面评审 ×${stat.reviews}`, tone: 'orange' });
        }
        if (!list.length) {
            list.push({ icon: '✦', label: stat.dispatches > 0 ? '活跃协作者' : '整装待发', tone: 'soft' });
        }
        return list;
    }

    function renderLightbox(index) {
        const portraits = window.TetraPortraits ?? [];
        const profile = getProfile(index);
        const overlay = make('div', 'roster-lightbox');
        overlay.setAttribute('role', 'dialog');
        overlay.setAttribute('aria-label', `${names[index]}立绘预览`);
        const frame = make('div', 'roster-lightbox-card');
        frame.style.setProperty('--member-color', colors[index]);
        const img = make('img', 'roster-lightbox-img');
        img.src = portraits[index] || (window.TetraAvatars?.[index] ?? '');
        img.alt = names[index];
        const caption = make('div', 'roster-lightbox-caption');
        caption.append(
            make('strong', '', `${names[index]} · ${profile.role}`),
            make('span', '', `${providers[index]} · ${profile.species}`),
            make('p', '', profile.quote)
        );
        const closeBtn = make('button', 'desk-button', '关闭预览');
        closeBtn.type = 'button';
        closeBtn.onclick = () => { lightboxIndex = -1; overlay.remove(); };
        frame.append(img, caption, closeBtn);
        overlay.append(frame);
        overlay.addEventListener('click', e => {
            if (e.target === overlay) { lightboxIndex = -1; overlay.remove(); }
        });
        document.body.append(overlay);
    }

    function render() {
        const stats = computeStats();
        const portraits = window.TetraPortraits ?? [];
        const avatars = window.TetraAvatars ?? [];
        container.replaceChildren();

        // 顶部四体总战绩横幅
        const banner = make('section', 'roster-banner');
        const b1 = make('div', 'roster-kpi');
        b1.append(make('span', '', '全队累计派单'), make('strong', '', `${stats.totalDispatches} 次`));
        const b2 = make('div', 'roster-kpi');
        b2.append(make('span', '', '累计协作字数'), make('strong', '', formatChars(stats.totalChars)));
        const b3 = make('div', 'roster-kpi');
        b3.append(make('span', '', '隔离竞技场次'), make('strong', '', `${stats.totalArenas} 场`));
        const b4 = make('div', 'roster-kpi');
        const champIdx = stats.topWinnerId ? ids.indexOf(stats.topWinnerId) : -1;
        b4.append(make('span', '', '当前竞技榜首'), make('strong', '', champIdx >= 0 ? `🏆 ${names[champIdx]}` : '虚位以待'));
        banner.append(b1, b2, b3, b4);
        container.append(banner);

        // 四位 AI 娘档案与战绩卡片网格
        const grid = make('div', 'roster-grid');
        ids.forEach((id, idx) => {
            const prof = getProfile(idx);
            const st = stats.perAgent[idx];
            const card = make('article', 'roster-card');
            card.dataset.agent = id;
            card.style.setProperty('--member-color', colors[idx]);

            // 左侧：全身透明立绘与深空星辉背板（不遮挡裙摆）
            const artCol = make('div', 'roster-art-col');
            const artBtn = make('button', 'roster-portrait-frame');
            artBtn.type = 'button';
            artBtn.title = `点击查看大图：${names[idx]}`;
            const portrait = make('img', 'roster-portrait');
            portrait.src = portraits[idx] || avatars[idx] || '';
            portrait.alt = `${names[idx]} 完整形象`;
            artBtn.append(portrait);
            artBtn.onclick = () => { lightboxIndex = idx; renderLightbox(idx); };
            artCol.append(artBtn);

            // 右侧：档案信息 + 战绩指标 + 勋章 + 快捷动作
            const infoCol = make('div', 'roster-info-col');
            const head = make('div', 'roster-card-head');
            const headAvatar = make('img', 'roster-head-avatar');
            headAvatar.src = avatars[idx] || '';
            headAvatar.alt = '';
            const nameEl = make('strong', '', names[idx]);
            nameEl.style.color = colors[idx];
            const rolePill = make('span', 'roster-role-pill', prof.role);
            const provTag = make('small', 'roster-provider', providers[idx]);
            head.append(headAvatar, nameEl, rolePill, provTag);

            const speciesLine = make('div', 'roster-species', prof.species);
            const badgesRow = make('div', 'roster-badges');
            for (const badge of computeBadges(st, stats)) {
                const chip = make('span', 'roster-badge', `${badge.icon} ${badge.label}`);
                chip.dataset.tone = badge.tone;
                badgesRow.append(chip);
            }

            infoCol.append(head, speciesLine, badgesRow);

            if (editingIndex === idx) {
                const form = make('form', 'roster-edit-form');
                const mkField = (labelText, value, maxLen, multiline = false) => {
                    const wrap = make('label', 'roster-edit-field');
                    wrap.append(make('span', '', labelText));
                    const inp = make(multiline ? 'textarea' : 'input', 'desk-field');
                    if (multiline) inp.rows = 2;
                    else inp.type = 'text';
                    inp.maxLength = maxLen;
                    inp.value = value;
                    wrap.append(inp);
                    return { wrap, inp };
                };
                const fRole = mkField('职位（同步显示在星盘名牌）', prof.role, 16);
                const fSpecies = mkField('形象标签', prof.species, 40);
                const fPers = mkField('性格人设', prof.personality, 180, true);
                const fSkills = mkField('擅长领域', prof.skills, 100);
                const fQuote = mkField('代表口头禅', prof.quote, 80);

                const portraitTools = make('div', 'roster-portrait-tools');
                const pickImgBtn = make('button', 'desk-button', '更换本地立绘');
                pickImgBtn.type = 'button';
                pickImgBtn.onclick = async () => {
                    const res = await desktop.request('pickPortrait', { agent: id });
                    if (res.ok && res.dataUrl) {
                        desktop.setCustomPortrait?.(id, res.dataUrl);
                        render();
                    }
                    if (res.status) desktop.announce(res.status);
                };
                const resetImgBtn = make('button', 'desk-button', '恢复默认立绘');
                resetImgBtn.type = 'button';
                resetImgBtn.disabled = !desktop.hasCustomPortrait?.(id);
                resetImgBtn.onclick = async () => {
                    const res = await desktop.request('resetPortrait', { agent: id });
                    if (res.ok) {
                        desktop.setCustomPortrait?.(id, null);
                        render();
                    }
                    if (res.status) desktop.announce(res.status);
                };
                portraitTools.append(pickImgBtn, resetImgBtn);

                const fActions = make('div', 'roster-card-actions');
                const saveBtn = make('button', 'desk-button pipeline-continue-btn', '保存档案');
                saveBtn.type = 'submit';
                const resetBtn = make('button', 'desk-button roster-reset-btn', '恢复默认');
                resetBtn.type = 'button';
                resetBtn.onclick = () => {
                    const all = loadCustomProfiles();
                    delete all[id];
                    saveCustomProfiles(all);
                    editingIndex = -1;
                    broadcastRoleTitles();
                    render();
                    desktop.announce(`已恢复${names[idx]}的默认人设与职位。`);
                };
                const cancelBtn = make('button', 'desk-button', '取消');
                cancelBtn.type = 'button';
                cancelBtn.onclick = () => { editingIndex = -1; render(); };
                fActions.append(saveBtn, resetBtn, cancelBtn);
                form.append(fRole.wrap, fSpecies.wrap, fPers.wrap, fSkills.wrap, fQuote.wrap, portraitTools, fActions);
                form.onsubmit = e => {
                    e.preventDefault();
                    const all = loadCustomProfiles();
                    all[id] = {
                        role: fRole.inp.value.trim() || defaultProfiles[idx].role,
                        species: fSpecies.inp.value.trim() || defaultProfiles[idx].species,
                        personality: fPers.inp.value.trim() || defaultProfiles[idx].personality,
                        skills: fSkills.inp.value.trim() || defaultProfiles[idx].skills,
                        quote: fQuote.inp.value.trim() || defaultProfiles[idx].quote
                    };
                    saveCustomProfiles(all);
                    editingIndex = -1;
                    broadcastRoleTitles();
                    render();
                    desktop.announce(`已更新${names[idx]}的档案并同步星盘职位。`);
                };
                infoCol.append(form);
            } else {
                infoCol.append(
                    make('p', 'roster-personality', prof.personality),
                    make('div', 'roster-skills', `擅长：${prof.skills}`),
                    make('blockquote', 'roster-quote', prof.quote)
                );

                // 战绩四宫格
                const metricGrid = make('div', 'roster-metrics');
                const successRate = st.cliRuns > 0 ? `${Math.round(st.cliOk * 100 / st.cliRuns)}%` : '—';
                const avgSec = st.durationCount > 0 ? `${(st.durationSum / st.durationCount / 1000).toFixed(1)}s` : '—';
                const arenaText = st.arenaEntries > 0 ? `${st.arenaWins}胜 / ${st.arenaEntries}场` : '0 场';
                const metrics = [
                    ['累计派单', `${st.dispatches} 次`],
                    ['CLI 成功率', successRate],
                    ['平均耗时', avgSec],
                    ['竞技战绩', arenaText]
                ];
                for (const [k, v] of metrics) {
                    const cell = make('div', 'roster-metric');
                    cell.append(make('span', '', k), make('strong', '', v));
                    metricGrid.append(cell);
                }
                infoCol.append(metricGrid);

                const actions = make('div', 'roster-card-actions');
                const chatBtn = make('button', 'desk-button pipeline-start-btn roster-chat-btn', `找${names[idx]}对话`);
                chatBtn.type = 'button';
                chatBtn.onclick = () => {
                    document.dispatchEvent(new CustomEvent('tetra-focus-agent', { detail: { index: idx } }));
                };
                const usageBtn = make('button', 'desk-button roster-sub-btn', '用量');
                usageBtn.type = 'button';
                usageBtn.title = `查看${names[idx]}的用量信息`;
                usageBtn.onclick = e => {
                    const rect = e.currentTarget.getBoundingClientRect();
                    document.dispatchEvent(new CustomEvent('tetra-planet-context', {
                        detail: { index: idx, x: rect.left, y: rect.bottom }
                    }));
                };
                const editBtn = make('button', 'desk-button roster-edit-btn roster-sub-btn', '编辑');
                editBtn.type = 'button';
                editBtn.title = `编辑${names[idx]}的人设与职位`;
                editBtn.onclick = () => { editingIndex = idx; render(); };
                actions.append(chatBtn, usageBtn, editBtn);
                infoCol.append(actions);
            }

            card.append(artCol, infoCol);
            grid.append(card);
        });
        container.append(grid);
    }

    document.addEventListener('tetra-roster-open', () => render());
    document.addEventListener('tetra-portraits-changed', () => {
        if (!container.hidden) render();
    });
    document.addEventListener('tetra-settings-loaded', ({ detail }) => {
        const remote = detail?.settings?.rosterProfiles;
        if (remote && typeof remote === 'object' && Object.keys(remote).length > 0) {
            saveCustomProfiles(remote, false);
            broadcastRoleTitles();
            if (!container.hidden) render();
        } else {
            const local = loadCustomProfiles();
            if (Object.keys(local).length > 0 && typeof desktop.savePreferences === 'function') {
                void desktop.savePreferences({ rosterProfiles: local });
            }
        }
    });
    document.addEventListener('tetra-handoffs-changed', () => {
        if (!container.hidden) render();
    });
    document.addEventListener('keydown', e => {
        if (e.key === 'Escape' && lightboxIndex >= 0) {
            const box = document.querySelector('.roster-lightbox');
            if (box) { e.stopPropagation(); lightboxIndex = -1; box.remove(); }
        }
    });

    window.tetraRoster = {
        open() { document.dispatchEvent(new Event('tetra-open-roster')); },
        refresh: render,
        getProfile,
        getProfiles: () => ids.map((_, i) => getProfile(i))
    };

    // 启动时同步自定义职位到星盘名牌
    broadcastRoleTitles();
})();
