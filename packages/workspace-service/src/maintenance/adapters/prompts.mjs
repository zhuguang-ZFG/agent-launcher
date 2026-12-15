// Checkpoint bytes can be verified offline. Activation needs the owning service.
export default function prompts({ checkpoint }) {
    const writer = checkpoint('prompts', /.+/);
    return { status: writer ? 'isolated' : 'absent', files: writer?.immutableFileRefs.length ?? 0,
        requires: 'prompt-revision-review' };
}
