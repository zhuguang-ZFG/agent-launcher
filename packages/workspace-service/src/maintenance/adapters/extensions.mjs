// Checkpoint bytes can be verified offline. Activation needs the owning service.
export default function extensions({ checkpoint }) {
    const writer = checkpoint('extensions', /.+/);
    return { status: writer ? 'isolated' : 'absent', files: writer?.immutableFileRefs.length ?? 0,
        requires: 'extension-trust-review' };
}
