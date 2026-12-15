export default function credentials({ manifest }) {
    if (manifest.credentialRefs.length && !manifest.excludedScopes.includes('credential-secrets')) {
        throw Error('BackupIntegrityFailed');
    }
    return { status: manifest.credentialRefs.length ? 'rebind' : 'absent', references: manifest.credentialRefs.length };
}
