export default function workspaces({ checkpoint, manifest }) {
    const state = checkpoint('workspace-store', /^state\.json$/, ['state.json']);
    if (!state || state.cursor !== state.immutableFileRefs[0].hash) throw Error('BackupIntegrityFailed');
    return { status: 'bytes-verified', externalMappingsRequired: manifest.externalRefs.length };
}
