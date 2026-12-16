import { diagnoseConnected, diagnoseUsb } from '../../../apps/cli/src/backends/usb-serial.mjs';

test('board hints require one pair on the same physical hub and redact instance paths', () => {
    const hub = 'USB\\VID_1A86&PID_8091\\private';
    const esp = 'USB\\VID_303A&PID_1001\\chip';
    const device = (id, parent, port = '') => [
        'Instance ID: ' + id, 'Parent: ' + parent, 'Status: Started',
        ...(port ? ['Device Description: USB (' + port + ')', 'Class Name: Ports', 'Service: usbser'] : []),
    ].join('\n');
    const rows = [device(hub, 'root'), device(esp, hub),
        device('USB\\VID_303A&PID_1001&MI_00\\x', esp, 'COM3'), device('USB\\VID_1A86&PID_7522\\y', hub, 'COM7')];
    const report = diagnoseConnected(rows.join('\n\n'));
    assert.equal(report.boardCandidates[0].uart, 'COM7');
    assert.equal(report.boardCandidates[0].nativeUsb, 'COM3');
    assert.doesNotMatch(JSON.stringify(report), /private/);
    assert.deepEqual(diagnoseConnected([...rows, device('USB\\VID_1A86&PID_7522\\z', hub, 'COM8')].join('\n\n')).boardCandidates, []);
    rows[1] = device(esp, hub + '2');
    assert.deepEqual(diagnoseConnected([...rows, device(hub + '2', 'root')].join('\n\n')).boardCandidates, []);
});
import test from 'node:test';
import assert from 'node:assert/strict';
import { classifyPorts, parseConnected } from '../../../scripts/check-usb-serial.mjs';

test('PnPUtil reports missing driver separately from an active port', () => {
    const data = 'Instance ID: USB\\VID_303A&PID_1001\\x\r\nDevice Description: USB (COM8)\r\nClass Name: Ports\r\nStatus: Started\r\nService: usbser\r\n\r\n' +
        'Instance ID: USB\\VID_1A86&PID_7523\\y\r\nStatus: Problem\r\nProblem Code: 28 (0x1C)';
    assert.deepEqual(classifyPorts(parseConnected(data)).map(r => r.state), ['port-present', 'driver-missing']);
    assert.throws(() => parseConnected('unrecognized'));
});

test('USB probe excludes Bluetooth and offline records and separates JTAG from serial', () => {
    const base = { Present: true, PNPDeviceID: 'USB\\VID_303A&PID_1001&MI_00\\private',
        Name: 'USB 串行设备 (COM14)', Service: 'usbser', PNPClass: 'Ports', ConfigManagerErrorCode: 0 };
    const rows = classifyPorts([base, { ...base, Present: false }, { ...base, PNPDeviceID: 'BTHENUM\\x' },
        { ...base, PNPClass: 'USBDevice', Service: 'WinUSB' },
        { ...base, PNPDeviceID: 'USB\\VID_1A86&PID_7523', ConfigManagerErrorCode: 28, Name: 'USB Serial' },
        { ...base, ConfigManagerErrorCode: 43 }]);
    assert.deepEqual(rows.map(r => r.state), ['port-present', 'no-serial-port', 'driver-missing', 'check-device']);
    assert.equal(rows[0].port, 'COM14');
    assert.equal(rows[2].id, '1A86:7523');
    assert.ok(!JSON.stringify(rows).includes('private'));
    const report = diagnoseUsb(rows);
    assert.equal(report.usbSerialPresent, true);
    assert.match(report.advice[2], /代码 28/);
    assert.match(report.advice[1], /调试接口已加载/);
    assert.doesNotMatch(report.advice[3], /缺驱动/);
    assert.match(diagnoseUsb([]).advice[0], /数据线/);
});

test('connected CH340K and Espressif composite interfaces do not need driver repair', () => {
    const row = { Present: true, ConfigManagerErrorCode: 0 };
    const devices = classifyPorts([
        { ...row, PNPDeviceID: String.raw`USB\VID_1A86&PID_7522\x`, PNPClass: 'Ports', Name: 'CH340K (COM7)', Service: 'CH341SER_A64' },
        { ...row, PNPDeviceID: String.raw`USB\VID_303A&PID_1001\y`, Service: 'usbccgp' },
    ]);
    assert.equal(devices[0].familyHint, 'WCH CH340K');
    assert.match(diagnoseUsb(devices).advice[1], /复合设备正常/);
});
