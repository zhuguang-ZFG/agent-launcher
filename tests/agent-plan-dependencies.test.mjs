import test from 'node:test';
import assert from 'node:assert/strict';
import { parsePacketDependencies } from '../scripts/lib/agent-plan-dependencies.mjs';

test('F01 bootstrap accepts no runtime predecessor', () => {
    assert.deepEqual(parsePacketDependencies('**dependsOn:** 无。\r\n', 'F01'), []);
});

test('E15 host analysis does not acquire hardware or simulation prerequisites from branch notes', () => {
    const packet = [
        '**dependsOn:** F13、E02、E03、E04、E07。',
        '',
        '**依赖说明:** ELF/map另需E12步骤6；simulation另需E08/E09，host不等待E10–E14。',
    ].join('\n');
    assert.deepEqual(parsePacketDependencies(packet, 'E15'), ['F13', 'E02', 'E03', 'E04', 'E07']);
});

test('S12 download foundation does not wait for optional consumers', () => {
    const packet = '**dependsOn:** F13。\n**依赖说明:** 特定桥与扩展包另等S03、S05、S06、S07。';
    assert.deepEqual(parsePacketDependencies(packet, 'S12'), ['F13']);
});

test('ambiguous mixed declarations fail instead of silently weakening or expanding prerequisites', () => {
    for (const declaration of [
        'F13；E01、E02。',
        'S01、S02；Agent桥另需S03。',
        'E01–E03',
        'F13 missing E01',
        '',
    ]) {
        assert.throws(() => parsePacketDependencies(`**dependsOn:** ${declaration}`, 'S04'), /only packet IDs/);
    }
});

test('missing, duplicate, and self prerequisites cannot be reported as a valid graph', () => {
    assert.throws(() => parsePacketDependencies('no declaration', 'F01'), /exactly one/);
    assert.throws(() => parsePacketDependencies('**dependsOn:** 无\n**dependsOn:** F03', 'F04'), /exactly one/);
    assert.throws(() => parsePacketDependencies('**dependsOn:** F03、F03', 'F04'), /duplicate/);
    assert.throws(() => parsePacketDependencies('**dependsOn:** F04', 'F04'), /itself/);
});
