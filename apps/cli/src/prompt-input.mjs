// 单次 UTF-8 提示输入：严格解码、拒绝 BOM/超限/空输入；错误不回显正文。
// 终端安全凭据不在此读取：S02/S04 handler 未交接，凭据不进入本进程。

import { readFileSync, statSync } from "node:fs";
import { ChipdeckError } from "./errors.mjs";

export const MAX_PROMPT_BYTES = 1024 * 1024;

function decodeStrict(bytes, label) {
    // TextDecoder 默认吞掉前导 BOM，必须在字节层拒绝。
    if (bytes.length >= 3 && bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf) {
        throw new ChipdeckError("InvalidInput", `${label}带 BOM；去掉 BOM 后重试，未回显正文`);
    }
    let text;
    try {
        text = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    } catch {
        throw new ChipdeckError("InvalidInput", `${label}不是合法 UTF-8；未回显正文`);
    }
    return text;
}

function requirePrompt(text, source) {
    if (text.trim().length === 0) {
        throw new ChipdeckError("InvalidInput", `提示为空（${source}）；不等待、不发起代理运行`);
    }
    return text;
}

export function readPromptFile(filePath) {
    let size;
    try {
        size = statSync(filePath).size;
    } catch (error) {
        throw new ChipdeckError("InvalidInput", `提示输入文件不可读（${error.code ?? "unknown"}）：${filePath}`);
    }
    if (size > MAX_PROMPT_BYTES) {
        throw new ChipdeckError("InvalidInput", `提示输入文件超过 ${MAX_PROMPT_BYTES} 字节上限：${filePath}`);
    }
    return requirePrompt(decodeStrict(readFileSync(filePath), "提示输入文件"), filePath);
}

export function decodePromptBytes(bytes, label = "标准输入提示") {
    return requirePrompt(decodeStrict(bytes, label), "stdin");
}

export async function readPromptStdin(ctx) {
    if (!ctx.stdin) throw new ChipdeckError("InvalidInput", "没有可读的标准输入；用 --input-file 提供提示");
    const chunks = [];
    let size = 0;
    for await (const chunk of ctx.stdin) {
        const bytes = Buffer.from(chunk);
        size += bytes.length;
        if (size > MAX_PROMPT_BYTES) {
            throw new ChipdeckError("InvalidInput", `提示输入超过 ${MAX_PROMPT_BYTES} 字节上限；未回显正文`);
        }
        chunks.push(bytes);
    }
    return decodePromptBytes(Buffer.concat(chunks));
}
