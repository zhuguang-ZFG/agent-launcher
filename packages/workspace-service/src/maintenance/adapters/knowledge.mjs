// Checkpoint bytes can be verified offline. Activation needs the owning service.
export default function knowledge({ checkpoint }) {
    const writer = checkpoint('knowledge', /.+/);
    return { status: writer ? 'isolated' : 'absent', files: writer?.immutableFileRefs.length ?? 0,
        requires: 'source-permission-review' };
}
