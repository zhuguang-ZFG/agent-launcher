// Checkpoint bytes can be verified offline. Activation needs the owning service.
export default function models({ checkpoint }) {
    const writer = checkpoint('models', /.+/);
    return { status: writer ? 'isolated' : 'absent', files: writer?.immutableFileRefs.length ?? 0,
        requires: 'model-profile-rebind' };
}
