import assert from "node:assert/strict";
import { test } from "node:test";
import type { YoctoBuildConfig } from "../../../packages/contracts/src/system-integration.ts";
import {
    parseYoctoTaskDiagnostics,
    yoctoPlan,
    YoctoPlanError,
} from "../../../packages/embedded-tools/src/index.ts";

const ref = {
    id: "11111111-1111-4111-8111-111111111111",
    version: "1",
    digest: "a".repeat(64),
};

const config: YoctoBuildConfig = {
    pokyCommit: "a".repeat(40),
    bitbakeCommit: "b".repeat(40),
    layers: [
        { name: "meta", ref: "scarthgap", commit: "c".repeat(40) },
        { name: "meta-custom", ref: "scarthgap", commit: "d".repeat(40) },
    ],
    bblayersRef: ref,
    machine: "raspberrypi4-64",
    distro: "poky",
    imageRecipe: "core-image-minimal",
    localConfRef: ref,
    bbappendRefs: [ref],
    sourceRevisionPins: [
        { recipe: "linux-raspberrypi", srcrev: "e".repeat(40), sourceDigest: "f".repeat(64) },
        { recipe: "busybox", srcrev: "1".repeat(40), sourceDigest: "2".repeat(64) },
    ],
    devicetreeRefs: [ref],
    bootloaderRefs: [ref],
    packageConfigRefs: [ref],
    expectedArtifacts: ["kernel", "rootfs", "disk-image"],
};

const bitbake = { bitbakePath: "/srv/poky/bitbake/bin/bitbake" };

test("yoctoPlan keeps layer order and separates fetch from recipe execution", () => {
    const plan = yoctoPlan(config, bitbake);
    assert.deepEqual(plan.layers.map((layer) => layer.name), ["meta", "meta-custom"]);
    assert.equal(plan.machine, "raspberrypi4-64");
    assert.equal(plan.distro, "poky");
    assert.equal(plan.steps.length, 2);
    const [fetch, build] = plan.steps;
    assert.equal(fetch.id, "fetch-sources");
    assert.equal(fetch.authorizationBoundary, "source-fetch");
    assert.deepEqual(fetch.args, ["--continue", "linux-raspberrypi:do_fetch", "busybox:do_fetch"]);
    assert.deepEqual(fetch.env, {});
    assert.equal(build.id, "build-image");
    assert.equal(build.authorizationBoundary, "recipe-execution");
    assert.deepEqual(build.args, ["--continue", "core-image-minimal"]);
    assert.equal(build.env.BB_NO_NETWORK, "1");
    assert.equal(fetch.executable, bitbake.bitbakePath);
    assert.equal(build.executable, bitbake.bitbakePath);
});

test("yoctoPlan rejects unpinned or malformed frozen inputs", () => {
    const rejects = (mutate: (draft: typeof config) => void) => {
        const draft = structuredClone(config) as typeof config;
        mutate(draft);
        assert.throws(
            () => yoctoPlan(draft, bitbake),
            (error: unknown) => error instanceof YoctoPlanError && error.code === "InvalidYoctoConfig",
        );
    };
    rejects((draft) => { draft.pokyCommit = "latest"; });
    rejects((draft) => { draft.layers = []; });
    rejects((draft) => { draft.layers.push({ ...draft.layers[0] }); });
    rejects((draft) => { draft.layers[0].commit = "short"; });
    rejects((draft) => { draft.sourceRevisionPins[0].srcrev = "master"; });
    rejects((draft) => { draft.sourceRevisionPins[0].sourceDigest = "xyz"; });
    rejects((draft) => { draft.machine = "../escape"; });
    rejects((draft) => { draft.expectedArtifacts = []; });
    assert.throws(
        () => yoctoPlan(config, { bitbakePath: "bitbake" }),
        (error: unknown) => error instanceof YoctoPlanError && error.code === "InvalidYoctoConfig",
    );
});

test("task diagnostics preserve raw lines and never guess attribution", () => {
    const log = [
        "ERROR: linux-raspberrypi-6.6.22+git-r0 do_fetch: Fetcher failure: Connection reset",
        "WARNING: core-image-minimal - QA Issue: Package RDEPENDS on nonexistent",
        "NOTE: some un-attributed note",
        "random interleaved build output",
        "ERROR: busybox-1.36.1-r0 do_compile: Compilation error",
    ].join("\n");
    const diagnostics = parseYoctoTaskDiagnostics(log);
    assert.equal(diagnostics.length, 5);
    assert.equal(diagnostics[0].task, "linux-raspberrypi-6.6.22+git-r0");
    assert.equal(diagnostics[0].severity, "error");
    assert.match(diagnostics[0].message, /Fetcher failure/u);
    assert.equal(diagnostics[0].rawLine, log.split("\n")[0]);
    assert.equal(diagnostics[1].task, null);
    assert.equal(diagnostics[1].severity, "warning");
    assert.equal(diagnostics[2].task, null);
    assert.equal(diagnostics[3].task, null);
    assert.equal(diagnostics[3].message, "random interleaved build output");
    assert.equal(diagnostics[3].rawLine, "random interleaved build output");
    assert.equal(diagnostics[4].task, "busybox-1.36.1-r0");
});
