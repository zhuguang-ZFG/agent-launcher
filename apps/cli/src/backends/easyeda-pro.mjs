import { ChipdeckError } from '../errors.mjs';

// EasyEDA Pro 1.x text records. Never infer symbol pins from wire geometry.
export function inspectEasyEda(text, path, sourceDigest, ref) {
    const components = new Map(), nets = new Set(), wires = new Set(), attributes = [], pads = [];
    let kind, version, line = 0;
    function invalid() {
        throw new ChipdeckError('InvalidInput', '立创专业版 SCH/PCB 记录无效或版本不支持，行 ' + line);
    }
    const valid = s => typeof s === 'string' && s.length > 0 && s.length <= 256 && !/[\x00-\x1f\x7f-\x9f]/u.test(s);
    for (const match of text.matchAll(/[^\n]*(?:\n|$)/g)) {
        if (++line > 150000) invalid();
        if (!match[0].trim()) continue;
        let r;
        try { r = JSON.parse(match[0]); } catch { invalid(); }
        if (!Array.isArray(r) || !valid(r[0])) invalid();
        const [tag, id] = r;
        if (!kind) {
            if (tag !== 'DOCTYPE' || !['SCH', 'PCB'].includes(id) || typeof r[2] !== 'string' || !/^\d+\.\d+$/.test(r[2])) invalid();
            if (!r[2].startsWith('1.')) throw new ChipdeckError('CapabilityUnsupported', '立创专业版 SCH/PCB 仅支持 1.x 文本记录');
            kind = id;
            version = r[2];
        } else if (tag === 'DOCTYPE') invalid();
        else if (tag === 'COMPONENT') {
            if (!valid(id) || components.has(id)) invalid();
            components.set(id, { id, line, ...(kind === 'SCH' && valid(r[2]) && { value: r[2] }) });
        } else if (tag === 'WIRE' && kind === 'SCH') {
            if (!valid(id) || wires.has(id)) invalid();
            wires.add(id);
        }
        else if (tag === 'ATTR') {
            const [owner, key, value] = kind === 'SCH' ? [r[2], r[3], r[4]] : [r[3], r[7], r[8]];
            if (['Designator', 'Footprint', 'NET'].includes(key) && valid(value)) attributes.push({ owner, key, value, line });
        } else if (kind === 'PCB' && tag === 'NET' && valid(id)) nets.add(id);
        else if (kind === 'PCB' && tag === 'PAD_NET') {
            if (!valid(id) || !valid(r[2])) invalid();
            pads.push({ id, number: r[2], net: r[3], line });
        }
    }
    if (!kind || !(components.size || wires.size || nets.size)) invalid();
    for (const a of attributes) {
        if (a.key === 'NET' && wires.has(a.owner)) nets.add(a.value);
        const component = components.get(a.owner);
        if (!component || a.key === 'NET') continue;
        if (component[a.key] && component[a.key] !== a.value) invalid();
        component[a.key] = a.value;
    }
    const symbols = [...components.values()].filter(c => c.Designator);
    const hits = symbols.filter(c => c.Designator === ref);
    const pins = [], seen = new Set();
    let edges = 0;
    for (const pad of pads) {
        const key = JSON.stringify([pad.id, pad.number]);
        if (seen.has(key) || !components.has(pad.id)) invalid();
        seen.add(key);
        const net = nets.has(pad.net) ? pad.net : null;
        if (net) edges++;
        if (hits.length === 1 && hits[0].id === pad.id) pins.push({ number: pad.number, line: pad.line,
            net, connection: net ? 'connected' : 'unknown' });
    }
    const pcb = kind === 'PCB';
    return { path, sourceDigest, format: pcb ? 'easyeda-pro-pcb' : 'easyeda-pro-schematic', version,
        parserVersion: 'easyeda-pro/1', ok: true, completeness: 'partial', components: symbols.length,
        nets: nets.size, netNames: [...nets].slice(0, 128), wires: wires.size, pins: pcb ? pads.length : null,
        edges, unresolvedChildSheets: null, diagnostics: 1, errors: 0, warnings: 1,
        diagnosticCodes: [pcb ? 'pad-net-only' : 'wire-labels-only'], functions: { evidence: [], candidates: [] },
        ...(ref && { lookup: { ref, status: hits.length === 0 ? 'not-found' : hits.length > 1 ? 'multiple' : 'partial',
            symbols: hits.slice(0, 128), pins: pins.slice(0, 128), truncated: hits.length > 128 || pins.length > 128 } }) };
}
