import { lstatSync, realpathSync } from 'node:fs';
import { dirname, isAbsolute, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { canonicalize } from './lib/contracts/src/index.js';
import { readCommittedManifest, sha256, verifyManifestFiles } from './lib/workspace-service/src/backup/manifest.js';
import sessions from './adapters/sessions.mjs';
import operations from './adapters/operations.mjs';
import artifacts from './adapters/artifacts.mjs';
import knowledge from './adapters/knowledge.mjs';
import extensions from './adapters/extensions.mjs';
import prompts from './adapters/prompts.mjs';
import memory from './adapters/memory.mjs';
import models from './adapters/models.mjs';
import credentials from './adapters/credentials.mjs';
import workspaces from './adapters/workspaces.mjs';

const domains = { sessions, operations, artifacts, knowledge, extensions, prompts, memory, models, credentials, workspaces };
const requireValid = ok => { if (!ok) throw Error('BackupIntegrityFailed'); };
const maxManifestBytes = 16 * 1024 * 1024;

function physicalFile(path) {
    const stat = lstatSync(path);
    requireValid(stat.isFile() && stat.nlink === 1 && !relative(resolve(path), realpathSync.native(path)));
    return stat;
}

// Verify an externally pinned F10 backup without following its external
// project references, loading credentials or activating any writer.
export class DataLifecycleService {
    verifyBackup(path, digest) {
        requireValid(isAbsolute(path) && /^[a-f0-9]{64}$/.test(digest) && physicalFile(path).size <= maxManifestBytes);
        const { manifest, manifestHash } = readCommittedManifest(path);
        requireValid(digest === manifestHash && manifest.scope.rootId === manifest.sourceRootIdentity.rootId &&
            sha256(canonicalize(manifest.sourcePermissions)) === manifest.permissionSnapshotDigest);
        const writers = new Map();
        const files = new Map(manifest.files.map(file => [file.relativePath, file]));
        const seen = new Set();
        for (const writer of manifest.checkpointSet) {
            requireValid(/^[a-z][a-z0-9-]{0,63}$/.test(writer.writerId) && !writers.has(writer.writerId) &&
                writer.schemaVersion === 1 && Number.isSafeInteger(writer.generation) && writer.generation >= 0 &&
                writer.flushAcknowledged === true && writer.cursor && Array.isArray(writer.immutableFileRefs) &&
                Array.isArray(writer.dependencyRefs));
            writers.set(writer.writerId, writer);
            for (const ref of writer.immutableFileRefs) {
                const name = 'writers/' + writer.writerId + '/' + ref.relativePath;
                const file = files.get(name);
                requireValid(file && file.size === ref.size && file.hash === ref.hash && !seen.has(name.toUpperCase()));
                requireValid(name.split('/').every(part => !/[<>:"\\|?*\x00-\x1f]|[. ]$/.test(part) &&
                    !/^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)/i.test(part)));
                seen.add(name.toUpperCase());
                requireValid(physicalFile(join(dirname(path), name)).size === file.size);
            }
        }
        requireValid(seen.size === files.size && writers.has('workspace-store'));
        for (const writer of writers.values()) {
            for (const dep of writer.dependencyRefs) {
                if (dep.kind === 'writer') requireValid(writers.has(dep.writerId) && writers.get(dep.writerId).cursor === dep.cursor);
                else requireValid(dep.kind === 'content' && typeof dep.artifactId === 'string' && dep.artifactId &&
                    /^[a-f0-9]{64}$/.test(dep.digest) && files.get('writers/content/blobs/' + dep.digest)?.hash === dep.digest);
            }
        }
        verifyManifestFiles(manifest, path);
        const claimed = new Set();
        const checkpoint = (id, allowed, required = []) => {
            const writer = writers.get(id);
            if (!writer) return undefined;
            claimed.add(id);
            const refs = writer.immutableFileRefs;
            requireValid(refs.every(file => allowed.test(file.relativePath)) &&
                required.every(name => refs.some(file => file.relativePath === name)));
            return writer;
        };
        const reports = Object.entries(domains).map(([domain, inspect]) => ({ domain, ...inspect({ manifest, checkpoint }) }));
        requireValid(claimed.size === writers.size);
        return { schemaVersion: 1, readOnly: true, manifestHash, filesVerified: files.size, domains: reports };
    }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const args = process.argv.slice(2);
    try {
        if (args.length === 1 && args[0] === 'capabilities') {
            console.log(JSON.stringify({ schemaVersion: 1, readOnly: true, commands: ['verify-backup'], domains: Object.keys(domains) }));
        } else if (args.length === 5 && args[0] === 'verify-backup' && args[1] === '--manifest' && args[3] === '--sha256') {
            console.log(JSON.stringify(new DataLifecycleService().verifyBackup(args[2], args[4])));
        } else {
            console.error(JSON.stringify({ error: 'InvalidInput', readOnly: true }));
            process.exitCode = 2;
        }
    } catch {
        console.error(JSON.stringify({ error: 'BackupIntegrityFailed', readOnly: true }));
        process.exitCode = 1;
    }
}
