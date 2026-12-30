(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    const editor = document.getElementById('message');
    const menu = document.getElementById('slashMenu');
    if (!desktop || !editor || !menu) return;

    const CUSTOM_KEY = 'tetra-custom-slash-commands-v1';
    let selectedIdx = 0;
    let currentMatches = [];
    let managingCustom = false;

    function make(tag, className, text) {
        const el = document.createElement(tag);
        if (className) el.className = className;
        if (text !== undefined) el.textContent = text;
        return el;
    }

    function loadCustomCommands() {
        try {
            const raw = localStorage.getItem(CUSTOM_KEY);
            const parsed = raw ? JSON.parse(raw) : [];
            if (!Array.isArray(parsed)) return [];
            return parsed.filter(item => item && typeof item.cmd === 'string' && typeof item.template === 'string');
        } catch {
            return [];
        }
    }

    function saveCustomCommands(list, syncRemote = true) {
        const clean = list.slice(0, 30);
        try { localStorage.setItem(CUSTOM_KEY, JSON.stringify(clean)); } catch { /* ignore */ }
        if (syncRemote && typeof desktop.savePreferences === 'function') {
            void desktop.savePreferences({ customCommands: clean });
        }
    }

    const builtInCommands = [
        {
            cmd: '/review',
            desc: '直呼大小姐做严格代码与安全审查',
            badge: '模板',
            run(arg) {
                const tail = arg ? ` ${arg}` : ' ';
                editor.value = `@大小姐 请做严格代码审查，重点排查边界漏洞、安全隐患与回归风险：${tail}`;
                editor.focus();
            }
        },
        {
            cmd: '/fix',
            desc: '打开三步接力流水线（大肥鱼排障 → 大白龙修复 → 大小姐审查）',
            badge: '流水线',
            run(arg) {
                editor.value = '';
                window.tetraPipeline?.open?.();
                const presetBtn = document.querySelector('.pipeline-preset-btn[data-preset="debugFix"]');
                if (presetBtn && !presetBtn.disabled) presetBtn.click();
                const task = document.getElementById('pipelineTask');
                if (task && arg) task.value = arg;
            }
        },
        {
            cmd: '/arena',
            desc: '勾选隔离竞技并填入双成员并排对比模板',
            badge: '竞技',
            run(arg) {
                const box = document.getElementById('arenaWorktrees');
                if (box) box.checked = true;
                editor.value = `@大白龙 @大小姐 ${arg || '请各自在独立隔离分支给出实现方案与自测说明：'}`;
                editor.focus();
                desktop.announce('已自动开启「隔离竞技」模式，补充任务后发送即可双分支并行对比。');
            }
        },
        {
            cmd: '/debate',
            desc: '发起四体圆桌辩论与投票裁决',
            badge: '辩论',
            run(arg) {
                editor.value = '';
                window.tetraDebate?.open?.(arg);
            }
        },
        {
            cmd: '/roster',
            desc: '切换到 AI 娘档案与四体战绩勋章页',
            badge: '图鉴',
            run() {
                editor.value = '';
                window.tetraRoster?.open?.();
            }
        },
        {
            cmd: '/sky',
            desc: '切换真实星座连线与中文星名彩蛋（快捷键 C）',
            badge: '星图',
            run() {
                editor.value = '';
                const on = window.tetraOrbitControl?.toggleConstellations?.();
                desktop.announce(on ? '已开启真实星座连线，悬停亮星可查看中文星名。' : '已关闭星座连线，恢复纯净纯黑星空。');
            }
        },
        {
            cmd: '/meteor',
            desc: '在纯黑星空召唤一场流星雨彩蛋',
            badge: '彩蛋',
            run() {
                editor.value = '';
                document.dispatchEvent(new CustomEvent('tetra-meteor-shower', { detail: { count: 16 } }));
                desktop.announce('✦ 流星雨已降临深空！');
            }
        }
    ];

    function allCommands() {
        const custom = loadCustomCommands().map(item => ({
            cmd: item.cmd.startsWith('/') ? item.cmd : '/' + item.cmd,
            desc: item.desc || item.template.slice(0, 36),
            badge: '自定义',
            custom: true,
            run(arg) {
                editor.value = arg ? `${item.template} ${arg}` : item.template;
                editor.focus();
            }
        }));
        return [...builtInCommands, ...custom];
    }

    function hideMenu() {
        menu.hidden = true;
        managingCustom = false;
        currentMatches = [];
        selectedIdx = 0;
    }

    function parseQuery() {
        const val = editor.value;
        if (!val.startsWith('/') || val.includes('\n')) return null;
        const spaceIdx = val.indexOf(' ');
        const cmdPart = (spaceIdx >= 0 ? val.slice(0, spaceIdx) : val).toLowerCase();
        const argPart = spaceIdx >= 0 ? val.slice(spaceIdx + 1).trim() : '';
        return { cmdPart, argPart, hasArg: spaceIdx >= 0 };
    }

    function executeItem(item, arg) {
        hideMenu();
        item.run(arg);
    }

    function renderCustomManager() {
        menu.replaceChildren();
        const head = make('div', 'slash-head');
        head.append(make('strong', '', '自定义快捷指令'));
        const backBtn = make('button', 'desk-button', '返回列表');
        backBtn.type = 'button';
        backBtn.onclick = () => { managingCustom = false; updateMenu(); };
        head.append(backBtn);

        const form = make('form', 'slash-custom-form');
        const cmdInput = make('input', 'desk-field');
        cmdInput.placeholder = '/命令名（如 /doc）';
        cmdInput.maxLength = 24;
        cmdInput.required = true;
        const descInput = make('input', 'desk-field');
        descInput.placeholder = '一句话说明';
        descInput.maxLength = 40;
        const tplInput = make('input', 'desk-field');
        tplInput.placeholder = '装填文本（如 @哈基米 整理这份文档摘要：）';
        tplInput.maxLength = 400;
        tplInput.required = true;
        const addBtn = make('button', 'desk-button pipeline-continue-btn', '保存指令');
        addBtn.type = 'submit';
        form.append(cmdInput, descInput, tplInput, addBtn);
        form.onsubmit = e => {
            e.preventDefault();
            const rawCmd = cmdInput.value.trim().replace(/^\/+/u, '').replace(/\s+/gu, '');
            const tpl = tplInput.value.trim();
            if (!rawCmd || !tpl) return;
            const list = loadCustomCommands().filter(x => x.cmd !== '/' + rawCmd);
            list.unshift({ cmd: '/' + rawCmd, desc: descInput.value.trim(), template: tpl });
            saveCustomCommands(list);
            desktop.announce(`已保存自定义指令 /${rawCmd}`);
            renderCustomManager();
        };

        const listEl = make('div', 'slash-custom-list');
        const existing = loadCustomCommands();
        if (!existing.length) {
            listEl.append(make('small', 'desk-empty', '还没有自定义指令，在上方添加即可。'));
        } else {
            for (const item of existing) {
                const row = make('div', 'slash-custom-row');
                row.append(make('strong', '', item.cmd), make('span', '', item.desc || item.template));
                const del = make('button', 'desk-button desk-danger', '删除');
                del.type = 'button';
                del.onclick = () => {
                    saveCustomCommands(loadCustomCommands().filter(x => x.cmd !== item.cmd));
                    renderCustomManager();
                };
                row.append(del);
                listEl.append(row);
            }
        }
        menu.append(head, form, listEl);
        menu.hidden = false;
        cmdInput.focus();
    }

    function updateMenu() {
        if (managingCustom) return;
        const parsed = parseQuery();
        if (!parsed) { hideMenu(); return; }
        const list = allCommands();
        currentMatches = list.filter(item => item.cmd.toLowerCase().startsWith(parsed.cmdPart));
        if (!currentMatches.length) { hideMenu(); return; }
        if (selectedIdx >= currentMatches.length) selectedIdx = 0;

        menu.replaceChildren();
        const itemsWrap = make('div', 'slash-items');
        currentMatches.forEach((item, idx) => {
            const btn = make('button', 'slash-item' + (idx === selectedIdx ? ' is-selected' : ''));
            btn.type = 'button';
            btn.dataset.cmd = item.cmd;
            btn.append(
                make('code', 'slash-cmd', item.cmd),
                make('span', 'slash-desc', item.desc),
                make('span', 'slash-badge', item.badge)
            );
            btn.addEventListener('pointerdown', e => {
                e.preventDefault();
                executeItem(item, parsed.argPart);
            });
            itemsWrap.append(btn);
        });
        const foot = make('div', 'slash-foot');
        foot.append(make('small', '', '↑↓ 选择 · Enter 执行 · Esc 关闭'));
        const manageBtn = make('button', 'desk-button slash-manage-btn', '+ 自定义指令');
        manageBtn.type = 'button';
        manageBtn.addEventListener('pointerdown', e => {
            e.preventDefault();
            managingCustom = true;
            renderCustomManager();
        });
        foot.append(manageBtn);
        menu.append(itemsWrap, foot);
        menu.hidden = false;
    }

    editor.addEventListener('input', () => {
        selectedIdx = 0;
        updateMenu();
    });

    editor.addEventListener('keydown', e => {
        if (menu.hidden || managingCustom || !currentMatches.length) return;
        if (e.key === 'ArrowDown') {
            e.preventDefault();
            selectedIdx = (selectedIdx + 1) % currentMatches.length;
            updateMenu();
        } else if (e.key === 'ArrowUp') {
            e.preventDefault();
            selectedIdx = (selectedIdx - 1 + currentMatches.length) % currentMatches.length;
            updateMenu();
        } else if (e.key === 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            hideMenu();
        } else if ((e.key === 'Enter' && !e.shiftKey && !e.isComposing) || e.key === 'Tab') {
            const parsed = parseQuery();
            const chosen = currentMatches[selectedIdx];
            if (chosen && parsed) {
                e.preventDefault();
                e.stopImmediatePropagation();
                executeItem(chosen, parsed.argPart);
            }
        }
    }, true);

    document.addEventListener('pointerdown', e => {
        if (!menu.hidden && !menu.contains(e.target) && e.target !== editor) hideMenu();
    });

    document.addEventListener('tetra-settings-loaded', ({ detail }) => {
        const remote = detail?.settings?.customCommands;
        if (Array.isArray(remote) && remote.length > 0) {
            saveCustomCommands(remote, false);
        } else {
            const local = loadCustomCommands();
            if (local.length > 0 && typeof desktop.savePreferences === 'function') {
                void desktop.savePreferences({ customCommands: local });
            }
        }
    });

    window.tetraCommands = {
        openManager() { managingCustom = true; renderCustomManager(); },
        list: allCommands
    };
})();
