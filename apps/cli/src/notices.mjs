import { lstatSync, readFileSync, realpathSync } from "node:fs";
import { basename, dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { sha256Hex } from "./args.mjs";
import { ChipdeckError } from "./errors.mjs";

export function readNotices() {
    const app = fileURLToPath(new URL("../", import.meta.url));
    const source = basename(app) === "cli" && basename(dirname(app)) === "apps";
    // Windows may load the CLI through an 8.3 name or a directory junction.
    const root = realpathSync.native(source ? dirname(dirname(app)) : dirname(app));
    const decoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });
    return ["LICENSE", "NOTICE", "PI-LICENSE.txt"].map(path => {
        const file = join(root, source && path === "PI-LICENSE.txt" ? "vendor/pi/LICENSE" : path);
        try {
            if (!lstatSync(file).isFile() || relative(file, realpathSync.native(file)) !== "") throw new Error();
            const bytes = readFileSync(file);
            const text = decoder.decode(bytes);
            if (!text.trim() || text.includes("\0")) throw new Error();
            return { path, sha256: sha256Hex(bytes), text };
        } catch {
            throw new ChipdeckError("CapabilityUnavailable", `无法读取许可声明 ${path}，请检查同版本文件是否完整。`);
        }
    });
}
