import { ChipdeckError } from '../errors.mjs';

function invalid(kind, line) {
    throw new ChipdeckError('InvalidInput', kind + ' 内容无效或超出读取上限' + (line ? '，行 ' + line : ''));
}

function unsupported(message) {
    throw new ChipdeckError('CapabilityUnsupported', message);
}

// A single physical line per record keeps each reported component directly locatable.
function csvRecord(record, line) {
    const cell = /(?:"((?:[^"]|"")*)"|([^",]*))(,|$)/y;
    const fields = [];
    while (true) {
        const match = cell.exec(record);
        if (!match || fields.length >= 64) invalid('BOM', line);
        const value = match[1] === undefined ? match[2].trim() : match[1].replaceAll('""', '"');
        if (value.length > 256 || /[\x00-\x1f\x7f-\x9f]/u.test(value)) invalid('BOM', line);
        fields.push(value);
        if (!match[3]) return fields;
    }
}

function bom(text) {
    const records = text.split(/\r?\n/u);
    if (!records.at(-1)) records.pop();
    if (records.length < 2 || records.length > 10001) invalid('BOM');
    const aliases = new Map([['designator', 'ref'], ['reference', 'ref'], ['ref', 'ref'], ['qty', 'quantity']]);
    const header = csvRecord(records[0], 1).map(name => aliases.get(name.toLowerCase()) ?? name.toLowerCase());
    if (!header.includes('ref') || !header.some(name => ['value', 'footprint', 'quantity'].includes(name)) ||
        header.includes('') || new Set(header).size !== header.length) invalid('BOM', 1);
    const seen = new Set();
    const rows = records.slice(1).map((record, index) => {
        const line = index + 2;
        const fields = csvRecord(record, line);
        const ref = fields[header.indexOf('ref')];
        if (fields.length !== header.length || !ref || !/^[A-Za-z][A-Za-z0-9_.-]{0,63}$/u.test(ref) || seen.has(ref)) invalid('BOM', line);
        seen.add(ref);
        const row = { ref, line };
        for (const name of ['value', 'footprint', 'quantity']) {
            const field = fields[header.indexOf(name)];
            if (!field) continue;
            if (name === 'quantity' && !/^[1-9]\d{0,8}$/u.test(field)) invalid('BOM', line);
            row[name] = name === 'quantity' ? Number(field) : field;
        }
        return row;
    });
    return { format: 'bom-csv', diagnostic: 'component-fields-only', rows };
}

// XML subset for Eagle's drawing/schematic tree. The conventional DTD marker
// is inert; no DTD, entity definitions or referenced files are loaded.
function eagle(text) {
    const stack = [], rows = [], labels = [], seen = new Set();
    let version, offset = 0, line = 1, sheet = 0, schematic = false, dtd = false;
    const fail = () => invalid('Eagle XML', line);
    const decode = value => value.replace(/&(?:amp;|quot;|apos;|lt;|gt;)?/gu, entity => {
        if (entity === '&') fail();
        return { '&amp;': '&', '&quot;': '"', '&apos;': "'", '&lt;': '<', '&gt;': '>' }[entity];
    });
    function advance(chunk) {
        offset += chunk.length;
        for (const c of chunk) if (c === '\n') line++;
    }
    function take(pattern) {
        pattern.lastIndex = offset;
        const match = pattern.exec(text);
        if (match) advance(match[0]);
        return match;
    }
    if (/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]/u.test(text)) fail();
    take(/<\?xml\s+version="1\.0"(?:\s+encoding="UTF-8")?\s*\?>/iy);
    while (offset < text.length) {
        const start = line;
        if (take(/<!--(?:[^-]|-(?!-))*-->/y)) continue;
        if (!version && !dtd && take(/<!DOCTYPE\s+eagle\s+SYSTEM\s+"eagle\.dtd"\s*>/y)) {
            dtd = true;
            continue;
        }
        const content = take(/[^<]+/y);
        if (content) {
            if (content[0].includes(']]>') || (!stack.length && content[0].trim())) fail();
            decode(content[0]);
            continue;
        }
        const close = take(/<\/([\w.-]+)\s*>/y);
        if (close) {
            if (stack.pop() !== close[1]) fail();
            continue;
        }
        const open = take(/<([A-Za-z_][\w.-]*)/y);
        if (!open || stack.length >= 64) fail();
        const tag = open[1], attrs = Object.create(null);
        let attribute;
        while ((attribute = take(/\s+([A-Za-z_][\w.-]*)\s*=\s*(?:"([^"<]*)"|'([^'<]*)')/y))) {
            if (attribute[1] in attrs) fail();
            const field = decode(attribute[2] ?? attribute[3]);
            if (field.length > 4096) fail();
            attrs[attribute[1]] = field;
        }
        const end = take(/\s*(\/?)>/y);
        if (!end) fail();
        if (!stack.length) {
            if (version || tag !== 'eagle' || !/^\d+\.\d+(?:\.\d+)?$/u.test(attrs.version)) fail();
            version = attrs.version;
            if (!/^[6-9]\./u.test(version)) unsupported('仅支持 Eagle 6–9 XML 原理图');
        }
        stack.push(tag);
        const path = stack.join('/');
        if (path === 'eagle/drawing/schematic') {
            if (schematic) fail();
            schematic = true;
        } else if (path === 'eagle/drawing/schematic/parts/part') {
            const { name: ref, library, deviceset, device, value } = attrs;
            if (!ref || !library || !deviceset || device === undefined || seen.has(ref) || rows.length >= 10000) fail();
            seen.add(ref);
            rows.push({ ref, library, deviceset, device, ...(value && { value }), line: start });
        } else if (path === 'eagle/drawing/schematic/sheets/sheet') {
            sheet++;
        } else if (path === 'eagle/drawing/schematic/sheets/sheet/nets/net') {
            if (!attrs.name || labels.length >= 10000) fail();
            labels.push({ name: attrs.name, sheet, line: start });
        }
        if (end[1]) stack.pop();
    }
    if (stack.length || !schematic || (!rows.length && !labels.length)) fail();
    return { format: 'eagle-schematic', version, diagnostic: 'parts-and-net-labels-only', rows, labels };
}

// Plain ASCII PDFs with a classic xref, a flat page tree and one unfiltered
// text stream per page. Follow the page references, never scrape the file.
function pdfSummary(text) {
    const fail = () => invalid('PDF');
    const limited = () => unsupported('仅支持 PDF 1.x 传统交叉引用表、单层页面树和未压缩 ASCII 文本');
    const version = /^%PDF-(\d+\.\d+)\r?\n/u.exec(text)?.[1];
    if (!version) fail();
    if (!/^1\.[0-7]$/u.test(version) || /[^\x09\x0a\x0d\x20-\x7e]/u.test(text)) limited();
    const footer = /\bstartxref\s+(\d+)\s+%%EOF\s*$/u.exec(text);
    if (!footer) fail();
    const xref = Number(footer[1]);
    const table = text.slice(xref, footer.index).trimEnd().split(/\r?\n/u);
    if (table[0] !== 'xref') fail();
    const count = Number(/^0 (\d+)$/u.exec(table[1])?.[1]);
    if (!Number.isInteger(count) || count < 5 || count > 512 || table[2]?.trimEnd() !== '0000000000 65535 f') fail();
    if (table[count + 2] !== 'trailer') fail();
    const trailer = table.slice(count + 3).join(' ');
    const root = /^<<\s*\/Size\s+(\d+)\s*\/Root\s+(\d+) 0 R\s*>>$/u.exec(trailer);
    if (!root) limited();
    if (Number(root[1]) !== count) fail();
    const offsets = [];
    for (let i = 1; i < count; i++) {
        const row = /^(\d{10}) 00000 n ?$/u.exec(table[i + 2]);
        if (!row || Number(row[1]) >= xref) fail();
        offsets.push({ id: String(i), start: Number(row[1]) });
    }
    offsets.sort((a, b) => a.start - b.start);
    const objects = new Map();
    for (const [i, { id, start }] of offsets.entries()) {
        const object = text.slice(start, offsets[i + 1]?.start ?? xref).trimEnd();
        const header = id + ' 0 obj';
        if (!object.startsWith(header) || !object.endsWith('endobj')) fail();
        objects.set(id, object.slice(header.length, -6).trim());
    }
    function object(id) {
        if (!objects.has(id)) fail();
        return objects.get(id);
    }
    const pagesId = /^<<\s*\/Type\s*\/Catalog\s*\/Pages\s+(\d+) 0 R\s*>>$/u.exec(object(root[2]))?.[1];
    if (!pagesId) limited();
    const tree = /^<<\s*\/Type\s*\/Pages\s*\/Kids\s*\[([0-9 R\s]+)\]\s*\/Count\s+(\d+)\s*>>$/u.exec(object(pagesId));
    if (!tree || !/^(?:\d+ 0 R\s*)+$/u.test(tree[1].trim())) limited();
    const pages = [...tree[1].matchAll(/(\d+) 0 R/gu)].map(m => m[1]);
    if (!pages.length || pages.length !== Number(tree[2]) || new Set(pages).size !== pages.length) fail();
    const excerpts = [];
    for (const [index, id] of pages.entries()) {
        const page = /^<<\s*\/Type\s*\/Page\s*\/Parent\s+(\d+) 0 R\s*\/MediaBox\s*\[0 0 [1-9]\d* [1-9]\d*\]\s*\/Contents\s+(\d+) 0 R\s*\/Resources\s*<<\s*\/Font\s*<<\s*\/(\w+)\s+(\d+) 0 R\s*>>\s*>>\s*>>$/u.exec(object(id));
        if (!page) limited();
        const [, parentId, streamId, fontName, fontId] = page;
        if (parentId !== pagesId) fail();
        const stream = /^<<\s*\/Length\s+(\d+)\s*>>\s*stream\r?\n/u.exec(object(streamId));
        if (!stream) limited();
        const body = object(streamId).slice(stream[0].length);
        const size = Number(stream[1]);
        if (!/^(?:\r?\n)?endstream$/u.test(body.slice(size))) fail();
        const content = body.slice(0, size);
        if (!/^<<\s*\/Type\s*\/Font\s*\/Subtype\s*\/Type1\s*\/BaseFont\s*\/(?:Helvetica|Times-Roman|Courier)\s*>>$/u.test(object(fontId))) limited();
        const block = /\s*BT\s+\/(\w+)\s+\d+(?:\.\d+)?\s+Tf\s+(?:-?\d+(?:\.\d+)?\s+-?\d+(?:\.\d+)?\s+Td\s+)?\(((?:[^()\\]|\\[()\\]){1,512})\)\s*Tj\s+ET\s*/y;
        while (block.lastIndex < content.length) {
            const match = block.exec(content);
            if (!match || fontName !== match[1] || !match[2].trim() || excerpts.length >= 128) limited();
            excerpts.push({ page: index + 1, streamObject: Number(streamId), text: match[2].replace(/\\([()\\])/gu, '$1') });
        }
        if (!size) fail();
    }
    return { format: 'pdf-summary', version, diagnostic: 'explicit-text-only', excerpts };
}

export function inspectOtherFormat(text, ref, limit) {
    let parsed;
    if (text.startsWith('%PDF-')) {
        if (ref) invalid('PDF 不支持位号查询');
        parsed = pdfSummary(text);
    } else if (/^\s*<(?:\?xml\b|!DOCTYPE\s+eagle\b|eagle\b)/u.test(text)) {
        parsed = eagle(text);
    } else if (/(?:^|,)\s*"?(?:designator|reference|ref)"?\s*(?:,|$)/iu.test(text.split('\n', 1)[0])) {
        parsed = bom(text);
    } else return;
    const { format, version, diagnostic, rows = [], labels = [], excerpts = [] } = parsed;
    const selected = ref ? rows.filter(row => row.ref === ref) : rows;
    const result = { format, version, parserVersion: format + '/1', ok: true, completeness: 'partial',
        diagnostics: 1, errors: 0, warnings: 1, diagnosticCodes: [diagnostic], components: rows.length,
        pins: null, nets: labels.length, edges: 0, rows: [], labels: [], excerpts: [], truncated: false,
        ...(ref && { ref, refStatus: selected.length ? 'partial' : 'not-found' }) };
    let remaining = limit - Buffer.byteLength(JSON.stringify(result));
    for (const [key, values] of [['rows', selected], ['labels', labels], ['excerpts', excerpts]]) {
        for (const item of values) {
            remaining -= Buffer.byteLength(JSON.stringify(item)) + 1;
            if (remaining < 0 || result[key].length >= 128) {
                if (!result.rows.length && !result.labels.length && !result.excerpts.length) invalid(format);
                result.truncated = true;
                break;
            }
            result[key].push(item);
        }
    }
    return result;
}
