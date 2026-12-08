// F08 附件校验：按魔数嗅探实际媒体，与 ContentRef 声明一致后才允许进入模型上下文。

import { ContractError } from "../../../contracts/src/index.ts";
import type { ContentRef } from "../../../contracts/src/index.ts";
import type { ContentStore } from "./store.ts";

export interface SniffedContent {
    mimeType: "image/png" | "image/jpeg" | "image/webp" | "image/gif" | "text/plain";
    width?: number;
    height?: number;
}

export interface ValidatedAttachment {
    ref: ContentRef;
    bytes: Uint8Array;
    media: SniffedContent;
}

export interface AttachmentCapability {
    supportedImageMimeTypes: ReadonlyArray<string>;
}

function ascii(bytes: Uint8Array, offset: number, text: string): boolean {
    if (bytes.byteLength < offset + text.length) return false;
    for (let index = 0; index < text.length; index++) {
        if (bytes[offset + index] !== text.charCodeAt(index)) return false;
    }
    return true;
}

function pngDimensions(bytes: Uint8Array): { width: number; height: number } | undefined {
    if (bytes.byteLength < 24) return undefined;
    if (bytes[0] !== 0x89 || bytes[1] !== 0x50 || bytes[2] !== 0x4e || bytes[3] !== 0x47 ||
        bytes[4] !== 0x0d || bytes[5] !== 0x0a || bytes[6] !== 0x1a || bytes[7] !== 0x0a) {
        return undefined;
    }
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    if (view.getUint32(8) !== 13 || !ascii(bytes, 12, "IHDR")) return undefined;
    const width = view.getUint32(16);
    const height = view.getUint32(20);
    return width > 0 && height > 0 ? { width, height } : undefined;
}

function jpegDimensions(bytes: Uint8Array): { width: number; height: number } | undefined {
    if (bytes.byteLength < 4 || bytes[0] !== 0xff || bytes[1] !== 0xd8 || bytes[2] !== 0xff) return undefined;
    let offset = 2;
    while (offset + 2 <= bytes.byteLength) {
        if (bytes[offset] !== 0xff) return undefined;
        let marker = bytes[offset + 1];
        offset += 2;
        while (marker === 0xff && offset < bytes.byteLength) marker = bytes[offset++];
        if (marker === 0xd8 || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd7)) continue;
        if (marker === 0xd9 || marker === 0xda) return undefined;
        if (offset + 2 > bytes.byteLength) return undefined;
        const size = (bytes[offset] << 8) | bytes[offset + 1];
        if (size < 2 || offset + size > bytes.byteLength) return undefined;
        if (marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc) {
            if (size < 7) return undefined;
            const height = (bytes[offset + 3] << 8) | bytes[offset + 4];
            const width = (bytes[offset + 5] << 8) | bytes[offset + 6];
            return width > 0 && height > 0 ? { width, height } : undefined;
        }
        offset += size;
    }
    return undefined;
}

function gifDimensions(bytes: Uint8Array): { width: number; height: number } | undefined {
    if (bytes.byteLength < 10 || (!ascii(bytes, 0, "GIF87a") && !ascii(bytes, 0, "GIF89a"))) return undefined;
    const width = bytes[6] | (bytes[7] << 8);
    const height = bytes[8] | (bytes[9] << 8);
    return width > 0 && height > 0 ? { width, height } : undefined;
}

function isWebp(bytes: Uint8Array): boolean {
    return bytes.byteLength >= 12 && ascii(bytes, 0, "RIFF") && ascii(bytes, 8, "WEBP");
}

function isPlainText(bytes: Uint8Array): boolean {
    let text: string;
    try {
        text = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    } catch {
        return false;
    }
    return !/[\u0000-\u0008\u000b\u000c\u000e-\u001f]/u.test(text);
}

/** 嗅探实际媒体类型；声明之外的字节视为无法核验的附件。 */
export function sniffContent(bytes: Uint8Array): SniffedContent | undefined {
    if (bytes.byteLength === 0) return undefined;
    const png = pngDimensions(bytes);
    if (png) return { mimeType: "image/png", ...png };
    const jpeg = jpegDimensions(bytes);
    if (jpeg) return { mimeType: "image/jpeg", ...jpeg };
    const gif = gifDimensions(bytes);
    if (gif) return { mimeType: "image/gif", ...gif };
    if (isWebp(bytes)) return { mimeType: "image/webp" };
    if (isPlainText(bytes)) return { mimeType: "text/plain" };
    return undefined;
}

/** 校验声明摘要/尺寸/媒体与内容库实际字节一致；任何不符都按 AttachmentInvalid 拒绝。 */
export function validateAttachment(store: ContentStore, ref: ContentRef): ValidatedAttachment {
    const bytes = store.get(ref);
    if (bytes.byteLength === 0) throw new ContractError("AttachmentInvalid", "attachment is empty");
    const media = sniffContent(bytes);
    if (!media) throw new ContractError("AttachmentInvalid", "attachment content is not a verified media type");
    if (media.mimeType !== ref.mimeType) {
        throw new ContractError("AttachmentInvalid", `declared ${ref.mimeType} does not match sniffed ${media.mimeType}`);
    }
    return { ref: structuredClone(ref), bytes, media };
}

/** 模型不支持该图像格式时明确拒绝并给出 OCR/文本降级路径，绝不静默丢图。 */
export function requireImageSupport(capability: AttachmentCapability, media: SniffedContent): void {
    if (!media.mimeType.startsWith("image/")) return;
    if (capability.supportedImageMimeTypes.includes(media.mimeType)) return;
    throw new ContractError("CapabilityUnsupported",
        `the selected model does not accept ${media.mimeType} images; run local OCR or extract the text and attach it instead ` +
        `(explicit text downgrade). Images are never dropped silently.`);
}
