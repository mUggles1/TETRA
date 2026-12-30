(() => {
    'use strict';
    const desktop = window.tetraDesktop;
    const byId = id => document.getElementById(id);
    const panel = byId('projectGit'), dialog = byId('projectDialog');
    const summary = byId('gitSummary'), notice = byId('gitNotice'), details = byId('gitDetails');
    const worktree = byId('gitWorktree'), branch = byId('gitBranch'), base = byId('gitBase');
    const changes = byId('gitFiles'), diff = byId('gitDiff'), mode = byId('gitDiffMode');
    const compareBase = byId('gitCompareBase');
    const selections = new Map();
    const labels = { staged: '已暂存', unstaged: '未暂存', untracked: '未跟踪', compare: '分支差异' };
    const comparedStatus = { A: '新增', M: '修改', D: '删除', T: '类型变更' };
    let shownProject = '', snapshot = null, selectedFile = null, parent = null;
    let refreshId = 0, reviewId = 0, diffId = 0, mutating = false, loading = false;

    const projectKey = project => JSON.stringify([project.id, project.folder]);
    const checkoutKey = key => 'tetra-git-checkout:' + key;

    function rememberedCheckout(key) {
        if (selections.has(key)) return selections.get(key);
        try { return localStorage.getItem(checkoutKey(key)) ?? undefined; }
        catch { return undefined; }
    }

    function notifyCheckout(project, checkout, branchName = null, changedCount = null) {
        if (!project) return;
        document.dispatchEvent(new CustomEvent('tetra-checkout-changed', {
            detail: {
                projectId: project.id,
                folder: project.folder ?? '',
                checkout: checkout || project.folder || '',
                branch: branchName,
                changedCount
            }
        }));
    }

    function rememberCheckout(key, checkout) {
        if (rememberedCheckout(key) === checkout) return;
        selections.set(key, checkout);
        try { localStorage.setItem(checkoutKey(key), checkout); }
        catch { notice.textContent = '本次 Worktree 选择只能保存在当前窗口。'; }
        if (desktop.project && projectKey(desktop.project) === key) {
            notifyCheckout(desktop.project, checkout, snapshot?.checkout === checkout ? snapshot.branch : null);
        }
    }

    window.tetraGit = {
        resolveFolder(project) {
            if (!project?.folder) return '';
            return rememberedCheckout(projectKey(project)) || project.folder;
        },
        openWorktree(checkoutPath) {
            if (!desktop.project?.folder || !checkoutPath) return;
            if(window.tetraQueue?.busy)return desktop.announce('请先暂停开发队列，再切换 Worktree。');
            rememberCheckout(projectKey(desktop.project), checkoutPath);
            desktop.openProjects();
            switchTab(true);
        }
    };

    function option(text, value) {
        const element = document.createElement('option');
        element.textContent = text;
        element.value = value;
        return element;
    }

    function fileModes(file) {
        if (file.status) return ['compare'];
        if (file.index === '?') return ['untracked'];
        const available = [];
        if (file.index !== ' ') available.push('staged');
        if (file.working !== ' ') available.push('unstaged');
        return available;
    }

    function syncControls() {
        byId('gitControls').disabled = loading || mutating;
        byId('gitRefresh').disabled = loading || mutating;
        const hasBranch = Boolean(branch.value);
        byId('gitSwitch').disabled = !hasBranch || branch.value === snapshot?.branch;
        byId('gitDeleteBranch').disabled = !hasBranch ||
            Boolean(snapshot?.worktrees.some(item => item.branch === branch.value));
        byId('gitRenameBranch').disabled = !hasBranch;
    }

    function resetDiff() {
        ++diffId;
        selectedFile = null;
        byId('gitDiffName').textContent = '';
        mode.hidden = true;
        byId('gitStageFile').hidden = true;
        byId('gitUnstageFile').hidden = true;
        diff.textContent = '选择一个变更文件。';
    }

    function displayPatch(patch, truncated) {
        const lines = patch.split('\n');
        if (lines.at(-1) === '') lines.pop();
        const fragment = document.createDocumentFragment();
        const lang = window.TetraHighlight?.detectLang?.(selectedFile?.path ?? '') ?? '';
        const limit = Math.min(lines.length, 5000);
        for (let idx = 0; idx < limit; idx++) {
            const line = lines[idx];
            const row = document.createElement('span');
            let isCodeLine = false;
            if (line.startsWith('@@')) row.className = 'diff-hunk';
            else if (/^(diff |index |--- |\+\+\+ )/u.test(line)) row.className = 'diff-meta';
            else if (line.startsWith('+')) { row.className = 'diff-add'; isCodeLine = true; }
            else if (line.startsWith('-')) { row.className = 'diff-remove'; isCodeLine = true; }
            else if (line.startsWith(' ')) isCodeLine = true;

            if (isCodeLine && lang && idx < 800 && line.length > 1 && window.TetraHighlight?.highlightLine) {
                row.append(document.createTextNode(line[0]), window.TetraHighlight.highlightLine(line.slice(1), lang));
            } else {
                row.textContent = line || ' ';
            }
            fragment.append(row);
        }
        if (truncated || lines.length > 5000) {
            const end = document.createElement('span');
            end.textContent = '其余行超出预览范围。';
            end.className = 'diff-meta';
            fragment.append(end);
        }
        diff.replaceChildren(fragment);
        if (!diff.hasChildNodes()) diff.textContent = '此状态下没有可显示的文本差异。';
        diff.scrollTop = 0;
        diff.scrollLeft = 0;
    }

    async function loadDiff() {
        const token = ++diffId;
        if (!selectedFile || !snapshot) return;
        diff.textContent = '正在读取差异…';
        const result = await desktop.request('gitDiff', {
            folder: desktop.project.folder, checkout: snapshot.checkout, path: selectedFile.path,
            mode: mode.value, baseBranch: compareBase.value
        });
        if (token !== diffId) return;
        if (result.ok) displayPatch(result.patch, result.truncated);
        else diff.textContent = result.status;
    }

    function pickFile(file) {
        const previousMode = selectedFile?.path === file.path ? mode.value : null;
        selectedFile = file;
        const available = fileModes(file);
        mode.replaceChildren(...available.map(key => option(labels[key], key)));
        if (available.includes(previousMode)) mode.value = previousMode;
        mode.hidden = Boolean(file.status);
        byId('gitStageFile').hidden = Boolean(file.status) || !(available.includes('unstaged') || available.includes('untracked'));
        byId('gitUnstageFile').hidden = Boolean(file.status) || !available.includes('staged');
        byId('gitDiffName').textContent = file.path;
        for (const button of changes.querySelectorAll('button')) {
            button.setAttribute('aria-pressed', String(button.dataset.path === file.path));
        }
        void loadDiff();
    }

    function render(result) {
        const oldBranch = snapshot?.checkout === result.checkout ? branch.value : null;
        const oldBase = snapshot?.checkout === result.checkout ? base.value : null;
        const oldComparison = snapshot?.checkout === result.checkout ? compareBase.value : '';
        const oldFile = snapshot?.checkout === result.checkout ? selectedFile?.path : null;
        snapshot = result;
        const selected = result.worktrees.find(item => item.path === result.checkout);
        const upstream = (typeof result.ahead === 'number' || typeof result.behind === 'number')
            ? `（领先 ${result.ahead ?? 0} / 落后 ${result.behind ?? 0}）` : '';
        summary.textContent = result.branch ? `当前分支 · ${result.branch}${upstream}` : '当前工作区 · Detached HEAD';
        worktree.replaceChildren(...result.worktrees.map(item => {
            const name = item.primary ? '主工作区' : item.path.split(/[\\/]/u).at(-1);
            const status = item.bare ? '裸仓库' : item.prunable ? '目录缺失' : item.branch || 'Detached HEAD';
            const element = option(`${name} · ${status}`, item.path);
            element.disabled = item.bare || item.prunable;
            return element;
        }));
        worktree.value = result.checkout;
        byId('gitWorktreePath').textContent = result.checkout;
        byId('gitRemoveWorktree').hidden = !selected || selected.primary || selected.locked || selected.path === result.root;
        branch.replaceChildren(...result.branches.map(name => option(name, name)));
        branch.value = [oldBranch, result.branch, result.branches[0]].find(name => result.branches.includes(name)) ?? '';
        base.replaceChildren(option('当前 HEAD（用于新分支）', ''), ...result.branches.map(name => option(name, name)));
        base.value = result.branches.includes(oldBase) ? oldBase : '';
        const bases = result.branches.filter(name => name !== result.branch);
        compareBase.replaceChildren(option('工作区改动', ''), ...bases.map(name => option('与 ' + name + ' 比较', name)));
        compareBase.value = bases.includes(oldComparison) ? oldComparison : '';
        notifyCheckout(desktop.project, result.checkout, result.branch ?? null, Array.isArray(result.files) ? result.files.length : 0);
        void renderReview(oldFile);
    }

    async function renderReview(previousPath) {
        const token = ++reviewId;
        const baseBranch = compareBase.value;
        const current = snapshot;
        if (!current) return;
        let files = current.files;
        if (baseBranch) {
            changes.replaceChildren();
            resetDiff();
            byId('gitChangeCount').textContent = '正在比较…';
            const result = await desktop.request('gitCompare', {
                folder: desktop.project.folder, checkout: current.checkout, baseBranch
            });
            if (token !== reviewId) return;
            if (!result.ok) {
                byId('gitChangeCount').textContent = '';
                diff.textContent = result.status;
                return;
            }
            files = result.files;
        }
        changes.replaceChildren();
        byId('gitChangeCount').textContent = files.length ? `${files.length} 个文件` :
            baseBranch ? '没有已提交的文件差异' : '工作区干净';
        for (const file of files) {
            const item = document.createElement('li');
            const button = document.createElement('button');
            const name = document.createElement('span');
            const state = document.createElement('span');
            button.type = 'button';
            button.dataset.path = file.path;
            button.setAttribute('aria-pressed', 'false');
            name.textContent = file.path;
            state.textContent = file.status ? (comparedStatus[file.status] ?? '变更') :
                fileModes(file).map(key => labels[key]).join(' / ');
            button.append(name, state);
            button.onclick = () => pickFile(file);
            item.append(button);
            changes.append(item);
        }
        const previous = files.find(file => file.path === previousPath);
        if (previous) pickFile(previous);
        else resetDiff();
    }

    async function refresh(message = '') {
        byId('remoteOutput').textContent='';
        const project = desktop.project;
        const key = projectKey(project);
        const token = ++refreshId;
        ++reviewId;
        ++diffId;
        const newScope = shownProject !== key;
        if (newScope) {
            shownProject = key;
            snapshot = null;
            parent = null;
            byId('gitParent').textContent = '未选择上级目录';
            byId('gitWorktreeForm').open = false;
            for (const id of ['gitBranchName', 'gitWorktreeBranch', 'gitWorktreeName']) byId(id).value = '';
            details.hidden = true;
            resetDiff();
        }
        notice.textContent = message;
        if (!project.folder) {
            loading = false;
            summary.textContent = '关联 Git 项目文件夹后即可使用。';
            details.hidden = true;
            syncControls();
            return;
        }
        loading = true;
        summary.textContent = '正在读取 Git 状态…';
        if (!newScope && selectedFile) diff.textContent = '正在刷新差异…';
        syncControls();
        const result = await desktop.request('gitStatus', { folder: project.folder, checkout: rememberedCheckout(key) });
        if (token !== refreshId || key !== projectKey(desktop.project)) return;
        loading = false;
        details.hidden = !result.ok;
        if (result.ok) {
            rememberCheckout(key, result.checkout);
            render(result);
        } else {
            snapshot = null;
            summary.textContent = 'Git 工作区不可用';
            notice.textContent = result.status;
            resetDiff();
        }
        syncControls();
    }

    async function mutate(type, extras) {
        if (loading || mutating || !snapshot) return false;
        if(window.tetraQueue?.busy){notice.textContent='请先暂停开发队列，再执行 Git 操作。';return false}
        const project = desktop.project;
        const key = projectKey(project);
        mutating = true;
        notice.textContent = '正在执行 Git 操作…';
        syncControls();
        try {
            const result = await desktop.request(type, { folder: project.folder, checkout: snapshot.checkout, ...extras });
            if (result.checkout) rememberCheckout(key, result.checkout);
            if (key === projectKey(desktop.project)) await refresh(result.status);
            return result.ok && key === projectKey(desktop.project);
        } finally {
            mutating = false;
            syncControls();
        }
    }

    function switchTab(git) {
        panel.hidden = !git;
        byId('projectTasks').hidden = git;
        const rulesPanel = byId('projectRules');
        if (rulesPanel) rulesPanel.hidden = true;
        dialog.classList.toggle('show-git', git);
        byId('projectTasksTab').setAttribute('aria-pressed', String(!git));
        byId('projectGitTab').setAttribute('aria-pressed', String(git));
        byId('projectRulesTab')?.setAttribute('aria-pressed', 'false');
        if (git) void refresh();
    }

    byId('projectGitTab').onclick = () => switchTab(true);
    byId('projectTasksTab').onclick = () => switchTab(false);
    byId('desktopGit').onclick = () => { desktop.openProjects(); switchTab(true); };
    document.addEventListener('tetra-project-view', () => { if (dialog.open && !panel.hidden) void refresh(); });
    document.addEventListener('tetra-window-activated', () => {
        if (dialog.open && !panel.hidden && !loading && !mutating) void refresh();
    });
    byId('resolveInEditor').onclick=()=>byId('openCodeDesk').click();
    for(const b of panel.querySelectorAll('[data-remote]')){
        b.type='button';
        b.onclick=async()=>{
            if(loading||mutating||!snapshot)return;
            const action=b.dataset.remote;
            const data={action,branch:snapshot.branch,folder:desktop.project.folder,checkout:snapshot.checkout};
            if(action==='history'||action==='pr'){
                const result=await desktop.request('gitRemote',data);
                if(data.checkout!==snapshot?.checkout)return;
                const box=byId('remoteOutput');
                if(!result.ok){box.textContent=result.status;return;}
                if(result.url){
                    box.textContent=result.url;
                    await desktop.request('copyText',{text:result.url});
                } else box.textContent=(result.conflicts?'冲突文件：\n'+result.conflicts+'\n':'')+result.history;
            } else if(confirm(action+' · '+snapshot.checkout+' ↔ origin/'+snapshot.branch+'，确认执行？')){
                await mutate('gitRemote',data);
            }
        };
    }
    byId('gitRefresh').onclick = () => void refresh();
    worktree.onchange = () => {
        if(window.tetraQueue?.busy){
            worktree.value=desktop.workingFolder;
            notice.textContent='请先暂停开发队列，再切换 Worktree。';
            return;
        }
        rememberCheckout(projectKey(desktop.project), worktree.value);
        void refresh();
    };
    branch.onchange = syncControls;
    mode.onchange = () => void loadDiff();
    compareBase.onchange = () => { resetDiff(); void renderReview(); };
    byId('gitSwitch').onclick = () => void mutate('gitSwitch', { branch: branch.value });
    byId('gitCreateBranch').onclick = async () => {
        const input = byId('gitBranchName');
        if (await mutate('gitCreateBranch', { branch: input.value.trim() })) input.value = '';
    };
    byId('gitRenameBranch').onclick = async () => {
        const input = byId('gitBranchName');
        if (await mutate('gitRenameBranch', { branch: branch.value, newBranch: input.value.trim() })) input.value = '';
    };
    byId('gitDeleteBranch').onclick = () => {
        if (confirm(`删除已合并的本地分支「${branch.value}」？`)) void mutate('gitDeleteBranch', { branch: branch.value });
    };
    byId('gitChooseParent').onclick = async event => {
        const key = projectKey(desktop.project);
        const button = event.currentTarget;
        button.disabled = true;
        try {
            const result = await desktop.request('chooseWorktreeParent', { folder: parent ?? desktop.project.folder });
            if (result.ok && key === projectKey(desktop.project)) {
                parent = result.folder;
                byId('gitParent').textContent = parent;
            }
        } finally { button.disabled = false; }
    };
    byId('gitAddWorktree').onclick = async () => {
        const name = byId('gitWorktreeName'), newBranch = byId('gitWorktreeBranch');
        if (await mutate('gitAddWorktree', { parent, name: name.value.trim(), newBranch: newBranch.value.trim(), branch: base.value })) {
            name.value = '';
            newBranch.value = '';
            byId('gitWorktreeForm').open = false;
        }
    };
    byId('gitOpenWorktree').onclick = async () => {
        const result = await desktop.request('openProjectFolder', { folder: snapshot.checkout });
        if (result.status) notice.textContent = result.status;
    };
    byId('gitRemoveWorktree').onclick = () => {
        if (confirm(`移除这个 Worktree 及其工作目录？分支会保留。\n${snapshot.checkout}`)) void mutate('gitRemoveWorktree', {});
    };
    byId('gitStageFile').onclick = () => {
        if (selectedFile) void mutate('gitStage', { path: selectedFile.path });
    };
    byId('gitUnstageFile').onclick = () => {
        if (selectedFile) void mutate('gitUnstage', { path: selectedFile.path });
    };
    byId('gitStageAll').onclick = () => void mutate('gitStage', { all: true });
    byId('gitUnstageAll').onclick = () => void mutate('gitUnstage', { all: true });
    byId('gitCommit').onclick = async () => {
        const input = byId('gitCommitMessage');
        const message = input.value.trim();
        if (!message) { input.focus(); notice.textContent = '请输入提交说明。'; return; }
        if (await mutate('gitCommit', { message })) input.value = '';
    };
    if (desktop.project?.folder) {
        notifyCheckout(desktop.project, rememberedCheckout(projectKey(desktop.project)), null);
    }
})();
