import { createHash } from 'node:crypto';

export function parseErcReport(bytes: Uint8Array) {
    const invalid = () => new Error('invalid KiCad ERC report');
    const text = new TextDecoder('utf8', { fatal: true }).decode(bytes);
    const data = JSON.parse(text);
    if (data?.$schema !== 'https://schemas.kicad.org/erc.v1.json' || !Array.isArray(data.sheets) || !data.sheets.length ||
        typeof data.kicad_version !== 'string' || typeof data.source !== 'string' || !data.source.endsWith('.kicad_sch') ||
        !Array.isArray(data.included_severities) || !['error', 'warning'].every(level => data.included_severities.includes(level)) ||
        !Array.isArray(data.ignored_checks)) throw invalid();
    let errors = 0, warnings = 0;
    const findings: { sheet: string; severity: string; type: string; description: string; items: string[] }[] = [];
    for (const sheet of data.sheets) {
        if (typeof sheet?.path !== 'string' || !Array.isArray(sheet.violations)) throw invalid();
        for (const issue of sheet.violations) {
            if (typeof issue?.description !== 'string' || typeof issue.type !== 'string' || !Array.isArray(issue.items) ||
                issue.items.some((item: { description?: unknown }) => typeof item?.description !== 'string')) throw invalid();
            if (issue.severity === 'error') errors++;
            else if (issue.severity === 'warning') warnings++;
            else throw invalid();
            if (findings.length < 100) findings.push({ sheet: sheet.path, severity: issue.severity, type: issue.type,
                description: issue.description, items: issue.items.map((item: { description: string }) => item.description) });
        }
    }
    return { format: 'kicad-erc', provenance: 'local-unverified', source: data.source as string,
        version: data.kicad_version as string, sourceDigest: createHash('sha256').update(bytes).digest('hex'),
        errors, warnings, ignoredChecks: data.ignored_checks.length, findings, truncated: errors + warnings > findings.length };
}

export function ercLines(report: ReturnType<typeof parseErcReport>) {
    return [
        'KiCad ERC · ' + report.errors + ' 个错误 · ' + report.warnings + ' 个警告 · 忽略 ' + report.ignoredChecks + ' 项检查',
        ...report.findings.map(item => [item.severity, item.sheet, item.type, item.description, ...item.items].join('  ')
            .replace(/[\x00-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/gu, ' ').slice(0, 512)),
        ...(report.truncated ? ['仅展示前 100 条'] : []),
        '本地报告，来源与工程版本未核验 · SHA-256 ' + report.sourceDigest,
    ];
}
