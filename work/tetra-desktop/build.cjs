const fs = require('node:fs');
const path = require('node:path');
const { buildHtml } = require('../tetra-prototype/build.cjs');

const csproj = fs.readFileSync(path.join(__dirname, 'TETRA.csproj'), 'utf8');
const versionMatch = /<Version>([^<]+)<\/Version>/i.exec(csproj);
const appVersion = versionMatch ? versionMatch[1].trim() : '0.0.0';
const policy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' data:; base-uri 'none'; form-action 'none'; object-src 'none'";
const desktopConfig = {
    version: appVersion,
    disableSimulation: true,
    hideDefaultModeLabel: true,
    groupTitle: '交接与回执',
    modeLabel: 'CLI 直连',
    defaultPlaceholder: '向哈基米派发任务，或 @ 指定成员…',
    directPlaceholderSuffix: '派发任务…',
    emptyMessages: '输入任务后将通过本机 CLI 自动执行并返回回执，也可随时切换到桌面 App 交接。'
};

const composerTools = `
      <select class="desk-mini-select" id="executionMode" aria-label="执行方式" title="选择本机 CLI 自动执行或桌面 App 交接">
        <option value="cli" selected>CLI 直连</option>
        <option value="app">桌面 App</option>
      </select>
      <select class="desk-mini-select" id="cliPermission" aria-label="CLI 权限档位" title="默认只读分析，切到工作区写入需确认">
        <option value="readonly" selected>只读</option>
        <option value="write">写入</option>
      </select>
      <label class="desk-check" title="自动附带当前项目的目录路径、Git 分支与改动文件摘要">
        <input type="checkbox" id="includeContext">
        <span>上下文</span>
      </label>
      <div class="composer-hub">
        <button class="desk-button desk-subtle composer-hub-btn" id="composerHubBtn" type="button" aria-haspopup="true" aria-expanded="false" aria-controls="composerHubMenu" title="协作玩法与会话选项（接力流水线、隔离竞技台、圆桌辩论、斜杠指令）">
          <span class="hub-spark" aria-hidden="true">✦</span>
          <span class="hub-label">协作玩法</span>
          <span class="hub-badge" id="composerHubBadge" hidden></span>
          <span class="hub-caret" aria-hidden="true">▾</span>
        </button>
        <div class="composer-hub-menu" id="composerHubMenu" role="menu" aria-label="协作玩法与会话选项" hidden>
          <div class="hub-group-title">协作玩法</div>
          <button class="hub-item" id="openDevelopment" type="button" role="menuitem">开发计划 <span id="devBadge"></span></button>
          <button class="hub-item" id="openPipeline" type="button" role="menuitem" title="配置多成员次序、每步指令、自动/手动交接与完整上下文接力流水线">接力流水线</button>
          <button class="hub-item" id="openArena" type="button" role="menuitem" title="打开隔离竞技台：统一测试、并排 Diff、指定评审、用户确认采纳、安全回滚与清理">竞技台</button>
          <button class="hub-item" id="openDebate" type="button" role="menuitem" title="发起四体圆桌辩论与投票裁决（或输入 /debate）">圆桌辩论</button>
          <button class="hub-item" id="openSlashPalette" type="button" role="menuitem" title="呼出斜杠快捷指令面板（/review、/fix、/arena、/debate 等）">斜杠指令 /</button>
          <div class="hub-divider" id="hubOptionsDivider"></div>
          <div class="hub-group-title" id="hubOptionsTitle">会话与竞技</div>
          <label class="hub-check" title="多成员并行派单时自动为每位成员开独立 Git Worktree 分支，互不冲突且可直接对比代码 Diff">
            <input type="checkbox" id="arenaWorktrees">
            <span>隔离竞技（多分支并行）</span>
          </label>
          <label class="hub-check" title="优先复用 CLI 原生会话缓存续聊，不支持时自动附带近期问答摘要">
            <input type="checkbox" id="includeHistory" checked>
            <span>延续对话（复用会话）</span>
          </label>
          <button class="hub-item hub-item-reset" id="resetSession" type="button" role="menuitem" title="清除当前原生会话 ID，下一条将以全新上下文开始" hidden>开启新会话</button>
        </div>
      </div>
      <button class="desk-button desk-danger" id="cancelCliRun" type="button" hidden>中止</button>`;

const dialog = `
<dialog class="desktop-dialog" id="connections" aria-labelledby="connectionsTitle">
  <header class="desktop-header"><h2 id="connectionsTitle">桌面连接</h2><span class="desk-version">v${appVersion}</span><span class="spacer"></span>
    <button class="desk-button" type="button" id="pingAllCli" title="向各 CLI 发出只读请求，可能消耗账号额度">测试全部 CLI</button>
    <button class="desk-button" type="button" id="rescan">重新检测</button>
    <button class="desk-button" type="button" id="closeConnections">关闭</button>
  </header>
  <div class="desktop-body">
    <p>支持「本机 CLI 直连」（自动执行、流式输出并录入回执，默认只读分析）与「桌面 App 交接」双模式。「测连通」将发送极短只读探活指令验证账号与网络。</p>
    <div class="git-actions">
      <label><input type="checkbox" id="autoUpdateCheck"> 启动时检查稳定版（每天最多一次）</label>
      <button type="button" class="desk-button" id="checkStable">检查更新</button>
      <button type="button" class="desk-button" id="getStable" hidden>下载并校验</button>
      <small id="stableInfo" role="status"></small>
    </div>
    <details id="resourceCenter"><summary>资源中心 · 用量、成本与预算</summary>
      <p>本机近七天记录包含其他客户端会话。金额按公开费率估算，不代表订阅或第三方账单。缺失数据不计入汇总。</p>
      <label>七日预算 USD <input id="costBudget" type="number" class="desk-field" min="0" step="0.01" placeholder="不设上限"></label>
      <button class="desk-button" type="button" id="refreshCosts">刷新估算</button>
      <div id="costRows"></div><p id="costSummary" role="status"></p>
    </details>
    <div class="cli-settings-bar">
      <label class="cli-timeout-label" for="cliTimeoutInput">CLI 超时（秒）</label>
      <input class="desk-field cli-timeout-input" id="cliTimeoutInput" type="number" min="30" max="600" step="10" value="180" aria-label="CLI 执行超时秒数">
      <button class="desk-button" type="button" id="saveCliSettings">保存设置</button>
      <span id="connectionSettingsStatus" class="cli-settings-status" role="status"></span>
    </div>
    <div class="connection-list" id="connectionList"></div>
  </div>
</dialog>
<dialog class="desktop-dialog project-dialog" id="projectDialog" aria-labelledby="projectTitle">
  <header class="desktop-header"><h2 id="projectTitle">项目与任务</h2><span class="spacer"></span>
    <button class="desk-button" type="button" id="exportWorkspace">导出备份</button>
    <button class="desk-button" type="button" id="importWorkspace">导入备份</button>
    <button class="desk-button" type="button" id="closeProjects">关闭</button>
  </header>
  <div class="desktop-body">
    <div class="project-controls">
      <select class="desk-field" id="projectSelect" aria-label="切换项目"></select>
      <button class="desk-button" type="button" id="newProject">新建项目</button>
      <button class="desk-button" type="button" id="renameProject">重命名</button>
      <button class="desk-button desk-danger" type="button" id="deleteProject" hidden>删除</button>
    </div>
    <form id="projectForm" class="project-controls" data-mode="create" hidden>
      <input class="desk-field" id="projectName" aria-label="项目名称" placeholder="项目名称" maxlength="60" required>
      <button class="desk-button" type="submit" id="projectFormSubmit">创建</button>
      <button class="desk-button" type="button" id="cancelProject">取消</button>
    </form>
    <div class="project-folder">
      <span id="projectFolderPath">尚未关联文件夹</span>
      <button class="desk-button" type="button" id="chooseProjectFolder">关联文件夹</button>
      <button class="desk-button" type="button" id="mediaInfo">素材参数</button><button class="desk-button" type="button" id="openCodeDesk">开发工作台</button><button class="desk-button" type="button" id="openProjectFolder" hidden>打开文件夹</button>
    </div>
    <small id="workspaceCapacity" role="status"></small>
    <p id="projectStatus" class="project-status" role="status"></p>
    <nav class="project-tabs" aria-label="项目视图">
      <button id="projectTasksTab" type="button" aria-controls="projectTasks" aria-pressed="true">任务交接</button>
      <button id="projectGitTab" type="button" aria-controls="projectGit" aria-pressed="false">Git 与 Worktree</button>
      <button id="projectRulesTab" type="button" aria-controls="projectRules" aria-pressed="false">规则与 MCP</button>
    </nav>
    <section id="projectTasks" aria-label="任务交接">
      <div class="records-header">
        <button class="desk-button" id="openTaskCenter" type="button">任务中心 ↗</button><h3>任务交接记录 <span id="recordsCount" class="records-count"></span></h3>
        <div class="records-filters">
          <input class="desk-field records-search" id="recordSearch" type="search" aria-label="搜索交接记录" placeholder="搜索任务或回执…">
          <select class="desk-field records-agent" id="recordAgentFilter" aria-label="按成员筛选">
            <option value="">全部成员</option>
            <option value="gemini">哈基米</option>
            <option value="codex">大白龙</option>
            <option value="dsh">大肥鱼</option>
            <option value="claude">大小姐</option>
          </select>
        </div>
      </div>
      <div id="recordsList"></div>
    </section>
    <section id="projectGit" aria-label="Git 与 Worktree" hidden>
      <div class="git-toolbar">
        <span id="gitSummary">正在读取 Git 状态…</span>
        <button id="gitRefresh" class="desk-button" type="button">刷新</button>
      </div>
      <p id="gitNotice" class="project-status" role="status"></p>
      <details id="remoteTools"><summary>远程同步与提交历史</summary>
        <div class="git-actions">
          <button class="desk-button" data-remote="history">提交历史与冲突</button>
          <button class="desk-button" data-remote="fetch">Fetch</button>
          <button class="desk-button" data-remote="pull">Pull · 仅快进</button>
          <button class="desk-button" data-remote="push">Push</button>
          <button class="desk-button" data-remote="pr">复制 PR 比较链接</button>
          <button class="desk-button" id="resolveInEditor">打开冲突编辑器</button>
        </div>
        <pre id="remoteOutput" style="white-space:pre-wrap;max-height:170px;overflow:auto"></pre>
      </details>
      <div class="git-layout" id="gitDetails" hidden>
        <fieldset id="gitControls" class="git-controls" aria-label="分支与 Worktree 管理">
          <div class="git-group">
            <label for="gitWorktree">工作区</label>
            <select id="gitWorktree" class="desk-field"></select>
            <small id="gitWorktreePath" class="git-path"></small>
            <div class="git-actions">
              <button id="gitOpenWorktree" class="desk-button" type="button">打开目录</button>
              <button id="gitRemoveWorktree" class="desk-button" type="button" hidden>移除 Worktree</button>
            </div>
          </div>
          <div class="git-group">
            <label for="gitBranch">本地分支</label>
            <select id="gitBranch" class="desk-field"></select>
            <div class="git-actions">
              <button id="gitSwitch" class="desk-button" type="button">切换</button>
              <button id="gitDeleteBranch" class="desk-button" type="button">删除已合并分支</button>
            </div>
            <input id="gitBranchName" class="desk-field" maxlength="120" aria-label="新分支名称" placeholder="新分支名称">
            <div class="git-actions">
              <button id="gitCreateBranch" class="desk-button" type="button">从当前 HEAD 创建</button>
              <button id="gitRenameBranch" class="desk-button" type="button">重命名所选分支</button>
            </div>
          </div>
          <div class="git-group">
            <label for="gitCommitMessage">本地提交</label>
            <div class="git-actions">
              <button id="gitStageAll" class="desk-button" type="button">暂存全部</button>
              <button id="gitUnstageAll" class="desk-button" type="button">取消全部暂存</button>
            </div>
            <input id="gitCommitMessage" class="desk-field" maxlength="1000" aria-label="提交说明" placeholder="输入提交说明（仅本地提交）">
            <div class="git-actions">
              <button id="gitCommit" class="desk-button" type="button">本地提交</button>
            </div>
          </div>
          <details class="git-group" id="gitWorktreeForm">
            <summary>新建 Worktree</summary>
            <label for="gitBase">基准分支</label>
            <select id="gitBase" class="desk-field"></select>
            <input id="gitWorktreeBranch" class="desk-field" maxlength="120" aria-label="Worktree 新分支名称" placeholder="新分支名（留空则使用现有分支）">
            <input id="gitWorktreeName" class="desk-field" maxlength="120" aria-label="Worktree 文件夹名称" placeholder="新文件夹名称">
            <div class="git-actions">
              <button id="gitChooseParent" class="desk-button" type="button">选择上级目录</button>
              <button id="gitAddWorktree" class="desk-button" type="button">创建 Worktree</button>
            </div>
            <small id="gitParent" class="git-path">未选择上级目录</small>
          </details>
        </fieldset>
        <div class="git-review">
          <div class="git-review-head"><strong>代码差异</strong><span id="gitChangeCount"></span></div>
          <select id="gitCompareBase" class="desk-field" aria-label="差异比较基准" title="分支比较从共同提交开始，显示当前分支已提交的改动"></select>
          <ul id="gitFiles" aria-label="变更文件"></ul>
          <div class="git-diff-header">
            <span id="gitDiffName"></span>
            <div class="git-diff-actions">
              <button id="gitStageFile" class="desk-button" type="button" hidden>暂存</button>
              <button id="gitUnstageFile" class="desk-button" type="button" hidden>取消暂存</button>
              <select id="gitDiffMode" class="desk-field" aria-label="差异类型" hidden></select>
            </div>
          </div>
          <pre id="gitDiff" tabindex="0" aria-label="代码差异内容">选择一个变更文件。</pre>
        </div>
      </div>
    </section>
    <section id="projectRules" aria-label="规则与 MCP" hidden>
      <div class="rules-section">
        <div class="rules-head">
          <div>
            <h3>四体共享项目规则</h3>
            <p id="rulesStatus" class="rules-sub">正在读取当前项目规则文件…</p>
          </div>
          <div class="rules-head-actions">
            <button id="rulesRefresh" class="desk-button" type="button">重新读取</button>
            <button id="rulesSyncBtn" class="desk-button" type="button">一键同步规则</button>
          </div>
        </div>
        <div id="ruleFilesBar" class="rule-files-bar"></div>
        <div class="rule-targets">
          <span>同步写入目标：</span>
          <label class="desk-check"><input type="checkbox" class="rule-target-check" value="AGENTS.md" checked><span>AGENTS.md</span></label>
          <label class="desk-check"><input type="checkbox" class="rule-target-check" value="CLAUDE.md" checked><span>CLAUDE.md</span></label>
          <label class="desk-check"><input type="checkbox" class="rule-target-check" value="GEMINI.md" checked><span>GEMINI.md</span></label>
        </div>
        <textarea id="rulesEditor" class="rules-editor" rows="8" maxlength="256000" placeholder="在此维护项目架构约束、代码风格、构建命令等共享规范，点击「一键同步规则」同时写入三份规范文件（覆盖前自动在本地备份原文件）。"></textarea>
      </div>
      <div class="rules-section">
        <div class="rules-head">
          <div>
            <h3>四体本机 MCP Server 巡检</h3>
            <p class="rules-sub">只读脱敏展示各成员已挂载的 MCP 入口（绝不读取或展示环境变量与密钥）。</p>
          </div>
          <button id="mcpRefresh" class="desk-button" type="button">刷新 MCP</button>
        </div>
        <div id="mcpGrid" class="mcp-grid"></div>
      </div>
    </section>
  </div>
</dialog>
<dialog class="desktop-dialog pipeline-dialog" id="pipelineDialog" aria-labelledby="pipelineTitle">
  <header class="desktop-header">
    <h2 id="pipelineTitle">多成员接力流水线</h2>
    <span class="spacer"></span>
    <button class="desk-button" type="button" id="planFromPipeline">拆解任务</button>
    <button class="desk-button" type="button" id="closePipeline">关闭</button>
  </header>
  <div class="desktop-body">
    <div class="pipeline-top-bar">
      <textarea class="rules-editor pipeline-task-input" id="pipelineTask" rows="2" maxlength="4000" aria-label="流水线总任务" placeholder="输入整条接力流水线的总任务目标…"></textarea>
      <div class="pipeline-controls-row">
        <label class="pipeline-mode-label" for="pipelineHandoffMode">交接方式</label>
        <select class="desk-field pipeline-handoff-select" id="pipelineHandoffMode" aria-label="交接方式">
          <option value="auto">自动交接（完成后自动推进下一棒）</option>
          <option value="manual">手动交接（每步完成后停下确认再推进）</option>
        </select>
        <div class="pipeline-presets">
          <button class="desk-button" type="button" id="autoTeam">智能编队</button>
          <button class="desk-button pipeline-preset-btn" type="button" data-preset="closedLoop" title="大白龙实现，TETRA 运行测试，大小姐只读审查">自动开发闭环</button>
          <button class="desk-button pipeline-preset-btn" type="button" data-preset="four">四体接力</button>
          <button class="desk-button pipeline-preset-btn" type="button" data-preset="devReview">实现+审查</button>
          <button class="desk-button pipeline-preset-btn" type="button" data-preset="debugFix">排障+修复+审查</button>
        </div>
      </div>
      <small id="pipelineExecHint" class="rules-sub"></small>
      <section class="workflow-checks" id="workflowChecks" aria-label="项目测试与验收">
        <div class="check-toolbar">
          <label class="check-switch"><input type="checkbox" id="pipelineCheckEnabled"> 自动验收</label>
          <span id="pipelineCheckHint">每次写入后运行项目测试，通过后继续交接</span>
          <button class="desk-button" id="standaloneOpen" type="button" aria-expanded="false" aria-controls="standalonePanel">独立测试</button>
        </div>
        <div class="check-settings" id="pipelineCheckSettings" hidden>
          <label>项目测试命令<input id="pipelineCheckCommand" class="desk-field" type="text" maxlength="800" spellcheck="false" placeholder="例如 npm test 或 node tests/run.cjs"></label>
          <label>超时（秒）<input id="pipelineCheckTimeout" class="desk-field" type="number" min="5" max="300" step="1" value="90"></label>
          <div class="loop-options">
            <label class="check-switch"><input type="checkbox" id="pipelineAutoRework"> 自动返工</label>
            <span>测试失败或只读审查退回时，交还实现者修复并重测</span>
          </div>
          <label class="loop-limit">返工上限（次）<input id="pipelineReworkLimit" class="desk-field" type="number" min="1" max="5" step="1" value="2" disabled></label>
        </div>
        <div class="standalone-panel" id="standalonePanel" hidden>
          <div class="check-toolbar">
            <button class="desk-button" type="button" id="standaloneStart">运行测试</button>
            <button class="desk-button desk-danger" type="button" id="standaloneStop" hidden>停止</button>
            <span id="standaloneStatus" role="status">本机执行，不调用 AI，不改变成员权限</span>
          </div>
          <div id="standaloneResults"></div>
        </div>
      </section>
    </div>
    <section class="pipeline-config-section" aria-label="步骤编排">
      <div class="pipeline-section-head">
        <h3>成员次序与每步指令</h3>
        <button class="desk-button" type="button" id="pipelineAddStep">+ 添加步骤</button>
      </div>
      <div class="git-actions">
        <input id="flowName" class="desk-field" placeholder="项目模板名" maxlength="36">
        <button class="desk-button" type="button" id="saveFlow">保存模板</button>
        <select id="flowTemplates" class="desk-field" aria-label="项目模板"></select>
        <button class="desk-button" type="button" id="loadFlow">载入</button>
        <button class="desk-button" type="button" id="deleteFlow">删除</button>
      </div>
      <div id="flowGraph" aria-label="拖动步骤调整顺序"></div>
      <div id="pipelineStepsConfig" class="pipeline-steps-config"></div>
      <div class="pipeline-main-actions">
        <button class="desk-button pipeline-start-btn" type="button" id="pipelineStart">开始流水线</button>
        <button class="desk-button desk-danger" type="button" id="pipelineCancel" hidden>取消流水线</button>
        <button class="desk-button" type="button" id="pipelineReset" hidden>重置状态</button>
        <span id="pipelineStatus" class="project-status" role="status"></span>
      </div>
    </section>
    <section id="pipelineRunPanel" class="pipeline-run-panel" aria-label="执行进度与交接" hidden></section>
  </div>
</dialog>
<dialog class="desktop-dialog arena-dialog" id="arenaDialog" aria-labelledby="arenaTitle">
  <header class="desktop-header">
    <h2 id="arenaTitle">隔离竞技台</h2>
    <select class="desk-field arena-select" id="arenaSelect" aria-label="选择隔离竞技场次"></select>
    <span class="spacer"></span>
    <button class="desk-button" type="button" id="closeArena">关闭</button>
  </header>
  <div class="desktop-body">
    <p id="arenaStatus" class="project-status" role="status"></p>
    <p id="arenaEmpty" class="desk-empty">当前项目还没有隔离竞技场次。关联 Git 仓库后勾选底部「隔离竞技」并向 2 位以上成员派单，即可自动创建多 Worktree 竞技场。</p>
    <div id="arenaBody" class="arena-body" hidden>
      <div id="arenaSummary" class="arena-summary"></div>
      <div id="arenaAdoptionBar" class="arena-adoption-bar" hidden></div>

      <section class="arena-section" aria-label="参赛成员与统一测试">
        <div class="arena-section-head">
          <h3>参赛槽位与统一测试</h3>
          <div class="arena-test-bar">
            <input class="desk-field arena-test-input" id="arenaTestCommand" type="text" maxlength="800" aria-label="统一测试命令" placeholder="输入统一测试命令（如 dotnet test 或 npm test）">
            <button class="desk-button pipeline-start-btn" type="button" id="arenaRunTestsBtn">统一运行测试</button>
            <button class="desk-button" type="button" id="arenaRefreshDiffBtn">刷新并排 Diff</button>
          </div>
        </div>
        <div class="arena-adopt-options">
          <label class="desk-check" title="勾选后采纳方案会自动创建一条本地提交并支持一键安全回滚；取消勾选则仅将补丁应用到工作区暂不提交，方便你先手工审查">
            <input type="checkbox" id="arenaAutoCommit" checked>
            <span>采纳后自动提交（支持一键回滚）</span>
          </label>
        </div>
        <div id="arenaSlotsGrid" class="arena-slots-grid"></div>
      </section>

      <section class="arena-section" aria-label="并排代码 Diff 对比">
        <div class="arena-section-head">
          <h3>并排代码 Diff 对比</h3>
          <div class="arena-diff-controls">
            <select class="desk-field" id="arenaLeftAgent" aria-label="左侧对比成员"></select>
            <span class="arena-vs">VS</span>
            <select class="desk-field" id="arenaRightAgent" aria-label="右侧对比成员"></select>
            <select class="desk-field" id="arenaDiffFile" aria-label="按变更文件筛选"></select>
          </div>
        </div>
        <div id="arenaCompareGrid" class="arena-compare-grid">
          <div class="arena-diff-pane">
            <div id="arenaLeftDiffHead" class="arena-diff-head"></div>
            <pre id="arenaLeftDiff" class="arena-diff-pre" tabindex="0">点击「刷新并排 Diff」读取代码差异。</pre>
          </div>
          <div class="arena-diff-pane">
            <div id="arenaRightDiffHead" class="arena-diff-head"></div>
            <pre id="arenaRightDiff" class="arena-diff-pre" tabindex="0">点击「刷新并排 Diff」读取代码差异。</pre>
          </div>
        </div>
      </section>

      <section class="arena-section" aria-label="指定成员评审">
        <div class="arena-section-head">
          <h3>指定成员评审</h3>
          <div class="arena-review-controls">
            <select class="desk-field" id="arenaReviewer" aria-label="指定评审成员">
              <option value="claude">大小姐 (Claude)</option>
              <option value="gemini">哈基米 (Gemini)</option>
              <option value="codex">大白龙 (Codex)</option>
              <option value="dsh">大肥鱼 (DSH)</option>
            </select>
            <input class="desk-field arena-review-focus" id="arenaReviewFocus" type="text" maxlength="500" aria-label="评审关注重点" placeholder="可选：补充评审关注点（如边界风险、代码最小改动）">
            <button class="desk-button pipeline-start-btn" type="button" id="arenaRunReviewBtn">发起指定评审</button>
          </div>
        </div>
        <div id="arenaReviewOutput" class="arena-review-output"></div>
      </section>

      <section class="arena-section arena-cleanup-bar" aria-label="安全清理">
        <label class="desk-check" title="默认仅清理干净的竞技 Worktree 与已合并分支；勾选后允许强制清理本次竞技的废弃改动（严格限定在 tetra/arena-* 隔离目录与分支）">
          <input type="checkbox" id="arenaForceCleanup">
          <span>同时清理废弃的未提交竞技改动（仅限本次 tetra/arena-*）</span>
        </label>
        <button class="desk-button desk-danger" type="button" id="arenaCleanupBtn">安全清理竞技 Worktree 与分支</button>
      </section>
    </div>
  </div>
</dialog>
<dialog class="desktop-dialog debate-dialog" id="debateDialog" aria-labelledby="debateTitle">
  <header class="desktop-header">
    <h2 id="debateTitle">四体圆桌辩论 · 投票裁决</h2>
    <span class="spacer"></span>
    <button class="desk-button" type="button" id="closeDebate">关闭</button>
  </header>
  <div class="desktop-body">
    <div class="pipeline-top-bar">
      <textarea class="rules-editor pipeline-task-input" id="debateTopic" rows="2" maxlength="3000" aria-label="辩论议题" placeholder="输入需要四体权衡的议题（例如：本地数据存储选 SQLite 还是 JSON？）"></textarea>
      <div class="pipeline-main-actions">
        <button class="desk-button pipeline-start-btn" type="button" id="debateStart">开启四体圆桌</button>
        <button class="desk-button desk-danger" type="button" id="debateCancel" hidden>中止辩论</button>
        <button class="desk-button" type="button" id="debateReset" hidden>新开议题</button>
        <span id="debateStatus" class="project-status" role="status"></span>
      </div>
    </div>
    <div id="debateTally" class="debate-tally" hidden></div>
    <div id="debateBoard" class="debate-board"></div>
  </div>
</dialog>
<div class="slash-menu" id="slashMenu" role="listbox" aria-label="斜杠快捷指令菜单" hidden></div>
<aside class="usage-popover" id="usagePopover" role="dialog" aria-label="成员用量信息" hidden></aside>
<div class="desktop-toast" id="desktopToast" role="status" hidden></div>
`;
const script = fs.readFileSync(path.join(__dirname, 'desktop.js'), 'utf8');
const workspaceScript = fs.readFileSync(path.join(__dirname, 'workspace.js'), 'utf8');
const usageScript = fs.readFileSync(path.join(__dirname, 'usage.js'), 'utf8');
const rulesMcpScript = fs.readFileSync(path.join(__dirname, 'rules-mcp.js'), 'utf8');
const gitScript = fs.readFileSync(path.join(__dirname, 'git.js'), 'utf8');
const pipelineScript = ['workflow-loop.js','workflow-checks.js','pipeline.js','development-plan.js','development-queue.js',
    'development-scheduler.js','development-recovery.js','development.js','development-queue-view.js','development-integration.js'].map(file => fs.readFileSync(path.join(__dirname, file), 'utf8')).join('\n');
const arenaScript = fs.readFileSync(path.join(__dirname, 'context.js'), 'utf8') + '\n' + fs.readFileSync(path.join(__dirname, 'arena.js'), 'utf8');
const rosterScript = fs.readFileSync(path.join(__dirname, 'roster.js'), 'utf8');
const debateScript = fs.readFileSync(path.join(__dirname, 'debate.js'), 'utf8');
const commandsScript = fs.readFileSync(path.join(__dirname, 'commands.js'), 'utf8');
const opening = '<script id="eclipseShader" type="text/plain">' +
    fs.readFileSync(path.join(__dirname, 'eclipse.frag'), 'utf8') + '</script><script>' +
    fs.readFileSync(path.join(__dirname, 'opening.js'), 'utf8') + '</script>';
const html = buildHtml({
    '<!--TETRA_SLOT:HEAD_EXTRA-->': '<meta http-equiv="Content-Security-Policy" content="' + policy + '">',
    '<!--TETRA_SLOT:STYLE_EXTRA-->': '\n' + ['desktop.css','development.css'].map(file=>fs.readFileSync(path.join(__dirname,file),'utf8')).join('\n'),
    '<!--TETRA_SLOT:PROJECT-->': '<button class="project" id="workspacePicker" type="button" aria-label="打开项目与任务"><i data-icon="folder"></i><span id="activeProjectName">我的工作区</span></button>',
    '<!--TETRA_SLOT:HEADER_RIGHT-->': '<button class="model-state desktop-toggle" id="toggleSky" type="button" title="切换真实星座连线与中文星名（快捷键 C）">✦ 星图</button><button class="model-state desktop-toggle" id="desktopGit" type="button" aria-label="打开 Git 与 Worktree"><svg class="git-btn-icon" aria-hidden="true" viewBox="0 0 24 24"><path d="M6 3v12M18 9a3 3 0 1 0 0-6 3 3 0 0 0 0 6ZM6 21a3 3 0 1 0 0-6 3 3 0 0 0 0 6Zm0-6c0-4 12-2 12-6"></path></svg><span class="git-btn-label">Git</span><i class="git-dirty-dot" hidden></i></button><button class="model-state desktop-toggle" id="desktopConnections" type="button"><b></b><span>桌面连接</span></button>',
    '<!--TETRA_SLOT:DEMO_BTN-->': '<i data-icon="chat"></i><span>打开桌面连接</span>',
    '<!--TETRA_SLOT:COMPOSER_TOOLS-->': composerTools,
    '<!--TETRA_SLOT:CONFIG_SCRIPT-->': '<script>window.TetraConfig = ' + JSON.stringify(desktopConfig) + ';</script>',
    '<!--TETRA_SLOT:DESKTOP_EXTRA-->': dialog + '<script>' + workspaceScript + '</script><script>' + script + '</script><script>' + usageScript + '</script><script>' + rulesMcpScript + '</script><script>' + gitScript + '</script><script>' + pipelineScript + '</script><script>' + arenaScript + '</script><script>' + rosterScript + '</script><script>' + debateScript + '</script><script>' + commandsScript + '</script><script>' + fs.readFileSync(path.join(__dirname,'task-center.js'),'utf8') + '</script><script>' + fs.readFileSync(path.join(__dirname,'memory.js'),'utf8') + '</script>' + opening,
    __TETRA_TEXT_GROUP_TITLE__: desktopConfig.groupTitle,
    __TETRA_TEXT_TASKS_TITLE__: '项目与任务',
    __TETRA_TEXT_COMPOSER_PLACEHOLDER__: desktopConfig.defaultPlaceholder,
    __TETRA_TEXT_MODE_LABEL__: desktopConfig.modeLabel,
    __TETRA_TEXT_SEND_TITLE__: '交接到桌面',
}, { externalAssetBase: 'assets' });
const dir = path.join(__dirname, 'ui');
const assetsOutDir = path.join(dir, 'assets');
const assetsSrcDir = path.resolve(__dirname, '../tetra-prototype/assets');
fs.mkdirSync(assetsOutDir, { recursive: true });
for (const slug of ['gemini', 'codex', 'dsh', 'claude']) {
    for (const prefix of ['avatar-', 'portrait-']) {
        const fileName = `${prefix}${slug}.webp`;
        fs.copyFileSync(path.join(assetsSrcDir, fileName), path.join(assetsOutDir, fileName));
    }
}
fs.writeFileSync(path.join(dir, 'index.html'), html);
console.log(`Built standalone desktop WebView2 interface (v${appVersion}, ${html.length} bytes + external ui/assets/*.webp).`);




