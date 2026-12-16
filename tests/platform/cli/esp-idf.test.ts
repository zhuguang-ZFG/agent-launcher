import assert from 'node:assert/strict';
import test from 'node:test';
import { fixture } from './harness.ts';
import { inspectEspIdf } from '../../../apps/cli/src/backends/esp-idf.mjs';

function xiaozhi(t: Parameters<typeof fixture>[0]) {
    const { root, run, write } = fixture(t);
    write('CMakeLists.txt', 'include($ENV{IDF_PATH}/tools/cmake/project.cmake)\nproject(xiaozhi)\n');
    const option = 'CONFIG_BOARD_TYPE_LICHUANG_DEV_S3';
    write('main/CMakeLists.txt', 'if(' + option + ')\n set(BOARD_DIR "lckfb/szpi-esp32s3")\nendif()');
    const path = 'main/boards/lckfb/szpi-esp32s3/config.json';
    write(path, JSON.stringify({ manufacturer: 'lckfb', type: 'lichuang-dev', target: 'esp32s3', builds: [{ name: 'lichuang-dev' }] }));
    return { root, run, write, option, path };
}

test('project.open distinguishes a supported XiaoZhi board from the configured target', t => {
    const { root, run, write, option, path } = xiaozhi(t);
    const preview = () => {
        const r = run(['command', 'project.open', '--path', root, '--preview', '--json']);
        assert.equal(r.status, 0, r.stdout + r.stderr);
        return JSON.parse(r.stdout).dto.embedded;
    };
    assert.equal(preview().selected, null);
    write('main/boards/lckfb/szpi-esp32s3/config.h', [
        '/* #define BOOT_BUTTON_GPIO GPIO_NUM_7 */', '#define BOOT_BUTTON_GPIO GPIO_NUM_0',
        '#define BUILTIN_LED_GPIO GPIO_NUM_48', '#define DISPLAY_BACKLIGHT_PIN GPIO_NUM_4',
        '#define DISPLAY_BACKLIGHT_PIN GPIO_NUM_42',
    ].join('\n'));
    write('main/boards/lckfb/szpi-esp32s3/lichuang_dev_board.cc', 'buscfg.mosi_io_num = GPIO_NUM_41;');
    const comparison = preview().boards[0].comparison;
    const pin = (signal: string) => comparison.pins.find((p: {signal: string}) => p.signal === signal);
    assert.equal(pin('BOOT_BUTTON_GPIO').line, 2);
    assert.equal(pin('BOOT_BUTTON_GPIO').status, 'match');
    assert.equal(pin('buscfg.mosi_io_num').status, 'different');
    assert.equal(pin('DISPLAY_BACKLIGHT_PIN').status, 'unknown');
    assert.equal(comparison.review.net, 'SD_CMD');
    write('sdkconfig', 'CONFIG_IDF_TARGET="esp32s3"\n' + option + '=y\n');
    assert.equal(preview().selected, 'lckfb-lichuang-dev');
    write('sdkconfig', 'CONFIG_IDF_TARGET="esp32s3"\n' + option + '=y\n' + option + '=n\n');
    assert.equal(preview().state, 'conflict');
    write('sdkconfig', 'CONFIG_IDF_TARGET="esp32s3"\nCONFIG_IDF_TARGET=invalid\n' + option + '=y\n');
    assert.equal(preview().selected, null);
    write('sdkconfig', 'CONFIG_IDF_TARGET="esp32c3"\n' + option + '=y\n');
    const mismatch = preview();
    assert.equal(mismatch.state, 'conflict');
    assert.equal(mismatch.selected, null);
    write(path, '{');
    assert.deepEqual(preview().boards, []);
});

test('project.open cross-checks the ESP-IDF target literal and chip switches before selecting a board', t => {
    const { root, write, option } = xiaozhi(t);
    const base = ['CONFIG_IDF_TARGET="esp32s3"', option + '=y'];
    const inspect = (lines: string[]) => {
        write('sdkconfig', lines.join('\r\n') + '\r\n');
        const result = inspectEspIdf(root);
        assert.ok(result);
        return result;
    };
    const flag = 'CONFIG_IDF_TARGET_ESP32S3=y';
    const valid = inspect([...base, 'CONFIG_IDF_TARGET_ARCH_XTENSA=y', flag, '# CONFIG_IDF_TARGET_ESP32C3 is not set',
        '# CONFIG_BOARD_TYPE_LICHUANG_DEV_C3 is not set']);
    assert.equal(valid.state, 'configured');
    assert.equal(valid.selected, 'lckfb-lichuang-dev');
    assert.equal(inspect([flag, option + '=y']).state, 'unconfirmed');
    for (const extra of [
        'CONFIG_IDF_TARGET_ESP32C3=y', flag + '\nCONFIG_IDF_TARGET_ESP32C3=y', flag + '\n' + flag,
        'CONFIG_IDF_TARGET_ESP32S3=n', '# CONFIG_IDF_TARGET_ESP32S3 is not set', '# CONFIG_IDF_TARGET is not set',
        'CONFIG_IDF_TARGET ="esp32c3"', 'CONFIG_IDF_TARGET="esp32s3"', 'CONFIG_IDF_TARGET=invalid',
        '  ' + option + '=n', '# ' + option + ' is not set   ', option + '=y',
        'CONFIG_BOARD_TYPE_LICHUANG_DEV_C3= y', 'CONFIG_BOARD_TYPE_LICHUANG_DEV_C3=y',
    ]) {
        const result = inspect([...base, extra]);
        assert.equal(result.state, 'conflict', extra);
        assert.equal(result.selected, null, extra);
        if (extra.includes('CONFIG_IDF_TARGET')) assert.equal(result.target, null, extra);
    }
    const c3 = 'CONFIG_BOARD_TYPE_LICHUANG_DEV_C3';
    write('main/CMakeLists.txt', 'if(' + c3 + ')\n set(BOARD_DIR "lckfb/szpi-esp32c3")\nendif()');
    write('main/boards/lckfb/szpi-esp32c3/config.json', JSON.stringify({ manufacturer: 'lckfb', type: 'lichuang-c3-dev',
        target: 'esp32c3', builds: [{ name: 'lichuang-c3-dev' }] }));
    const c3Config = inspect(['CONFIG_IDF_TARGET="esp32c3"', 'CONFIG_IDF_TARGET_ESP32C3=y', c3 + '=y', option + '=n']);
    assert.equal(c3Config.selected, 'lckfb-lichuang-c3-dev');
});
