import { createHash } from "node:crypto";
import { canonicalize } from "../../../contracts/src/index.ts";
import type { DigestReference, Uuid } from "../../../contracts/src/index.ts";

export const screenFormatVersion = 1;

export interface ScreenState {
    formatVersion: number;
    cols: number;
    rows: number;
    buffer: "main" | "alt";
    main: string[][];
    alt: string[][];
    cursor: { row: number; col: number };
    saved: { main: { row: number; col: number }; alt: { row: number; col: number } };
    scroll: { top: number; bottom: number };
    modes: { origin: boolean; wrap: boolean; cursorVisible: boolean; insert: boolean };
    pending: string;
    pendingBytes: number[];
}

function blank(rows: number, cols: number): string[][] {
    return Array.from({ length: rows }, () => Array.from({ length: cols }, () => " "));
}

function utf8Length(lead: number): number {
    if (lead < 0x80) return 1;
    if (lead >= 0xc2 && lead <= 0xdf) return 2;
    if (lead >= 0xe0 && lead <= 0xef) return 3;
    if (lead >= 0xf0 && lead <= 0xf4) return 4;
    return 0;
}

/** 唯一终端屏幕解析者：主/备用缓冲、光标、模式、滚动区域与跨分段的 UTF-8/VT 连续状态。 */
export class TerminalScreen {
    #cols: number;
    #rows: number;
    #main: string[][];
    #alt: string[][];
    #buffer: "main" | "alt" = "main";
    #row = 0;
    #col = 0;
    #saved = { main: { row: 0, col: 0 }, alt: { row: 0, col: 0 } };
    #scroll = { top: 0, bottom: 0 };
    #modes = { origin: false, wrap: true, cursorVisible: true, insert: false };
    #utf8: number[] = [];
    #state: "ground" | "esc" | "csi" | "osc" | "osc-esc" | "charset" = "ground";
    #csi = "";
    #pending = "";

    constructor(cols: number, rows: number) {
        if (!Number.isSafeInteger(cols) || !Number.isSafeInteger(rows) || cols < 1 || rows < 1 || cols > 1000 || rows > 1000)
            throw new RangeError("Invalid terminal size");
        this.#cols = cols;
        this.#rows = rows;
        this.#main = blank(rows, cols);
        this.#alt = blank(rows, cols);
        this.#scroll = { top: 0, bottom: rows - 1 };
    }

    get cols(): number { return this.#cols; }
    get rows(): number { return this.#rows; }

    feed(bytes: Uint8Array): void {
        for (const byte of bytes) {
            this.#utf8.push(byte);
            for (;;) {
                if (this.#utf8.length === 0) break;
                const lead = this.#utf8[0];
                const need = utf8Length(lead);
                if (need === 0) {
                    this.#utf8.shift();
                    this.#parse("\ufffd");
                    continue;
                }
                if (this.#utf8.length < need) break;
                const points = this.#utf8.slice(0, need);
                const valid = need === 1 || (need === 2 ? (lead & 0x1f) >= 2 :
                    (need === 3 ? (lead !== 0xe0 || points[1] >= 0xa0) && (lead !== 0xed || points[1] < 0xa0) :
                        (lead !== 0xf0 || points[1] >= 0x90) && (lead !== 0xf4 || points[1] < 0x90)));
                if (!valid || !points.slice(1).every(byte => (byte & 0xc0) === 0x80)) {
                    this.#utf8.shift();
                    this.#parse("\ufffd");
                    continue;
                }
                this.#utf8.splice(0, need);
                this.#parse(String.fromCodePoint(points.reduce((value, byte, index) =>
                    index === 0 ? (need === 1 ? byte : byte & (0xff >> (need + 1))) : (value << 6) | (byte & 0x3f), 0)));
            }
        }
    }

    resize(cols: number, rows: number): void {
        if (!Number.isSafeInteger(cols) || !Number.isSafeInteger(rows) || cols < 1 || rows < 1 || cols > 1000 || rows > 1000)
            throw new RangeError("Invalid terminal size");
        this.#cols = cols;
        this.#rows = rows;
        this.#main = this.#resized(this.#main);
        this.#alt = this.#resized(this.#alt);
        this.#scroll = { top: 0, bottom: rows - 1 };
        this.#row = Math.min(this.#row, rows - 1);
        this.#col = Math.min(this.#col, cols - 1);
    }

    snapshot(): ScreenState {
        return {
            formatVersion: screenFormatVersion, cols: this.#cols, rows: this.#rows, buffer: this.#buffer,
            main: this.#main.map(row => [...row]), alt: this.#alt.map(row => [...row]),
            cursor: { row: this.#row, col: this.#col },
            saved: { main: { ...this.#saved.main }, alt: { ...this.#saved.alt } },
            scroll: { ...this.#scroll }, modes: { ...this.#modes },
            pending: this.#pending, pendingBytes: [...this.#utf8],
        };
    }

    screenStateRef(id: Uuid): DigestReference {
        return { id, digest: createHash("sha256").update(canonicalize(this.snapshot())).digest("hex") };
    }

    #resized(grid: string[][]): string[][] {
        const next = blank(this.#rows, this.#cols);
        for (let row = 0; row < Math.min(this.#rows, grid.length); row++) {
            for (let col = 0; col < Math.min(this.#cols, grid[row].length); col++) next[row][col] = grid[row][col];
        }
        return next;
    }

    #grid(): string[][] { return this.#buffer === "main" ? this.#main : this.#alt; }

    #parse(char: string): void {
        switch (this.#state) {
            case "ground":
                this.#ground(char);
                return;
            case "esc":
                this.#state = "ground";
                this.#pending += char;
                if (char === "[") { this.#state = "csi"; this.#csi = ""; }
                else if (char === "]") this.#state = "osc";
                else if (char === "(" || char === ")") this.#state = "charset";
                else this.#pending = "";
                return;
            case "charset":
                this.#state = "ground";
                this.#pending = "";
                return;
            case "osc":
                this.#pending += char;
                if (char === "\u0007") { this.#state = "ground"; this.#pending = ""; }
                else if (char === "\u001b") this.#state = "osc-esc";
                return;
            case "osc-esc":
                this.#state = char === "\\" ? "ground" : "osc";
                this.#pending += char;
                if (this.#state === "ground") this.#pending = "";
                return;
            case "csi": {
                const code = char.codePointAt(0)!;
                if (code >= 0x40 && code <= 0x7e) {
                    this.#csiFinal(char);
                    this.#state = "ground";
                    this.#csi = "";
                    this.#pending = "";
                } else if (code >= 0x20 && code <= 0x3f) {
                    this.#csi += char;
                    this.#pending += char;
                    if (this.#csi.length > 64) { this.#state = "ground"; this.#csi = ""; this.#pending = ""; }
                } else {
                    this.#state = "ground";
                    this.#csi = "";
                    this.#pending = "";
                }
                return;
            }
        }
    }

    #ground(char: string): void {
        const code = char.codePointAt(0)!;
        if (char === "\u001b") { this.#state = "esc"; this.#pending = "\u001b"; return; }
        if (char === "\r") { this.#col = 0; return; }
        if (char === "\n") { this.#lineFeed(); return; }
        if (char === "\b") { this.#col = Math.max(0, this.#col - 1); return; }
        if (char === "\t") { this.#col = Math.min(this.#cols - 1, (Math.floor(this.#col / 8) + 1) * 8); return; }
        if (code < 0x20 || code === 0x7f) return;
        this.#put(char);
    }

    #put(char: string): void {
        if (this.#col >= this.#cols) {
            if (!this.#modes.wrap) { this.#col = this.#cols - 1; this.#grid()[this.#row][this.#col] = char; return; }
            this.#col = 0;
            this.#lineFeed();
        }
        this.#grid()[this.#row][this.#col] = char;
        this.#col++;
    }

    #lineFeed(): void {
        if (this.#row === this.#scroll.bottom) this.#scrollUp(1);
        else if (this.#row < this.#rows - 1) this.#row++;
    }

    #scrollUp(count: number): void {
        const grid = this.#grid();
        for (let index = 0; index < count; index++) {
            grid.splice(this.#scroll.top, 1);
            grid.splice(this.#scroll.bottom, 0, Array.from({ length: this.#cols }, () => " "));
        }
    }

    #scrollDown(count: number): void {
        const grid = this.#grid();
        for (let index = 0; index < count; index++) {
            grid.splice(this.#scroll.bottom, 1);
            grid.splice(this.#scroll.top, 0, Array.from({ length: this.#cols }, () => " "));
        }
    }

    #eraseLine(mode: number): void {
        const row = this.#grid()[this.#row];
        const from = mode === 1 ? 0 : this.#col;
        const to = mode === 1 ? this.#col : this.#cols - 1;
        if (mode === 2) { row.fill(" "); return; }
        for (let col = from; col <= to; col++) row[col] = " ";
    }

    #eraseDisplay(mode: number): void {
        const grid = this.#grid();
        if (mode === 2 || mode === 3) { for (const row of grid) row.fill(" "); return; }
        if (mode === 1) {
            for (let row = 0; row < this.#row; row++) grid[row].fill(" ");
            for (let col = 0; col <= this.#col; col++) grid[this.#row][col] = " ";
            return;
        }
        for (let col = this.#col; col < this.#cols; col++) grid[this.#row][col] = " ";
        for (let row = this.#row + 1; row < this.#rows; row++) grid[row].fill(" ");
    }

    #setMode(values: number[], privateMode: boolean, enable: boolean): void {
        for (const value of values) {
            if (privateMode && value === 1049) {
                if (enable && this.#buffer === "main") {
                    this.#saved.main = { row: this.#row, col: this.#col };
                    this.#alt = blank(this.#rows, this.#cols);
                    this.#buffer = "alt";
                } else if (!enable && this.#buffer === "alt") {
                    this.#buffer = "main";
                    this.#row = this.#saved.main.row;
                    this.#col = this.#saved.main.col;
                }
                continue;
            }
            switch (value) {
                case 6: this.#modes.origin = enable; break;
                case 7: this.#modes.wrap = enable; break;
                case 25: this.#modes.cursorVisible = enable; break;
                case 4: this.#modes.insert = enable; break;
            }
        }
    }

    #csiFinal(final: string): void {
        const privateMode = this.#csi.startsWith("?");
        const body = privateMode ? this.#csi.slice(1) : this.#csi;
        const numbers = body.length === 0 ? [] : body.split(/[;:]/).map(part => part.length === 0 ? 0 : Number(part));
        if (numbers.some(value => !Number.isSafeInteger(value) || value < 0)) return;
        const count = (index: number, fallback = 1) => numbers[index] === undefined || numbers[index] === 0 ? fallback : numbers[index];
        switch (final) {
            case "m": return;
            case "h": this.#setMode(numbers, privateMode, true); return;
            case "l": this.#setMode(numbers, privateMode, false); return;
            case "H": case "f": {
                const row = count(0) - 1;
                const col = count(1) - 1;
                this.#row = Math.max(0, Math.min(this.#rows - 1, row));
                this.#col = Math.max(0, Math.min(this.#cols - 1, col));
                return;
            }
            case "A": this.#row = Math.max(0, this.#row - count(0)); return;
            case "B": this.#row = Math.min(this.#rows - 1, this.#row + count(0)); return;
            case "C": this.#col = Math.min(this.#cols - 1, this.#col + count(0)); return;
            case "D": this.#col = Math.max(0, this.#col - count(0)); return;
            case "E": this.#row = Math.min(this.#rows - 1, this.#row + count(0)); this.#col = 0; return;
            case "F": this.#row = Math.max(0, this.#row - count(0)); this.#col = 0; return;
            case "G": case "`": this.#col = Math.max(0, Math.min(this.#cols - 1, count(0) - 1)); return;
            case "d": this.#row = Math.max(0, Math.min(this.#rows - 1, count(0) - 1)); return;
            case "J": this.#eraseDisplay(numbers[0] ?? 0); return;
            case "K": this.#eraseLine(numbers[0] ?? 0); return;
            case "L": if (this.#row >= this.#scroll.top && this.#row <= this.#scroll.bottom) for (let index = 0; index < count(0); index++) {
                this.#grid().splice(this.#scroll.bottom, 1);
                this.#grid().splice(this.#row, 0, Array.from({ length: this.#cols }, () => " "));
            } return;
            case "M": if (this.#row >= this.#scroll.top && this.#row <= this.#scroll.bottom) for (let index = 0; index < count(0); index++) {
                this.#grid().splice(this.#row, 1);
                this.#grid().splice(this.#scroll.bottom, 0, Array.from({ length: this.#cols }, () => " "));
            } return;
            case "P": {
                const row = this.#grid()[this.#row];
                row.splice(this.#col, count(0));
                while (row.length < this.#cols) row.push(" ");
                return;
            }
            case "@": {
                const row = this.#grid()[this.#row];
                row.splice(this.#col, 0, ...Array.from({ length: count(0) }, () => " "));
                row.length = this.#cols;
                return;
            }
            case "X": {
                const row = this.#grid()[this.#row];
                for (let col = this.#col; col < Math.min(this.#cols, this.#col + count(0)); col++) row[col] = " ";
                return;
            }
            case "r": {
                const top = count(0) - 1;
                const bottom = numbers[1] === undefined || numbers[1] === 0 ? this.#rows - 1 : numbers[1] - 1;
                if (top >= 0 && bottom < this.#rows && top < bottom) {
                    this.#scroll = { top, bottom };
                    this.#row = 0;
                    this.#col = 0;
                }
                return;
            }
            case "S": this.#scrollUp(count(0)); return;
            case "T": this.#scrollDown(count(0)); return;
            case "s": this.#saved[this.#buffer] = { row: this.#row, col: this.#col }; return;
            case "u": this.#row = this.#saved[this.#buffer].row; this.#col = this.#saved[this.#buffer].col; return;
        }
    }
}
