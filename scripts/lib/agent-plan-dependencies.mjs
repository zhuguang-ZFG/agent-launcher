// Parse only unconditional packet dependencies. Branch requirements stay in prose.
export function parsePacketDependencies(body, packetId) {
    const declarations = [...body.matchAll(/^\*\*dependsOn:\*\*([^\r\n]*)$/gm)];
    if (declarations.length !== 1) {
        throw new Error(`${packetId}: expected exactly one dependsOn declaration`);
    }
    const value = declarations[0][1].trim().replace(/[。.]$/, '');
    if (value === '无') return [];
    if (!/^[FSE]\d{2}(?:\s*[、,]\s*[FSE]\d{2})*$/.test(value)) {
        throw new Error(`${packetId}: dependsOn must contain only packet IDs or 无; move branch conditions to 依赖说明`);
    }
    const dependencies = value.split(/\s*[、,]\s*/);
    if (new Set(dependencies).size !== dependencies.length) {
        throw new Error(`${packetId}: duplicate unconditional dependency`);
    }
    if (dependencies.includes(packetId)) {
        throw new Error(`${packetId}: cannot depend on itself`);
    }
    return dependencies;
}
