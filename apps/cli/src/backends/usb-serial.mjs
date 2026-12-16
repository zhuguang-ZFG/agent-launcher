import { execFileSync } from 'node:child_process';
import { join } from 'node:path';

const families = new Map([
    ['1A86:7522', 'WCH CH340K'],
    ['1A86:7523', 'WCH CH340/CH341'], ['1A86:5523', 'WCH CH341'],
    ['1A86:55D4', 'WCH CH9102/CH343'], ['10C4:EA60', 'Silicon Labs CP210x'],
    ['0403:6001', 'FTDI FT232'], ['303A:1001', 'Espressif USB Serial/JTAG'],
]);

export function classifyPorts(devices) {
    const results = [];
    for (const device of devices) {
        if (!device.Present) continue;
        const match = /^(USB|FTDIBUS)\\VID_([\dA-F]{4})[&+]PID_([\dA-F]{4})(?:[&+\\]|$)/i.exec(device.PNPDeviceID);
        if (!match) continue;
        const id = (match[2] + ':' + match[3]).toUpperCase();
        const code = device.ConfigManagerErrorCode;
        const port = device.PNPClass === 'Ports' ? /\((COM\d+)\)$/i.exec(device.Name)?.[1] : undefined;
        if (!port && !families.has(id) && code === 0) continue;
        const state = code === 28 ? 'driver-missing' : code !== 0 ? 'check-device'
            : port && device.Service ? 'port-present' : 'no-serial-port';
        results.push({ id, familyHint: families.get(id) ?? 'unknown', port, service: device.Service, code, state });
    }
    return results;
}

export function parseConnected(text) {
    text = text.replace(/^实例 ID:/gm, 'Instance ID:').replace(/^设备描述:/gm, 'Device Description:')
        .replace(/^类名:/gm, 'Class Name:').replace(/^服务:/gm, 'Service:')
        .replace(/^状态:\s*已启动/gm, 'Status: Started').replace(/^问题代码:/gm, 'Problem Code:');
    if (!/^Instance ID:/im.test(text)) throw new Error('Unsupported PnPUtil output. Check Device Manager.');
    return text.split(/\r?\n\s*\r?\n/).map(block => ({
        Present: true,
        PNPDeviceID: /^Instance ID:\s*(.+)$/im.exec(block)?.[1],
        parent: /^(?:Parent|父级|父设备):[ \t]*(.+)$/im.exec(block)?.[1]?.trim(),
        Name: /^Device Description:\s*(.+)$/im.exec(block)?.[1],
        Service: /^Service:\s*(.+)$/im.exec(block)?.[1],
        PNPClass: /^Class Name:\s*(.+)$/im.exec(block)?.[1],
        ConfigManagerErrorCode: /^Status:\s*Started\s*$/im.test(block) ? 0
            : Number(/^Problem Code:\s*(\d+)/im.exec(block)?.[1] ?? -1),
    }));
}

export function diagnoseUsb(devices) {
    const advice = devices.map(({ state, familyHint, id, port, code, service }) => {
        const label = id + ' ' + familyHint;
        if (state === 'port-present') return label + ' 已识别 ' + port;
        if (state === 'no-serial-port' && id === '303A:1001') {
            if (/^usbccgp$/i.test(service)) return label + ' 复合设备正常';
            if (/^winusb$/i.test(service)) return label + ' 调试接口已加载 WinUSB';
        }
        if (state === 'driver-missing') return label + ' 缺驱动（代码 28），先使用 Windows 更新，再按硬件 ID 核对厂商签名驱动';
        if (state === 'check-device') return label + ' 设备异常（代码 ' + code + '），请在设备管理器检查状态';
        return label + ' 此接口没有 COM 端口，请核对开发板的 USB 接口和当前固件模式';
    });
    if (!devices.length) advice.push('未发现 USB 串口或异常设备，请用数据线直连开发板的下载口后重试');
    return { devices, usbSerialPresent: devices.some(d => d.state === 'port-present'), advice };
}

// Match complete instance paths locally. Only the two public COM names leave this function.
export function diagnoseConnected(text) {
    const rows = parseConnected(text);
    const report = diagnoseUsb(classifyPorts(rows));
    const groups = new Map();
    const devices = new Map(rows.filter(r => r.PNPDeviceID).map(r => [r.PNPDeviceID.trim().toUpperCase(), r]));
    for (const row of rows) {
        const [port] = classifyPorts([row]);
        if (port?.state !== 'port-present') continue;
        const native = port.id === '303A:1001';
        if (!native && port.id !== '1A86:7522') continue;
        let parent = row.parent?.toUpperCase();
        if (native) {
            const composite = devices.get(parent);
            if (!/^USB\\VID_303A&PID_1001\\/.test(parent) || composite?.ConfigManagerErrorCode !== 0) continue;
            parent = composite.parent?.toUpperCase();
        }
        if (!/^USB\\VID_1A86&PID_8091\\/.test(parent) || devices.get(parent)?.ConfigManagerErrorCode !== 0) continue;
        const group = groups.get(parent) ?? { uart: [], native: [] };
        group[native ? 'native' : 'uart'].push(port.port);
        groups.set(parent, group);
    }
    const boardCandidates = [];
    for (const { uart, native } of groups.values()) {
        if (uart.length !== 1 || native.length !== 1 || uart[0] === native[0]) continue;
        boardCandidates.push({ model: '立创实战派 ESP32-S3', uart: uart[0], nativeUsb: native[0], evidence: 'shared-usb-hub' });
        report.advice.push('疑似立创实战派 ESP32-S3，同一 USB 集线器下的串口桥 ' + uart[0] + ' 和原生 USB ' + native[0] + '，板卡版本待核对');
    }
    return { ...report, boardCandidates };
}

export function scanUsb() {
    if (process.platform !== 'win32') throw new Error('Windows required');
    const data = execFileSync(join(process.env.SystemRoot, 'System32', 'pnputil.exe'),
        ['/enum-devices', '/connected', '/services', '/relations'], { timeout: 15000, windowsHide: true });
    const text = data.toString('utf8');
    return diagnoseConnected(/^(Instance ID|实例 ID):/im.test(text) ? text : new TextDecoder('gb18030').decode(data));
}
