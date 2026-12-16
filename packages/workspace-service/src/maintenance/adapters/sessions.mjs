export default function sessions({ checkpoint }) {
    const events = checkpoint('session-events', /^sessions\/[^/]+\.json$/);
    const pi = checkpoint('pi-session', /^pi\/.+$/);
    return { status: events || pi ? 'history-only' : 'absent',
        eventFiles: events?.immutableFileRefs.length ?? 0, piFiles: pi?.immutableFileRefs.length ?? 0 };
}
