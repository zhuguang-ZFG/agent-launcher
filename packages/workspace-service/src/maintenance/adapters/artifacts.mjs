export default function artifacts({ checkpoint }) {
    const writer = checkpoint('content', /^(references\.json|blobs\/[a-f0-9]{64})$/, ['references.json']);
    const blobs = writer?.immutableFileRefs.filter(file => file.relativePath.startsWith('blobs/')) ?? [];
    if (blobs.some(file => file.relativePath !== 'blobs/' + file.hash)) throw Error('BackupIntegrityFailed');
    return { status: writer ? 'bytes-verified' : 'absent', blobs: blobs.length };
}
