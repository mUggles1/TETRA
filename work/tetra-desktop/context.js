function composeContext(header, sections, instruction, limit) {
    const fixed = [header, ...sections.map(s => s.label + '\n'), instruction].join('\n');
    const quota = Math.floor((limit - fixed.length) / Math.max(1, sections.length));
    if (fixed.length > limit || sections.some(s => Math.min(100, s.body.length) > quota))
        throw new Error('必要内容超出交接容量，请缩短原始任务或重点后重试。');
    function excerpt(body) {
        if (body.length <= quota) return body;
        const marker = '\n…[已节选，请核对原文]…\n';
        const n = Math.floor((quota - marker.length) / 2);
        return body.slice(0,n).replace(/[\uD800-\uDBFF]$/, '') + marker +
            body.slice(-n).replace(/^[\uDC00-\uDFFF]/, '');
    }
    return [header, ...sections.map(s => s.label + '\n' + excerpt(s.body)), instruction].join('\n');
}
