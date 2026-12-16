import { createHash } from "node:crypto";

/** Prepare logical output metadata and buffers for the build publisher. No authority is issued here. */
export function splitFirmwareOutput(path: string, bytes: Uint8Array) {
    if (!/^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*\.bin$/u.test(path) || !(bytes instanceof Uint8Array)
        || bytes.length === 0 || bytes.length > 16 * 1024 * 1024) throw new Error("invalid firmware output");
    const digest = (data: Uint8Array) => createHash("sha256").update(data).digest("hex");
    const size = bytes.length;
    const split = size > 8 * 1024 * 1024;
    const step = split ? 4 * 1024 * 1024 : size;
    const files = [];
    for (let offset = 0; offset < size; offset += step) {
        files.push({ path: split ? path + ".part" + files.length : path,
            bytes: Buffer.from(bytes.subarray(offset, offset + step)) });
    }
    return { files, metadata: { path, size, sha256: digest(bytes),
        ...(split ? { parts: files.map(file => digest(file.bytes)) } : {}) } };
}
