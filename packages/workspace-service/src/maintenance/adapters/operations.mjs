export default function operations({ checkpoint }) {
    const writer = checkpoint('operation-journal', /^journal\.json$/, ['journal.json']);
    if (writer && !writer.dependencyRefs.some(d => d.kind === 'writer' && d.writerId === 'workspace-store')) {
        throw Error('BackupDependencyMissing');
    }
    return { status: writer ? 'history-only' : 'absent', replay: false };
}
