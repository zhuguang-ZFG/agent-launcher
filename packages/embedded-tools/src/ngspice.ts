import { createHash } from 'node:crypto';

export function localSimulationLines(data: ReturnType<typeof parseOperatingPoint>) {
    return [
        'ngspice 直流工作点仿真 · ' + data.temperatureC + ' °C · 未经实板测量',
        ...[...data.voltages, ...data.currents].map(row => row.name + '  ' + row.value + ' ' + row.unit + '  （第 ' + row.line + ' 行）'),
        '本地日志，来源未核验 · SHA-256 ' + data.sourceDigest,
    ];
}

export function parseOperatingPoint(bytes: Uint8Array) {
    const invalid = () => new Error('ngspice 直流工作点输出不完整、含诊断或格式不支持');
    if (bytes.length > 1024 * 1024) throw invalid();
    const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
    if (/\b(?:error|failed|fatal|warning|aborted|nan|infinity)\b/iu.test(text)) throw invalid();
    const lines = text.split(/\r?\n/u).map(line => line.trim());
    const single = (pattern: RegExp) => {
        const index = lines.findIndex(line => pattern.test(line));
        if (index < 0 || lines.slice(index + 1).some(line => pattern.test(line))) throw invalid();
        return index;
    };
    const temp = single(/^Doing analysis at TEMP = /u);
    const temperatureC = Number(lines[temp].split(/\s+/u)[5]);
    const rows = single(/^No\. of Data Rows/u);
    const nodes = single(/^Node\s+Voltage$/u);
    const sources = single(/^Source\s+Current$/u);
    const end = single(/^Total analysis time \(seconds\)/u);
    if (!Number.isFinite(temperatureC) || !/^No\. of Data Rows\s*:\s*1$/u.test(lines[rows]) ||
        !(temp < rows && rows < nodes && nodes < sources && sources < end)) throw invalid();
    function table(start: number, stop: number, unit: 'V' | 'A') {
        const seen = new Set<string>();
        const values = [];
        for (let i = start + 1; i < stop; i++) {
            const line = lines[i];
            if (!line && values.length && unit === 'A') break;
            if (!line || /^-+\s+-+$/u.test(line)) continue;
            const match = /^([a-zA-Z0-9_.:+#-]{1,96})\s+([+-]?\d+(?:\.\d+)?(?:e[+-]?\d+)?)$/iu.exec(line);
            if (!match || !Number.isFinite(Number(match[2])) || seen.has(match[1]) || values.length >= 256) throw invalid();
            seen.add(match[1]);
            values.push({ name: match[1], value: Number(match[2]), unit, line: i + 1 });
        }
        if (!values.length) throw invalid();
        return values;
    }
    return { format: 'ngspice-op', evidenceKind: 'simulation', measured: false, temperatureC,
        sourceDigest: createHash('sha256').update(bytes).digest('hex'),
        voltages: table(nodes, sources, 'V'), currents: table(sources, end, 'A') };
}
