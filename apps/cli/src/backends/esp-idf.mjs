import { closeSync, fstatSync, openSync, readSync, realpathSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { sha256Hex } from '../args.mjs';

// Inspect literal declarations only. Never evaluate CMake or load project code.
function source(root, file) {
    let fd;
    try {
        const path = join(root, file);
        if (realpathSync(path) !== path || !statSync(path).isFile()) return;
        fd = openSync(path, 'r');
        const size = fstatSync(fd).size;
        if (size > 256 * 1024) return;
        const bytes = Buffer.alloc(size);
        if (readSync(fd, bytes) !== size) return;
        return { file, digest: sha256Hex(bytes), text: new TextDecoder('utf-8', { fatal: true }).decode(bytes) };
    } catch { return undefined; }
    finally { if (fd !== undefined) closeSync(fd); }
}

// Manual transcription of SZPi V1.0.1. A match applies to this drawing only.
const reference = {
    AUDIO_CODEC_I2C_SDA_PIN: 1, AUDIO_CODEC_I2C_SCL_PIN: 2,
    AUDIO_I2S_GPIO_MCLK: 38, AUDIO_I2S_GPIO_WS: 13, AUDIO_I2S_GPIO_BCLK: 14,
    AUDIO_I2S_GPIO_DIN: 12, AUDIO_I2S_GPIO_DOUT: 45,
    'buscfg.mosi_io_num': 40, 'buscfg.sclk_io_num': 41, 'io_config.dc_gpio_num': 39,
    DISPLAY_BACKLIGHT_PIN: 42, BOOT_BUTTON_GPIO: 0,
};

function compareS3Pins(root, dir, evidence) {
    const declarations = new Map();
    for (const name of ['config.h', 'lichuang_dev_board.cc']) {
        const input = source(root, 'main/boards/' + dir + '/' + name);
        if (!input) continue;
        evidence.push(input);
        const pattern = name === 'config.h' ? /^\s*#define\s+(\w+)\s+GPIO_NUM_(\d+)\s*$/
            : /^\s*((?:buscfg|io_config)\.\w+)\s*=\s*GPIO_NUM_(\d+)\s*;\s*$/;
        const lines = input.text.replace(/\/\*[\s\S]*?(?:\*\/|$)|\/\/[^\n]*/g, s => s.replace(/[^\n]/g, ' ')).split('\n');
        for (const [i, line] of lines.entries()) {
            const match = pattern.exec(line);
            if (!match) continue;
            const [, signal, pin] = match;
            if (!Object.hasOwn(reference, signal) && signal !== 'BUILTIN_LED_GPIO') continue;
            declarations.set(signal, declarations.has(signal) ? null : { file: input.file, line: i + 1, gpio: Number(pin) });
        }
    }
    const pins = Object.entries(reference).map(([signal, expected]) => {
        const literal = declarations.get(signal);
        return { signal, expected, ...literal, status: !literal ? 'unknown' : literal.gpio === expected ? 'match' : 'different' };
    });
    const led = declarations.get('BUILTIN_LED_GPIO');
    return { drawing: 'SZPi-ESP32-S3-V1.0.1.pdf', sha256: 'b4c7f2bf4d4005153dc5fda1c1c6d2b863aecc405b25e3aa9a6d8c7da3e6bd35',
        pins, ...(led?.gpio === 48 && { review: { ...led, signal: 'BUILTIN_LED_GPIO', net: 'SD_CMD', page: 1 } }) };
}

function configuredBoard(text, boards) {
    // Only the literal target can establish a chip. Optional per-chip switches
    // can contradict it, while architecture flags describe a different axis.
    let target = null, chip = null, option = null;
    let targetConflict = false, boardConflict = false;
    const disabled = new Set();
    for (const raw of text.split(/\r?\n/)) {
        const line = raw.trimEnd();
        const unset = /^\s*#\s*(CONFIG_\w+)\s+is not set$/.exec(line);
        const key = unset?.[1] ?? /^\s*(CONFIG_\w+)\s*=/.exec(line)?.[1];
        if (key === 'CONFIG_IDF_TARGET') {
            const literal = /^CONFIG_IDF_TARGET="(esp[0-9a-z]+)"$/.exec(line)?.[1];
            if (!literal || target) targetConflict = true;
            else target = literal;
            continue;
        }
        const isChip = key && /^CONFIG_IDF_TARGET_ESP[0-9A-Z]+$/.test(key);
        if (!isChip && !key?.startsWith('CONFIG_BOARD_TYPE_')) continue;
        if (unset || line === key + '=n') disabled.add(key);
        else if (isChip) {
            if (chip || line !== key + '=y') targetConflict = true;
            chip = key;
        } else {
            if (option || line !== key + '=y') boardConflict = true;
            option = key;
        }
    }
    const expected = target && 'CONFIG_IDF_TARGET_' + target.toUpperCase();
    if (targetConflict || (chip && expected && chip !== expected) || disabled.has(expected) || disabled.has(chip)) {
        return { target: null, state: 'conflict', selected: null };
    }
    const board = boards.find(b => b.option === option);
    if (boardConflict || disabled.has(option) || (board && target && board.target !== target)) {
        return { target, state: 'conflict', selected: null };
    }
    return { target, state: target && board ? 'configured' : 'unconfirmed', selected: target && board ? board.name : null };
}

export function inspectEspIdf(root) {
    const cmake = source(root, 'CMakeLists.txt');
    if (!cmake || !/^\s*include\(\s*"?\$ENV\{IDF_PATH\}\/tools\/cmake\/project\.cmake"?\s*\)/im.test(cmake.text)) return;
    const project = /^\s*project\(\s*"?([\w.-]+)"?\s*\)/im.exec(cmake.text)?.[1] ?? null;
    const version = /^\s*set\(PROJECT_VER\s+"([\w.-]+)"\s*\)/im.exec(cmake.text)?.[1] ?? null;
    const boards = [];
    const evidence = [cmake];
    const main = project === 'xiaozhi' && source(root, 'main/CMakeLists.txt');
    if (main) {
        evidence.push(main);
        const declarations = /^\s*(?:else)?if\((CONFIG_BOARD_TYPE_[A-Z0-9_]+)\)\s+set\(BOARD_DIR\s+"(lckfb\/szpi-esp32(s3|c3))"\)/gm;
        const seen = new Set();
        for (const [, option, dir, chip] of main.text.matchAll(declarations)) {
            if (option !== 'CONFIG_BOARD_TYPE_LICHUANG_DEV_' + chip.toUpperCase()) continue;
            if (seen.has(option)) continue;
            seen.add(option);
            const config = source(root, 'main/boards/' + dir + '/config.json');
            if (!config) continue;
            evidence.push(config);
            let parsed;
            try { parsed = JSON.parse(config.text); } catch { continue; }
            const type = chip === 's3' ? 'lichuang-dev' : 'lichuang-c3-dev';
            if (parsed?.manufacturer !== 'lckfb' || parsed.type !== type || parsed.target !== 'esp32' + chip
                || !Array.isArray(parsed.builds) || !parsed.builds.some(b => b?.name === type)) continue;
            boards.push({ option, target: parsed.target, name: 'lckfb-' + type, file: config.file,
                ...(chip === 's3' && { comparison: compareS3Pins(root, dir, evidence) }) });
        }
    }
    const config = source(root, 'sdkconfig');
    if (config) evidence.push(config);
    return { family: 'esp-idf', project, version, boards, ...configuredBoard(config?.text ?? '', boards),
        evidence: evidence.map(({ file, digest }) => ({ file, digest })) };
}
