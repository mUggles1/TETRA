window.TetraWorkspace = (() => {
    'use strict';
    const key = 'tetra-desktop-workspaces-v2';
    const legacyKey = 'tetra-desktop-handoffs-v1';
    const defaultProject = { id: 'general', name: '我的工作区' };
    let persist = null;

    function normalize(state) {
        if (!state || !Array.isArray(state.projects) || !Array.isArray(state.handoffs)) {
            throw new Error('Invalid workspace data');
        }
        const projects = state.projects.length ? state.projects : [defaultProject];
        const activeId = projects.some(item => item.id === state.activeId) ? state.activeId : projects[0].id;
        return { projects, activeId, handoffs: state.handoffs };
    }

    function read() {
        const json = localStorage.getItem(key);
        if (json !== null) {
            return normalize(JSON.parse(json));
        }
        const previous = JSON.parse(localStorage.getItem(legacyKey) ?? '[]');
        const records = Array.isArray(previous) ? previous : [];
        const handoffs = records.filter(item => item && typeof item.id === 'string' &&
            typeof item.task === 'string' && ['gemini', 'codex', 'dsh', 'claude'].includes(item.agent))
            .map(item => ({ ...item, projectId: defaultProject.id }));
        return { projects: [defaultProject], activeId: defaultProject.id, handoffs };
    }

    async function update(change, durable = false) {
        // Serialize read-modify-write even when two TETRA windows share the profile.
        return navigator.locks.request(key, async () => {
            const original = durable ? localStorage.getItem(key) : null;
            const state = read();
            if (state.projects.includes(defaultProject)) state.projects = [{...defaultProject}];
            change(state);
            const normalized = normalize(state);
            const data = JSON.stringify(normalized);
            if (new TextEncoder().encode(data).length > 4 * 1024 * 1024) {
                throw new Error('工作区超过 4 MiB，请备份并清理历史记录。');
            }
            localStorage.setItem(key, data);
            if (durable) {
                // A failed checkpoint must not allow dispatch, or replace a known-good snapshot.
                try {
                    if (!persist || !await persist(normalized))
                        throw Error('磁盘保存失败，已停止开发队列。请检查空间和工作区状态。');
                } catch (error) {
                    if (original === null) localStorage.removeItem(key);
                    else localStorage.setItem(key,original);
                    throw error;
                }
            } else if (persist) void persist(normalized);
            return normalized;
        });
    }

    async function replace(state, syncDisk = false) {
        const normalized = normalize(state);
        await navigator.locks.request(key, () => {
            localStorage.setItem(key, JSON.stringify(normalized));
        });
        if (syncDisk && typeof persist === 'function') void persist(normalized);
        return normalized;
    }

    function setPersister(fn) { persist = fn; }

    return { key, read, update, replace, setPersister, defaultProject };
})();
