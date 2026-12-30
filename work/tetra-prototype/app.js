(() => {
  'use strict';

  const agents = [
    { id: 'gemini', name: '哈基米', provider: 'Gemini', color: '#b794ff', role: '总指挥', workRole: '总指挥拆解与汇总', avatar: '__TETRA_AVATAR_0__', portrait: '__TETRA_PORTRAIT_0__' },
    { id: 'codex', name: '大白龙', provider: 'Codex', color: '#f2f6ff', role: '主力执行', workRole: '代码实现与执行', avatar: '__TETRA_AVATAR_1__', portrait: '__TETRA_PORTRAIT_1__' },
    { id: 'dsh', name: '大肥鱼', provider: 'DSH', color: '#669bff', role: '深度分析', workRole: '深度分析与排障', avatar: '__TETRA_AVATAR_2__', portrait: '__TETRA_PORTRAIT_2__' },
    { id: 'claude', name: '大小姐', provider: 'Claude', color: '#ffa068', role: '架构审查', workRole: '架构与代码审查', avatar: '__TETRA_AVATAR_3__', portrait: '__TETRA_PORTRAIT_3__' },
  ];
  window.TetraAvatars = agents.map(agent => agent.avatar);
  window.TetraPortraits = agents.map(agent => agent.portrait);
  window.TetraMembers = Object.freeze({
    ids: Object.freeze(agents.map(a => a.id)),
    names: Object.freeze(agents.map(a => a.name)),
    providers: Object.freeze(agents.map(a => a.provider)),
    colors: Object.freeze(agents.map(a => a.color)),
    roles: Object.freeze(agents.map(a => a.role)),
    workRoles: Object.freeze(agents.map(a => a.workRole)),
    list: Object.freeze(agents.map(a => Object.freeze({ ...a }))),
    indexOf: id => agents.findIndex(a => a.id === id),
    byId: id => agents.find(a => a.id === id) ?? null
  });
  const uiText = {
    groupTitle: '四体群聊',
    modeLabel: '智能对话',
    defaultPlaceholder: '向哈基米发送任务，或 @ 指定成员…',
    directPlaceholderSuffix: '发送消息…',
    emptyMessages: '输入一条任务，或点击「演示一次派单」查看协作过程。',
    ...(window.TetraConfig ?? {})
  };
  const paths = {
    folder:'M3 7V5a2 2 0 0 1 2-2h5l2.5 3H19a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7Z M3 9h18',
    close:'M5 5l14 14M19 5 5 19',
    send:'M12 20V4M5 11l7-7 7 7',
    chat:'M20 11a8 8 0 0 1-8 8H5l-3 2 1-7a9 9 0 1 1 17-3Z M8 10h7m-7 4h4',
    list:'M10 6h11M10 12h11M10 18h11M2 6l1.5 1.5L6 4.5M2 12l1.5 1.5L6 10.5M2 18l1.5 1.5L6 16.5',
    orbit:'M5 18Q-2 20 4 14M19 6Q27 4 20 11T3 19 M20 12a8 8 0 1 1-16 0 8 8 0 1 1 16 0',
    expand:'M3 9V3h6M15 3h6v6M3 15v6h6M15 21h6v-6',
    collapse:'M9 3v6H3m18 0h-6V3M3 15h6v6m6 0v-6h6',
    play:'M7 4l14 8-14 8V4z',
    spark:'M12 2Q13 11 22 12Q13 13 12 22Q11 13 2 12Q11 11 12 2Z',
    roster:'M12 12a4 4 0 1 0-4-4 4 4 0 0 0 4 4Zm-7 8a7 7 0 0 1 14 0M18.5 6.5l1.5-1.5m0 3h2m-2-5v-2'
  };
  const byId = id => document.getElementById(id);
  const workspace = byId('workspace'), panel = byId('panel'), panelBadge = byId('panelBadge'), messages = byId('messages');
  let lastBadgeKey = '';
  const taskList = byId('taskList'), rosterView = byId('rosterView'), editor = byId('message'), composer = byId('composer');
  const agentMenu = byId('agentsMenu'), send = composer.querySelector('.send');
  const defaultMemberStates = ['总指挥','主力执行','深度分析','架构审查'];
  const memberStates = [...defaultMemberStates];
  const memberBusy = [false, false, false, false];
  const history = [];
  const tasks = [];
  let panelMode = null, recipient = null, focused = false, busy = false;

  function icon(element, name) {
    element.dataset.icon = name;
    element.innerHTML = '<svg aria-hidden="true" viewBox="0 0 24 24"><path d="' + paths[name] + '"></path></svg>';
  }
  document.querySelectorAll('i[data-icon]').forEach(element => icon(element, element.dataset.icon));

  function make(tag, className, content) {
    const element = document.createElement(tag);
    if (className) element.className = className;
    if (content !== undefined) element.textContent = content;
    return element;
  }

  function avatar(agent) {
    const image = make('img');
    image.src = agent.avatar;
    image.alt = '';
    return image;
  }

  const labels = agents.map((agent, index) => {
    const button = make('button', 'node');
    button.type = 'button';
    button.dataset.member = String(index);
    button.style.setProperty('--node-color', agent.color);
    button.setAttribute('aria-label', '打开' + agent.name + '对话');
    button.setAttribute('aria-pressed', 'false');
    button.append(make('strong', '', agent.name), make('small'));
    button.addEventListener('click', () => selectAgent(index, true));
    button.addEventListener('contextmenu', event => {
      event.preventDefault();
      document.dispatchEvent(new CustomEvent('tetra-planet-context', {
        detail: { index, x: event.clientX, y: event.clientY }
      }));
    });
    byId('nodes').append(button);
    return button;
  });
  const orbit = createTetraOrbit(byId('orbit'), labels, agents, index => selectAgent(index, true));
  document.addEventListener('tetra-orbit-flow', ({ detail }) => orbit.flash(detail));
  document.addEventListener('tetra-focus-agent', ({ detail }) => {
    if (typeof detail?.index === 'number') selectAgent(detail.index, true);
  });
  document.addEventListener('tetra-roster-updated', ({ detail }) => {
    const titles = detail?.titles;
    if (!Array.isArray(titles)) return;
    for (let i = 0; i < agents.length; i++) {
      if (typeof titles[i] === 'string' && titles[i].trim()) {
        defaultMemberStates[i] = titles[i].trim();
        agents[i].role = titles[i].trim();
        if (!memberBusy[i]) memberStates[i] = defaultMemberStates[i];
      }
    }
    renderLabels();
  });
  document.addEventListener('tetra-open-roster', () => openPanel('roster'));
  document.addEventListener('tetra-open-dot', () => {
    openPanel('dot');
    editor.focus();
  });
  document.addEventListener('tetra-member-states', ({ detail }) => {
    const counts = detail?.busyCounts;
    if (!Array.isArray(counts)) return;
    for (let i = 0; i < agents.length; i++) {
      const running = (counts[i] ?? 0) > 0;
      memberBusy[i] = running;
      memberStates[i] = running ? '执行中…' : defaultMemberStates[i];
    }
    renderLabels();
  });

  function renderLabels() {
    labels.forEach((label, index) => {
      label.lastElementChild.textContent = agents[index].provider + ' · ' + memberStates[index];
      label.setAttribute('aria-pressed', String(panelMode === 'agent' && recipient === index));
      label.classList.toggle('is-busy', memberBusy[index]);
    });
    orbit.setSelected(panelMode === 'agent' ? recipient : -1);
  }

  function selectAgent(index, zoomToPlanet = false) {
    const changed = panelMode !== 'agent' || index !== recipient;
    recipient = index;
    openPanel('agent');
    if (zoomToPlanet) orbit.focusPlanet(index);
    else if (changed) orbit.focusPlanet(-1);
  }

  function setRecipient(index) {
    if (index === null) {
      recipient = null;
      if (panelMode === 'agent') openPanel('chat');
    } else selectAgent(index);
    updateControls();
  }

  function setMenu(open) {
    agentMenu.hidden = !open;
    byId('mention').setAttribute('aria-expanded', String(open));
    if (open) agentMenu.querySelector('button').focus();
  }

  function updateControls() {
    const isDotChat = panelMode === 'dot';
    const displayingChat = panelMode === 'chat' || panelMode === 'agent' || isDotChat;
    const displayingRoster = panelMode === 'roster';
    workspace.classList.toggle('has-chat', displayingChat);
    workspace.classList.toggle('is-dot-chat', isDotChat);
    workspace.classList.toggle('has-roster', displayingRoster);
    workspace.classList.toggle('focused', focused);
    orbit.setFocused(focused);
    orbit.setReading(displayingChat || displayingRoster || editor === document.activeElement);
    panel.hidden = panelMode === null;
    messages.hidden = !displayingChat;
    taskList.hidden = panelMode !== 'tasks';
    if (rosterView) rosterView.hidden = !displayingRoster;
    composer.hidden = panelMode === 'tasks' || displayingRoster;

    const nav = [
      [byId('orbitMode'), panelMode === null],
      [byId('openChat'), displayingChat],
      [byId('openTasks'), panelMode === 'tasks'],
      [byId('openRoster'), displayingRoster]
    ];
    for (const [button, on] of nav) {
      if (!button) continue;
      button.classList.toggle('on', on);
      button.setAttribute('aria-pressed', String(on));
    }
    byId('focus').setAttribute('aria-pressed', String(focused));
    icon(byId('focus').querySelector('i'), focused ? 'collapse' : 'expand');

    const privateChat = recipient === null ? null : agents[recipient];
    const modeEl = byId('recipientLabel');
    modeEl.querySelector('span').textContent = isDotChat ? 'Dot · 桌面交接'
      : privateChat ? '@' + privateChat.name : uiText.modeLabel;
    modeEl.hidden = !isDotChat && !privateChat && Boolean(uiText.hideDefaultModeLabel);
    editor.placeholder = isDotChat ? '向 Dot 发送消息（交接到本机 ChatGPT 桌面端）…'
      : privateChat ? '向' + privateChat.name + uiText.directPlaceholderSuffix : uiText.defaultPlaceholder;
    const heading = byId('panelTitle');
    heading.firstElementChild.textContent = displayingRoster ? 'AI 娘档案与战绩'
      : isDotChat ? 'Dot'
      : panelMode === 'tasks' ? '任务记录'
      : panelMode === 'agent' ? privateChat.name : uiText.groupTitle;
    heading.lastElementChild.textContent = displayingRoster ? '四体图鉴 · 荣誉勋章'
      : isDotChat ? 'GPT 卫星 · 本机 ChatGPT 桌面交接'
      : panelMode === 'tasks' ? '本次会话'
      : panelMode === 'agent' ? privateChat.provider : '4 位成员';
    if (panelBadge) {
      const nextKey = isDotChat ? 'dot'
        : panelMode === 'agent' && privateChat ? `agent:${recipient}`
        : (panelMode === 'chat' || displayingRoster) ? 'group'
        : 'none';
      if (nextKey !== lastBadgeKey) {
        lastBadgeKey = nextKey;
        panelBadge.replaceChildren();
        if (nextKey === 'none') {
          panelBadge.hidden = true;
          delete panelBadge.dataset.kind;
        } else if (nextKey === 'dot') {
          panelBadge.hidden = false;
          panelBadge.dataset.kind = 'dot';
          panelBadge.style.setProperty('--badge-color', '#7dd3fc');
          panelBadge.append(make('span', 'dot-orb'));
        } else if (nextKey.startsWith('agent:')) {
          panelBadge.hidden = false;
          panelBadge.dataset.kind = 'agent';
          panelBadge.style.setProperty('--badge-color', privateChat.color);
          const img = avatar(privateChat);
          img.className = 'panel-badge-avatar';
          panelBadge.append(img);
        } else {
          panelBadge.hidden = false;
          panelBadge.dataset.kind = 'group';
          panelBadge.style.removeProperty('--badge-color');
          const quad = make('span', 'panel-badge-quad');
          for (const a of agents) {
            const img = avatar(a);
            img.className = 'panel-badge-mini';
            quad.append(img);
          }
          const core = make('span', 'panel-badge-core');
          core.innerHTML = '<svg aria-hidden="true" viewBox="0 0 24 24"><path d="' + paths.spark + '"></path></svg>';
          panelBadge.append(quad, core);
        }
      }
    }
    byId('runDemo').disabled = send.disabled = busy;
    renderLabels();
  }

  function isNearBottom() {
    return messages.scrollHeight - messages.scrollTop - messages.clientHeight <= 72;
  }

  const quickPrompts = [
    [
      '帮我把当前需求拆成 3 个可执行阶段与里程碑。',
      '总结最近几次任务的关键结论与下一步待办。',
      '评估这个方案的整体优先级，并安排四体分工。'
    ],
    [
      '按最小改动原则实现这个功能，并补齐单元测试。',
      '帮我排查这段报错的直接原因并给出可运行修复。',
      '重构这个模块，减少重复代码并保持兼容。'
    ],
    [
      '深挖这个异常的根因、边界条件与潜在回归风险。',
      '剖析当前架构的性能瓶颈，列出 2 个对比方案。',
      '从头梳理这条数据流的执行路径和状态一致性。'
    ],
    [
      '严格审查这次改动的安全红线、边界漏洞与可读性。',
      '检查这份模块拆分是否符合最小依赖与清晰职责。',
      '帮我润色这份技术方案与对外验收文档。'
    ]
  ];
  const defaultQuotes = [
    '「交给我统筹吧，四体同频，出发喵！」',
    '「方案我收下了，代码和测试马上落地。」',
    '「先别急着动手，让我潜到最底层看看真相～」',
    '「哼，这种边界漏洞可逃不过本小姐的眼睛。」'
  ];

  function renderEmptyState() {
    if (panelMode === 'dot') {
      const card = make('section', 'empty-agent-card');
      card.dataset.kind = 'dot';
      card.style.setProperty('--member', '#7dd3fc');

      const orbWrap = make('div', 'empty-dot-orb');
      orbWrap.append(make('span', 'dot-orb dot-orb-lg'));

      const titleRow = make('div', 'empty-agent-title');
      titleRow.append(
        make('strong', '', 'Dot'),
        make('span', 'empty-agent-role', 'GPT 卫星'),
        make('small', '', '本机 ChatGPT 桌面交接')
      );

      const quoteEl = make('p', 'empty-agent-quote', '大白龙的绕轨常驻小卫星。在下方输入消息，将直接装填草稿并交接到本机 ChatGPT 桌面端。');
      const launchBtn = make('button', 'empty-prompt-chip dot-launch-btn', '↗ 直接唤起本机 ChatGPT 桌面端');
      launchBtn.type = 'button';
      launchBtn.addEventListener('click', () => {
        document.dispatchEvent(new Event('tetra-launch-dot-app'));
      });
      const chips = make('div', 'empty-prompt-list');
      const dotPrompts = [
        '帮我整理今天的工作重点与推进清单。',
        '把下面这段想法润色成清晰可落地的方案：',
        '结合当前项目进度，给我 3 个实用的改进建议。'
      ];
      for (const text of dotPrompts) {
        const chip = make('button', 'empty-prompt-chip', text);
        chip.type = 'button';
        chip.addEventListener('click', () => {
          editor.value = text;
          editor.focus();
          editor.setSelectionRange(text.length, text.length);
        });
        chips.append(chip);
      }
      card.append(orbWrap, titleRow, quoteEl, launchBtn, chips);
      messages.append(card);
      return;
    }

    if (panelMode === 'agent' && recipient !== null && agents[recipient]) {
      const agent = agents[recipient];
      const prof = window.tetraRoster?.getProfile?.(recipient);
      const roleText = prof?.role || agent.role || defaultMemberStates[recipient];
      const quoteText = prof?.quote || defaultQuotes[recipient] || '';
      const card = make('section', 'empty-agent-card');
      card.style.setProperty('--member', agent.color);

      const artWrap = make('div', 'empty-agent-portrait');
      const img = make('img');
      img.src = agent.portrait || agent.avatar;
      img.alt = agent.name;
      artWrap.append(img);

      const titleRow = make('div', 'empty-agent-title');
      titleRow.append(
        make('strong', '', agent.name),
        make('span', 'empty-agent-role', roleText),
        make('small', '', agent.provider)
      );

      const quoteEl = make('p', 'empty-agent-quote', quoteText);
      const hintEl = make('small', 'empty-agent-hint', '点击下方快捷指令可直接装填，或直接输入你的任务：');
      const chips = make('div', 'empty-prompt-list');
      for (const text of (quickPrompts[recipient] ?? [])) {
        const chip = make('button', 'empty-prompt-chip', text);
        chip.type = 'button';
        chip.addEventListener('click', () => {
          editor.value = text;
          editor.focus();
          editor.setSelectionRange(text.length, text.length);
        });
        chips.append(chip);
      }
      card.append(artWrap, titleRow, quoteEl, hintEl, chips);
      messages.append(card);
      return;
    }

    const groupCard = make('section', 'empty-group-card');
    const quad = make('div', 'empty-group-emblem');
    for (const a of agents) {
      const img = avatar(a);
      quad.append(img);
    }
    const lead = make('p', 'empty', uiText.emptyMessages);
    const shortcuts = make('div', 'empty-group-actions');
    const actions = [
      ['✦ 四体圆桌辩论', () => window.tetraDebate?.open?.()],
      ['⚡ 编排接力流水线', () => window.tetraPipeline?.open?.()],
      ['@ 全员并行会诊', () => {
        editor.value = '@全员 ';
        editor.focus();
      }]
    ];
    for (const [label, handler] of actions) {
      const btn = make('button', 'empty-prompt-chip', label);
      btn.type = 'button';
      btn.addEventListener('click', handler);
      shortcuts.append(btn);
    }
    groupCard.append(quad, lead, shortcuts);
    messages.append(groupCard);
  }

  let historyView = '', historyLimit = 80;
  function renderMessages(forceScrollBottom = false) {
    if (messages.hidden) return;
    const hadContent = messages.childElementCount > 0;
    const prevScrollTop = messages.scrollTop;
    const stickBottom = forceScrollBottom || !hadContent || isNearBottom();
    messages.replaceChildren();
    const filter = panelMode === 'dot' ? 'dot' : (panelMode === 'agent' ? recipient : null);
    const items = typeof window.TetraMessageSource === 'function'
      ? window.TetraMessageSource(filter)
      : history.filter(item => filter === null || item.thread === filter);
    const view = JSON.stringify([window.tetraDesktop?.project?.id, filter]);
    if (view !== historyView || forceScrollBottom) historyLimit = 80;
    historyView = view;
    const offset = Math.max(0, items.length - historyLimit);
    if (offset) {
      const more = make('button', 'msg-copy history-more', '查看更早的消息（还有 ' + offset + ' 条）');
      more.type = 'button';
      more.onclick = () => {
        const bottom = messages.scrollHeight - messages.scrollTop;
        historyLimit += 80;
        renderMessages();
        messages.scrollTop = messages.scrollHeight - bottom;
      };
      messages.append(more);
    }
    for (const item of items.slice(offset)) {
      if (item.from === null) {
        const row = make('div', 'message mine');
        if (item.to) {
          const toIdx = typeof item.toAgent === 'number' ? item.toAgent : agents.findIndex(a => a.name === item.to);
          const tag = make('small', 'handoff-recipient', '交给 ' + item.to);
          if (item.toAgent === 'dot') tag.style.setProperty('--handoff-color', '#7dd3fc');
          else if (toIdx >= 0 && agents[toIdx]) tag.style.setProperty('--handoff-color', agents[toIdx].color);
          row.append(tag);
        }
        row.append(make('p', '', item.text));
        messages.append(row);
        continue;
      }
      const isDot = item.from === 'dot';
      const agent = isDot ? { name: 'Dot', provider: 'ChatGPT 桌面端', color: '#7dd3fc' } : agents[item.from];
      const row = make('div', 'message');
      row.style.setProperty('--member', agent.color);
      if (item.streaming) {
        row.classList.add('is-streaming');
        if (item.runId) row.dataset.runId = item.runId;
      }
      if (isDot) {
        const dotAva = make('span', 'dot-msg-avatar');
        dotAva.append(make('span', 'dot-orb'));
        row.append(dotAva);
      } else {
        row.append(avatar(agent));
      }
      const body = make('div', 'body');
      const speaker = make('div', 'speaker');
      speaker.append(make('strong', '', agent.name), make('small', '', agent.provider));
      if (typeof item.durationMs === 'number' && item.durationMs > 0) {
        speaker.append(make('small', 'msg-duration', `${(item.durationMs / 1000).toFixed(1)}s`));
      }
      if (item.worktreeBranch) {
        const wtTag = make('span', 'msg-branch', item.worktreeBranch);
        wtTag.title = item.worktreePath || item.worktreeBranch;
        speaker.append(wtTag);
      }
      if (item.failed) {
        row.classList.add('is-error');
        if (item.cliState) row.dataset.state = item.cliState;
      }
      const msgActions = make('div', 'msg-actions');
      if (item.worktreePath && typeof window.TetraOnOpenWorktree === 'function') {
        const diffBtn = make('button', 'msg-copy msg-diff', '查看 Diff');
        diffBtn.type = 'button';
        diffBtn.title = `切换到隔离分支 ${item.worktreeBranch || ''} 查看真实代码改动`;
        diffBtn.addEventListener('click', () => window.TetraOnOpenWorktree(item.worktreePath));
        msgActions.append(diffBtn);
      }
      if (item.failed && typeof window.TetraOnRetry === 'function') {
        const retryBtn = make('button', 'msg-copy msg-retry', '↻ 重试');
        retryBtn.type = 'button';
        retryBtn.title = '立即使用相同任务重新执行该成员 CLI';
        retryBtn.addEventListener('click', () => window.TetraOnRetry(item));
        msgActions.append(retryBtn);
      }
      if (!isDot && typeof window.TetraOnRelay === 'function' && !item.streaming && !item.failed && item.text) {
        const nextIdx = [2, 3, 1, 0][item.from] ?? 0;
        const relayBtn = make('button', 'msg-copy msg-relay', `转交${agents[nextIdx].name} ▸`);
        relayBtn.type = 'button';
        relayBtn.title = `基于此回复装填接力任务给${agents[nextIdx].name}（确认后再派发）`;
        relayBtn.addEventListener('click', () => window.TetraOnRelay(item, nextIdx));
        msgActions.append(relayBtn);
      }
      if (window.TetraMarkdown?.copy && item.text) {
        const copyBtn = make('button', 'msg-copy', '复制');
        copyBtn.type = 'button';
        copyBtn.title = '复制回复原文';
        copyBtn.addEventListener('click', () => {
          const latestText = row.dataset.streamText ?? item.text;
          void window.TetraMarkdown.copy(latestText, copyBtn, '复制');
        });
        msgActions.append(copyBtn);
      }
      if (msgActions.hasChildNodes()) speaker.append(msgActions);
      const content = make('div', 'md-body');
      if (window.TetraMarkdown?.render) content.append(window.TetraMarkdown.render(item.text));
      else content.append(make('p', '', item.text));
      body.append(speaker, content);
      if (item.error) body.append(make('div', 'msg-error-note', item.error));
      row.append(body);
      messages.append(row);
    }
    if (!items.length) {
      renderEmptyState();
    }
    messages.scrollTop = stickBottom ? messages.scrollHeight : prevScrollTop;
  }

  function applyStreamPatch(entries) {
    if (messages.hidden || !Array.isArray(entries) || !entries.length) return;
    const stickBottom = isNearBottom();
    let needsFullRender = false;
    for (const { runId, text } of entries) {
      let targetRow = null;
      for (const child of messages.children) {
        if (child.dataset?.runId === runId) { targetRow = child; break; }
      }
      if (!targetRow) { needsFullRender = true; continue; }
      targetRow.dataset.streamText = text;
      const mdBody = targetRow.querySelector('.md-body');
      if (!mdBody) continue;
      mdBody.replaceChildren(
        window.TetraMarkdown?.render ? window.TetraMarkdown.render(text) : make('p', '', text)
      );
    }
    if (needsFullRender) renderMessages(stickBottom);
    else if (stickBottom) messages.scrollTop = messages.scrollHeight;
  }

  function renderTasks() {
    if (taskList.hidden) return;
    taskList.replaceChildren();
    for (const task of tasks.toReversed()) {
      const card = make('article', 'task-row');
      card.append(make('b', '', task.status), make('p', '', task.text));
      taskList.append(card);
    }
    if (!tasks.length) taskList.append(make('p', 'empty', '本次会话还没有任务。'));
  }

  function openPanel(mode) {
    panelMode = mode;
    if (mode !== 'agent') recipient = null;
    if (!mode) focused = false;
    updateControls();
    if (mode !== 'agent') orbit.focusPlanet(-1);
    renderMessages(true);
    renderTasks();
    if (mode === 'roster') document.dispatchEvent(new Event('tetra-roster-open'));
  }

  function addMessage(from, text, thread) {
    history.push({ from, text, thread });
    renderMessages();
  }

  const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
  function telemetry(value) {
    byId('status').textContent = value;
  }

  async function startTask(text, target) {
    if (uiText.disableSimulation || busy || !text) return;
    busy = true;
    if (target === null) openPanel('chat');
    else selectAgent(target);
    const task = { text, status: '模拟运行中' };
    tasks.push(task);
    addMessage(null, text, target);
    renderTasks();
    telemetry('任务已进入模拟队列');

    try {
      if (target !== null) {
        memberStates[target] = agents[target].role + '中';
        if (target !== 0) orbit.setActive({ from: 0, to: target });
        updateControls();
        await wait(680);
        addMessage(target, [
          '收到，任务已经记在这次会话里。这里展示的是总指挥的接单流程。',
          '收到，开始演示执行与回执。真实文件和本地项目保持原样。',
          '收到。这条消息展示大肥鱼独立接收分析任务时的状态。',
          '收到。这条消息展示大小姐独立接收审查任务时的状态。'
        ][target], target);
      } else {
        const handoffs = [
          [2, '分析中', '大肥鱼先检查运动轨迹，随后由大白龙调整镜头，最后请大小姐审查节奏。', '发现第 328 到 342 帧的摄影机路径靠近右侧箱壁。'],
          [1, '执行中', '', '已在演示记录里调整轨迹，预览任务进入队列。'],
          [3, '审查中', '', '出箱前压低机位，可以让光线铺满画面的时刻更鲜明。']
        ];
        for (const [to, state, instruction, answer] of handoffs) {
          if (instruction) addMessage(0, '模拟派单｜' + instruction, null);
          memberStates[to] = state;
          orbit.setActive({ from: 0, to });
          renderLabels();
          await wait(1040);
          addMessage(to, answer, null);
          memberStates[to] = '已回执';
          orbit.setActive({ from: to, to: 0 });
          renderLabels();
          await wait(550);
        }
        addMessage(0, '三条回执已收到，本次模拟任务结束。', null);
      }
      task.status = '模拟已完成';
      telemetry('模拟任务已完成');
    } finally {
      busy = false;
      orbit.setActive(null);
      memberStates.splice(0, 4, ...defaultMemberStates);
      updateControls();
      renderTasks();
    }
  }

  const autoButton = make('button', '', uiText.modeLabel);
  autoButton.type = 'button';
  autoButton.addEventListener('click', () => { setRecipient(null); setMenu(false); editor.focus(); });
  agentMenu.append(autoButton);
  agents.forEach((agent, index) => {
    const item = make('button');
    item.type = 'button';
    item.append(avatar(agent), make('span', '', agent.name));
    item.addEventListener('click', () => { setRecipient(index); setMenu(false); editor.focus(); });
    agentMenu.append(item);
  });
  document.querySelector('.brand').addEventListener('click', event => {
    event.preventDefault();
    openPanel(null);
  });
  byId('orbitMode').onclick = () => openPanel(null);
  byId('openChat').onclick = () => openPanel('chat');
  document.addEventListener('tetra-handoffs-changed', () => renderMessages(false));
  document.addEventListener('tetra-stream-patch', ({ detail }) => applyStreamPatch(detail?.entries));
  byId('openTasks').onclick = () => openPanel('tasks');
  if (byId('openRoster')) byId('openRoster').onclick = () => openPanel('roster');
  byId('closePanel').onclick = () => { openPanel(null); byId('orbitMode').focus(); };
  byId('mention').onclick = () => setMenu(agentMenu.hidden);
  byId('focus').onclick = () => { focused = !focused; updateControls(); };
  byId('runDemo').onclick = () => { void startTask('检查集装箱之间的摄影机穿越镜头。', null); };
  byId('fullscreen').onclick = async () => {
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await workspace.requestFullscreen();
    } catch {
      telemetry('这个浏览器未允许进入全屏');
    }
  };
  document.addEventListener('fullscreenchange', () => {
    icon(byId('fullscreen').querySelector('i'), document.fullscreenElement ? 'collapse' : 'expand');
    byId('fullscreen').title = document.fullscreenElement ? '退出全屏' : '全屏';
    byId('fullscreen').setAttribute('aria-label', byId('fullscreen').title);
  });
  editor.addEventListener('focus', () => orbit.setReading(true));
  editor.addEventListener('blur', () => orbit.setReading(panelMode === 'chat' || panelMode === 'agent'));
  editor.addEventListener('keydown', e => {
    if (e.key === 'Enter' && !e.isComposing && !e.shiftKey) {
      e.preventDefault();
      composer.requestSubmit();
    }
  });
  composer.addEventListener('submit', e => {
    e.preventDefault();
    const value = editor.value.trim();
    if (!value || busy) return;
    const mention = agents.findIndex(agent => value.startsWith('@' + agent.name) || value.toLowerCase().startsWith('@' + agent.provider.toLowerCase() + ' '));
    const target = mention >= 0 ? mention : recipient;
    editor.value = '';
    setMenu(false);
    void startTask(value, target);
  });
  document.addEventListener('pointerdown', e => {
    if (!agentMenu.hidden && !e.target.closest('.recipient')) setMenu(false);
  });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    if (!agentMenu.hidden) {
      setMenu(false);
      byId('mention').focus();
    } else if (panelMode) openPanel(null);
  });
  updateControls();
})();

