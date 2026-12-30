(() => {
  'use strict';

  function make(tag, className, text) {
    const el = document.createElement(tag);
    if (className) el.className = className;
    if (text !== undefined) el.textContent = text;
    return el;
  }

  async function copyToClipboard(text, button, labelIdle = '复制') {
    let ok = false;
    try {
      if (window.tetraDesktop?.request) {
        const res = await window.tetraDesktop.request('copyText', { text });
        ok = Boolean(res?.ok);
      }
    } catch { /* fallback to navigator.clipboard */ }
    if (!ok && navigator.clipboard?.writeText) {
      try {
        await navigator.clipboard.writeText(text);
        ok = true;
      } catch { ok = false; }
    }
    if (button) {
      button.textContent = ok ? '已复制' : '复制失败';
      button.dataset.copied = ok ? 'true' : 'false';
      clearTimeout(button._copyTimer);
      button._copyTimer = setTimeout(() => {
        button.textContent = labelIdle;
        delete button.dataset.copied;
      }, 1600);
    }
    return ok;
  }

  // 行内安全解析：仅使用 createTextNode / textContent，绝不写入 innerHTML
  const inlineToken = /`([^`\n]+)`|\*\*([^*\n]+)\*\*|__([^_\n]+)__|\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)|\*([^*\n]+)\*/g;

  function appendInline(parent, text) {
    inlineToken.lastIndex = 0;
    let last = 0;
    let match;
    while ((match = inlineToken.exec(text)) !== null) {
      if (match.index > last) {
        parent.append(document.createTextNode(text.slice(last, match.index)));
      }
      if (match[1] !== undefined) {
        parent.append(make('code', 'md-inline-code', match[1]));
      } else if (match[2] !== undefined || match[3] !== undefined) {
        parent.append(make('strong', 'md-bold', match[2] ?? match[3]));
      } else if (match[4] !== undefined && match[5] !== undefined) {
        const link = make('span', 'md-link', match[4]);
        link.title = match[5];
        parent.append(link);
      } else if (match[6] !== undefined) {
        parent.append(make('em', 'md-italic', match[6]));
      }
      last = inlineToken.lastIndex;
    }
    if (last < text.length) {
      parent.append(document.createTextNode(text.slice(last)));
    }
  }

  function renderMarkdown(rawText) {
    const fragment = document.createDocumentFragment();
    const text = String(rawText ?? '').replace(/\r\n?/g, '\n');
    const lines = text.split('\n');
    let i = 0;

    while (i < lines.length) {
      const line = lines[i];

      // 跳过空行
      if (/^\s*$/.test(line)) {
        i++;
        continue;
      }

      // 围栏代码块（兼容流式尚未闭合的代码块）
      const fence = /^```([a-zA-Z0-9_+#.-]*)\s*$/.exec(line.trim());
      if (fence) {
        const lang = fence[1] || 'code';
        i++;
        const codeLines = [];
        while (i < lines.length && !/^```\s*$/.test(lines[i].trim())) {
          codeLines.push(lines[i]);
          i++;
        }
        if (i < lines.length) i++;
        const codeText = codeLines.join('\n');
        const box = make('div', 'md-code');
        const head = make('div', 'md-code-head');
        head.append(make('span', 'md-code-lang', lang));
        const copyBtn = make('button', 'md-copy-btn', '复制代码');
        copyBtn.type = 'button';
        copyBtn.addEventListener('click', () => { void copyToClipboard(codeText, copyBtn, '复制代码'); });
        head.append(copyBtn);
        const pre = make('pre');
        const codeEl = make('code');
        if (window.TetraHighlight?.highlight) {
          codeEl.append(window.TetraHighlight.highlight(codeText, lang));
        } else {
          codeEl.textContent = codeText;
        }
        pre.append(codeEl);
        box.append(head, pre);
        fragment.append(box);
        continue;
      }

      // 标题
      const heading = /^(#{1,4})\s+(.+)$/.exec(line);
      if (heading) {
        const level = Math.min(6, heading[1].length + 3);
        const el = make('h' + level, 'md-heading');
        appendInline(el, heading[2].trim());
        fragment.append(el);
        i++;
        continue;
      }

      // 分隔线
      if (/^(?:---+|\*\*\*+|___+)\s*$/.test(line.trim())) {
        fragment.append(make('hr', 'md-hr'));
        i++;
        continue;
      }

      // 引用块
      if (/^>\s?/.test(line)) {
        const quote = make('blockquote', 'md-quote');
        const qLines = [];
        while (i < lines.length && /^>\s?/.test(lines[i])) {
          qLines.push(lines[i].replace(/^>\s?/, ''));
          i++;
        }
        const p = make('p');
        qLines.forEach((ql, idx) => {
          if (idx > 0) p.append(document.createElement('br'));
          appendInline(p, ql);
        });
        quote.append(p);
        fragment.append(quote);
        continue;
      }

      // 无序列表
      if (/^\s*[-*+]\s+/.test(line)) {
        const ul = make('ul', 'md-list');
        while (i < lines.length && /^\s*[-*+]\s+/.test(lines[i])) {
          const li = make('li');
          appendInline(li, lines[i].replace(/^\s*[-*+]\s+/, ''));
          ul.append(li);
          i++;
        }
        fragment.append(ul);
        continue;
      }

      // 有序列表
      if (/^\s*\d+\.\s+/.test(line)) {
        const ol = make('ol', 'md-list');
        while (i < lines.length && /^\s*\d+\.\s+/.test(lines[i])) {
          const li = make('li');
          appendInline(li, lines[i].replace(/^\s*\d+\.\s+/, ''));
          ol.append(li);
          i++;
        }
        fragment.append(ol);
        continue;
      }

      // 普通段落：合并相邻普通行
      const p = make('p');
      let first = true;
      while (i < lines.length) {
        const cur = lines[i];
        if (/^\s*$/.test(cur) ||
            /^```/.test(cur.trim()) ||
            /^#{1,4}\s+/.test(cur) ||
            /^(?:---+|\*\*\*+|___+)\s*$/.test(cur.trim()) ||
            /^>\s?/.test(cur) ||
            /^\s*[-*+]\s+/.test(cur) ||
            /^\s*\d+\.\s+/.test(cur)) {
          break;
        }
        if (!first) p.append(document.createElement('br'));
        first = false;
        appendInline(p, cur);
        i++;
      }
      fragment.append(p);
    }

    if (!fragment.hasChildNodes()) {
      fragment.append(make('p', '', text));
    }
    return fragment;
  }

  window.TetraMarkdown = {
    render: renderMarkdown,
    copy: copyToClipboard
  };
})();
