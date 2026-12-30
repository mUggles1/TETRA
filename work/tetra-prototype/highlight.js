(() => {
  'use strict';

  const EXT_MAP = {
    js: 'js', mjs: 'js', cjs: 'js', jsx: 'js',
    ts: 'ts', tsx: 'ts',
    cs: 'cs', csharp: 'cs',
    py: 'py', python: 'py',
    json: 'json', jsonc: 'json', jsonl: 'json',
    css: 'css', scss: 'css', less: 'css',
    html: 'html', htm: 'html', xml: 'html', svg: 'html', csproj: 'html', xaml: 'html',
    ps1: 'ps1', psm1: 'ps1', powershell: 'ps1', pwsh: 'ps1',
    sh: 'sh', bash: 'sh', zsh: 'sh', shell: 'sh',
    sql: 'sql',
    yml: 'yaml', yaml: 'yaml',
    md: 'md', markdown: 'md',
    go: 'go', rs: 'rs', rust: 'rs', java: 'cs', cpp: 'cs', c: 'cs'
  };

  const KEYWORDS = {
    js: new Set(['async','await','break','case','catch','class','const','continue','default','delete','do','else','export','extends','finally','for','from','function','if','import','in','instanceof','let','new','of','return','static','super','switch','this','throw','try','typeof','var','void','while','yield','type','interface','implements','readonly','private','public','protected','as','enum']),
    cs: new Set(['abstract','as','async','await','base','bool','break','byte','case','catch','char','checked','class','const','continue','decimal','default','delegate','do','double','else','enum','event','explicit','extern','finally','fixed','float','for','foreach','goto','if','implicit','in','int','interface','internal','is','lock','long','namespace','new','object','operator','out','override','params','partial','private','protected','public','readonly','record','ref','required','return','sbyte','sealed','short','sizeof','static','string','struct','switch','this','throw','try','typeof','uint','ulong','unchecked','unsafe','ushort','using','var','virtual','void','volatile','when','where','while','with','yield']),
    py: new Set(['and','as','assert','async','await','break','class','continue','def','del','elif','else','except','finally','for','from','global','if','import','in','is','lambda','nonlocal','not','or','pass','raise','return','try','while','with','yield','match','case']),
    ps1: new Set(['begin','break','catch','class','continue','data','do','dynamicparam','else','elseif','end','enum','exit','filter','finally','for','foreach','from','function','if','in','param','process','return','switch','throw','trap','try','until','using','while']),
    sh: new Set(['case','do','done','elif','else','esac','export','fi','for','function','if','in','local','readonly','return','select','then','until','while']),
    sql: new Set(['SELECT','FROM','WHERE','INSERT','INTO','VALUES','UPDATE','SET','DELETE','CREATE','TABLE','ALTER','DROP','INDEX','JOIN','LEFT','RIGHT','INNER','OUTER','ON','GROUP','BY','ORDER','HAVING','LIMIT','OFFSET','AS','AND','OR','NOT','IN','IS','NULL','DISTINCT','UNION','ALL','CASE','WHEN','THEN','ELSE','END','PRIMARY','KEY','FOREIGN','REFERENCES']),
    go: new Set(['break','case','chan','const','continue','default','defer','else','fallthrough','for','func','go','goto','if','import','interface','map','package','range','return','select','struct','switch','type','var']),
    rs: new Set(['as','async','await','break','const','continue','crate','dyn','else','enum','extern','fn','for','if','impl','in','let','loop','match','mod','move','mut','pub','ref','return','self','Self','static','struct','super','trait','type','unsafe','use','where','while'])
  };
  KEYWORDS.ts = KEYWORDS.js;

  const LITERALS = new Set(['true','false','null','undefined','None','True','False','NaN','Infinity','$true','$false','$null']);

  function detectLang(langOrPath) {
    if (!langOrPath) return '';
    const raw = String(langOrPath).trim().toLowerCase();
    if (EXT_MAP[raw]) return EXT_MAP[raw];
    const dot = raw.lastIndexOf('.');
    if (dot >= 0) {
      const ext = raw.slice(dot + 1);
      if (EXT_MAP[ext]) return EXT_MAP[ext];
    }
    return '';
  }

  function makeTok(cls, text) {
    const span = document.createElement('span');
    span.className = 'hl-' + cls;
    span.textContent = text;
    return span;
  }

  function appendJson(frag, text) {
    const re = /("(?:\\.|[^"\\])*")(\s*:)?|\b(true|false|null)\b|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g;
    let last = 0, m;
    while ((m = re.exec(text)) !== null) {
      if (m.index > last) frag.append(document.createTextNode(text.slice(last, m.index)));
      if (m[1]) {
        frag.append(makeTok(m[2] ? 'prop' : 'str', m[1]));
        if (m[2]) frag.append(document.createTextNode(m[2]));
      } else if (m[3]) {
        frag.append(makeTok('lit', m[3]));
      } else {
        frag.append(makeTok('num', m[0]));
      }
      last = re.lastIndex;
    }
    if (last < text.length) frag.append(document.createTextNode(text.slice(last)));
  }

  function appendCss(frag, text) {
    const re = /(\/\*[\s\S]*?\*\/)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|(#[0-9a-fA-F]{3,8}\b)|(\b\d+(?:\.\d+)?(?:px|rem|em|vh|vw|dvh|%|ms|s|deg)?\b)|([a-zA-Z_-][a-zA-Z0-9_-]*)(?=\s*:)|(@[a-zA-Z-]+)/g;
    let last = 0, m;
    while ((m = re.exec(text)) !== null) {
      if (m.index > last) frag.append(document.createTextNode(text.slice(last, m.index)));
      if (m[1]) frag.append(makeTok('com', m[1]));
      else if (m[2]) frag.append(makeTok('str', m[2]));
      else if (m[3] || m[4]) frag.append(makeTok('num', m[0]));
      else if (m[5]) frag.append(makeTok('prop', m[5]));
      else if (m[6]) frag.append(makeTok('kw', m[6]));
      last = re.lastIndex;
    }
    if (last < text.length) frag.append(document.createTextNode(text.slice(last)));
  }

  function appendHtml(frag, text) {
    const re = /(<!--[\s\S]*?-->)|(<\/?[a-zA-Z][a-zA-Z0-9:-]*)|(\/?>)|(\s[a-zA-Z_:][a-zA-Z0-9_.:-]*)(=)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')/g;
    let last = 0, m;
    while ((m = re.exec(text)) !== null) {
      if (m.index > last) frag.append(document.createTextNode(text.slice(last, m.index)));
      if (m[1]) frag.append(makeTok('com', m[1]));
      else if (m[2] || m[3]) frag.append(makeTok('kw', m[0]));
      else if (m[4]) {
        frag.append(makeTok('prop', m[4]), document.createTextNode(m[5]));
      } else if (m[6]) frag.append(makeTok('str', m[6]));
      last = re.lastIndex;
    }
    if (last < text.length) frag.append(document.createTextNode(text.slice(last)));
  }

  function appendYaml(frag, text) {
    const re = /(#[^\n]*)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|^(\s*-?\s*)([A-Za-z0-9_.-]+)(\s*:)|\b(true|false|null|yes|no)\b|\b\d+(?:\.\d+)?\b/gm;
    let last = 0, m;
    while ((m = re.exec(text)) !== null) {
      if (m.index > last) frag.append(document.createTextNode(text.slice(last, m.index)));
      if (m[1]) frag.append(makeTok('com', m[1]));
      else if (m[2]) frag.append(makeTok('str', m[2]));
      else if (m[4]) {
        if (m[3]) frag.append(document.createTextNode(m[3]));
        frag.append(makeTok('prop', m[4]), document.createTextNode(m[5]));
      } else if (m[6]) frag.append(makeTok('lit', m[6]));
      else frag.append(makeTok('num', m[0]));
      last = re.lastIndex;
    }
    if (last < text.length) frag.append(document.createTextNode(text.slice(last)));
  }

  function appendCode(frag, text, lang) {
    const kwSet = KEYWORDS[lang] ?? KEYWORDS.js;
    const isSql = lang === 'sql';
    const hashComment = lang === 'py' || lang === 'sh' || lang === 'ps1';
    const re = hashComment
      ? /(#[^\n]*)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`)|(\$[A-Za-z_][A-Za-z0-9_:]*)|\b(0x[0-9a-fA-F]+|\d+(?:\.\d+)?)\b|\b([A-Za-z_][A-Za-z0-9_]*)\b(?=\s*\()|\b([A-Za-z_][A-Za-z0-9_]*)\b/g
      : /(\/\/[^\n]*|\/\*[\s\S]*?\*\/|--[^\n]*)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`)|\b(0x[0-9a-fA-F]+|\d+(?:\.\d+)?(?:n|u|l|f|m)?)\b|\b([A-Za-z_][A-Za-z0-9_]*)\b(?=\s*\()|\b([A-Za-z_][A-Za-z0-9_]*)\b/g;

    let last = 0, m;
    while ((m = re.exec(text)) !== null) {
      if (m.index > last) frag.append(document.createTextNode(text.slice(last, m.index)));
      if (m[1]) {
        if (m[1].startsWith('--') && !isSql) frag.append(document.createTextNode(m[1]));
        else frag.append(makeTok('com', m[1]));
      } else if (m[2]) {
        frag.append(makeTok('str', m[2]));
      } else if (hashComment && m[3]) {
        frag.append(makeTok(LITERALS.has(m[3].toLowerCase()) ? 'lit' : 'prop', m[3]));
      } else {
        const num = hashComment ? m[4] : m[3];
        const fn = hashComment ? m[5] : m[4];
        const ident = hashComment ? m[6] : m[5];
        if (num) {
          frag.append(makeTok('num', num));
        } else if (fn) {
          const check = isSql ? fn.toUpperCase() : fn;
          frag.append(makeTok(kwSet.has(check) ? 'kw' : 'fn', fn));
        } else if (ident) {
          const check = isSql ? ident.toUpperCase() : (lang === 'ps1' ? ident.toLowerCase() : ident);
          if (kwSet.has(check)) frag.append(makeTok('kw', ident));
          else if (LITERALS.has(ident)) frag.append(makeTok('lit', ident));
          else if (/^[A-Z][A-Za-z0-9_]*$/.test(ident) && ident.length > 1) frag.append(makeTok('type', ident));
          else frag.append(document.createTextNode(ident));
        }
      }
      last = re.lastIndex;
    }
    if (last < text.length) frag.append(document.createTextNode(text.slice(last)));
  }

  function highlightToFragment(code, langOrPath, maxChars = 40000) {
    const frag = document.createDocumentFragment();
    const text = String(code ?? '');
    if (!text) return frag;
    const lang = detectLang(langOrPath);
    if (!lang || text.length > maxChars || lang === 'md') {
      frag.append(document.createTextNode(text));
      return frag;
    }
    if (lang === 'json') appendJson(frag, text);
    else if (lang === 'css') appendCss(frag, text);
    else if (lang === 'html') appendHtml(frag, text);
    else if (lang === 'yaml') appendYaml(frag, text);
    else appendCode(frag, text, lang);
    return frag;
  }

  function highlightLine(line, langOrPath) {
    return highlightToFragment(line, langOrPath, 1000);
  }

  window.TetraHighlight = {
    detectLang,
    highlight: highlightToFragment,
    highlightLine
  };
})();
