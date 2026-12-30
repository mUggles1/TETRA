function composeContext(header, sections, instruction, limit) {
    const fixed = [header, ...sections.map(s => s.label + '\n'), instruction].join('\n');
    const available = limit - fixed.length;
    if (available < 0)
        throw new Error('必要内容超出交接容量，请缩短原始任务或重点后重试。');
    const marker = '\n…[已节选，请核对原文]…\n';
    const minimum = body => Math.min(100, body.length);
    if (sections.reduce((n, s) => n + minimum(s.body), 0) > available)
        throw new Error('必要内容超出交接容量，请缩短原始任务或重点后重试。');

    // Start at each section's required floor, then distribute spare capacity
    // among sections ordered by length. A section receives its fair share of
    // the remaining capacity, capped at its remaining body length; this avoids
    // allocating the same odd unit to more than one section.
    const quotas = sections.map(s => minimum(s.body));
    let left = available - quotas.reduce((n, q) => n + q, 0);
    let remainingCount = sections.filter((s, i) => quotas[i] < s.body.length).length;
    const order = sections.map((s, i) => ({index: i, length: s.body.length}))
        .filter(item => quotas[item.index] < item.length)
        .sort((a, b) => a.length - b.length || a.index - b.index);
    for (const item of order) {
        const floor = minimum(sections[item.index].body);
        const quota = Math.min(item.length, floor + Math.floor(left / remainingCount));
        quotas[item.index] = quota;
        left -= quota - floor;
        remainingCount -= 1;
    }
    function excerpt(body, quota) {
        if (body.length <= quota) return body;
        const content = quota - marker.length;
        const headLength = Math.ceil(content / 2);
        const tailLength = Math.floor(content / 2);
        const head = body.slice(0, headLength).replace(/[\uD800-\uDBFF]$/, '');
        const tail = body.slice(-tailLength).replace(/^[\uDC00-\uDFFF]/, '');
        // The quota is measured in UTF-16 code units, matching String.length.
        // The boundary cleanup may remove one code unit, never an emoji half.
        return head + marker + tail;
    }
    return [header, ...sections.map((s, i) => s.label + '\n' + excerpt(s.body, quotas[i])), instruction].join('\n');
}
