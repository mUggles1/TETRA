const fs = require('node:fs');
const path = require('node:path');
const local = name => path.join(__dirname, name);
const workspace = path.resolve(__dirname, '../..');
const asset = (relative, type) => 'data:image/' + type + ';base64,' +
    fs.readFileSync(path.join(workspace, relative)).toString('base64');

const defaultSlots = {
    '<!--TETRA_SLOT:HEAD_EXTRA-->': '',
    '<!--TETRA_SLOT:STYLE_EXTRA-->': '',
    '<!--TETRA_SLOT:PROJECT-->': '<span class="project"><i data-icon="folder"></i><span>城市追逐预演</span></span>',
    '<!--TETRA_SLOT:HEADER_RIGHT-->': '<div class="model-state"><b></b><span>模拟模式</span></div>',
    '<!--TETRA_SLOT:DEMO_BTN-->': '<i data-icon="play"></i><span>演示一次派单</span>',
    '<!--TETRA_SLOT:COMPOSER_TOOLS-->': '',
    '<!--TETRA_SLOT:CONFIG_SCRIPT-->': '',
    '<!--TETRA_SLOT:DESKTOP_EXTRA-->': '',
    __TETRA_TEXT_GROUP_TITLE__: '四体群聊',
    __TETRA_TEXT_TASKS_TITLE__: '任务记录',
    __TETRA_TEXT_COMPOSER_PLACEHOLDER__: '向哈基米发送任务，或 @ 指定成员…',
    __TETRA_TEXT_MODE_LABEL__: '智能对话',
    __TETRA_TEXT_SEND_TITLE__: '发送',
};

function buildHtml(overrides = {}, options = {}) {
    const externalAssetBase = typeof options.externalAssetBase === 'string' && options.externalAssetBase.trim()
        ? options.externalAssetBase.trim().replace(/\/+$/u, '')
        : '';
    const images = {
        __TETRA_ICON__: asset('outputs/TETRA-T/TETRA-Fold.ico', 'x-icon'),
    };
    for (const [index, slug] of ['gemini', 'codex', 'dsh', 'claude'].entries()) {
        images['__TETRA_AVATAR_' + index + '__'] = externalAssetBase
            ? `${externalAssetBase}/avatar-${slug}.webp`
            : asset('work/tetra-prototype/assets/avatar-' + slug + '.webp', 'webp');
        images['__TETRA_PORTRAIT_' + index + '__'] = externalAssetBase
            ? `${externalAssetBase}/portrait-${slug}.webp`
            : asset('work/tetra-prototype/assets/portrait-' + slug + '.webp', 'webp');
    }
    const license = fs.readFileSync(local('LICENSE-TriBody.txt'), 'utf8');
    let html = fs.readFileSync(local('index.html'), 'utf8')
        .replace('__TETRA_STYLE__', () => fs.readFileSync(local('ui.css'), 'utf8'))
        .replace('__TETRA_HIGHLIGHT__', () => fs.readFileSync(local('highlight.js'), 'utf8'))
        .replace('__TETRA_MARKDOWN__', () => fs.readFileSync(local('markdown.js'), 'utf8'))
        .replace('__TETRA_PLANET_MATERIALS__', () => fs.readFileSync(local('planet-materials.js'), 'utf8'))
        .replace('__TETRA_ORBIT__', () => fs.readFileSync(local('stars.js'), 'utf8') + '\n' + fs.readFileSync(local('constellations.js'), 'utf8') + '\n' + fs.readFileSync(local('orbit.js'), 'utf8'))
        .replace('__TETRA_APP__', () => fs.readFileSync(local('app.js'), 'utf8'));
    const slots = { ...defaultSlots, ...overrides };
    for (const [token, value] of Object.entries(slots)) {
        if (!html.includes(token)) throw new Error('Missing template slot: ' + token);
        html = html.replaceAll(token, () => value);
    }
    html = html.replace('</body>', () => '<!--\n' + license + '\n-->\n</body>');
    for (const [token, data] of Object.entries(images)) html = html.replaceAll(token, () => data);
    if (/__TETRA_\w+__|<!--TETRA_SLOT:/.test(html)) throw new Error('Unresolved template token in built HTML');
    return html;
}

if (require.main === module) {
    const html = buildHtml();
    fs.writeFileSync(local('TETRA-Prototype.html'), html);
    console.log(fs.statSync(local('TETRA-Prototype.html')).size + ' bytes, all images embedded');
}

module.exports = { buildHtml };


