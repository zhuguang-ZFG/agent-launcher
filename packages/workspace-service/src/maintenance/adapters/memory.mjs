// Checkpoint bytes can be verified offline. Activation needs the owning service.
export default function memory({ checkpoint }) {
    const writer = checkpoint('memory', /.+/);
    return { status: writer ? 'isolated' : 'absent', files: writer?.immutableFileRefs.length ?? 0,
        requires: 'forget-ledger-anchor' };
}
