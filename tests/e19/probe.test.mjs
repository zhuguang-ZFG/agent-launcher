import test from 'node:test';
import assert from 'node:assert/strict';
import { probeEnvironment, PROBE_SCHEMA_VERSION } from '../../scripts/e19/probe.mjs';

function commandRunnerFrom(entries) {
    return async command => entries[command] ?? { ok: false, reason: 'command-not-found' };
}

test('E19-A-1 probe is local-only and reports tool, capacity, and blocked decisions', async () => {
    const report = await probeEnvironment({
        platform: 'linux',
        arch: 'x64',
        osType: 'Linux',
        osRelease: '6.8.0',
        cwd: '/srv/e19',
        now: () => '2026-12-12T00:00:00.000Z',
        totalMemoryBytes: 4 * 1024 ** 3,
        disk: { available: true, root: '/', freeBytes: 20 * 1024 ** 3, totalBytes: 40 * 1024 ** 3 },
        commandRunner: commandRunnerFrom({
            node: { ok: true, version: '24.14.0' },
            npm: { ok: true, version: '11.9.0' },
            git: { ok: true, version: '2.45.0' },
            python3: { ok: true, version: '3.12.0' },
            gcc: { ok: true, version: '13.2.0' },
            'g++': { ok: true, version: '13.2.0' },
            make: { ok: true, version: '4.3' },
            tar: { ok: true, version: '1.35' },
            xz: { ok: true, version: '5.4.0' },
            curl: { ok: true, version: '8.5.0' },
        }),
    });
    assert.equal(report.schemaVersion, PROBE_SCHEMA_VERSION);
    assert.equal(report.mode, 'local-read-only');
    assert.equal(report.actions.network, false);
    assert.equal(report.actions.install, false);
    assert.equal(report.transport.ssh, 'not-probed');
    assert.equal(report.host.osType, 'Linux');
    assert.equal(report.host.osRelease, '6.8.0');
    assert.equal('hostname' in report.host, false);
    assert.equal(report.filesystem.semantics, 'not-probed');
    assert.equal(report.processControl.containment, 'not-probed');
    assert.equal(report.wsl.state, 'not-probed');
    assert.equal(report.tools.find(tool => tool.name === 'node').version, '24.14.0');
    assert.equal(report.capacity.capabilities.smallBuild.ready, true);
    assert.equal(report.capacity.capabilities.fullYocto.ready, false);
    assert.ok(report.blockedReasons.includes('full-yocto:full-yocto-memory-below-8GiB'));
    assert.ok(report.blockedReasons.includes('filesystem-semantics:not-probed'));
    assert.ok(report.blockedReasons.includes('process-tree-containment:not-probed'));
});

test('E19-A-1 probe preserves explicit missing-tool and unknown-capacity blocks', async () => {
    const report = await probeEnvironment({
        platform: 'win32',
        arch: 'x64',
        osType: 'Windows_NT',
        osRelease: '10.0',
        cwd: 'C:\\work',
        now: () => '2026-12-12T00:00:00.000Z',
        totalMemoryBytes: Number.NaN,
        disk: { available: false, root: 'C:\\', reason: 'disk-capacity-unavailable' },
        commandRunner: commandRunnerFrom({ node: { ok: true, version: '24.14.0' } }),
    });
    assert.ok(report.blockedReasons.includes('missing-tool:gcc'));
    assert.ok(report.blockedReasons.includes('full-yocto:memory-capacity-unavailable'));
    assert.ok(report.blockedReasons.includes('full-yocto:disk-capacity-unavailable'));
    assert.equal(report.capacity.disk.available, false);
    assert.equal(report.actions.ssh, false);
});

for (const [freeBytes, ready] of [[90_000_000_000 - 1, false], [90_000_000_000, true]]) {
    test(`E19-A-1 Yocto disk capacity precheck at ${freeBytes} bytes is ${ready}`, async () => {
        const report = await probeEnvironment({
            totalMemoryBytes: 16 * 1024 ** 3,
            disk: { available: true, root: '/', freeBytes, totalBytes: 120_000_000_000 },
            commandRunner: async () => ({ ok: true, version: '1.0.0' }),
        });

        assert.equal(report.capacity.capabilities.fullYocto.ready, ready);
        assert.deepEqual(report.capacity.capabilities.fullYocto.blockedReasons,
            ready ? [] : ['full-yocto-disk-below-90GB']);
        assert.equal(report.blockedReasons.includes('full-yocto:full-yocto-disk-below-90GB'), !ready);
        assert.ok(report.blockedReasons.includes('filesystem-semantics:not-probed'));
        assert.ok(report.blockedReasons.includes('process-tree-containment:not-probed'));
        assert.equal(report.transport.ssh, 'not-probed');
    });
}
