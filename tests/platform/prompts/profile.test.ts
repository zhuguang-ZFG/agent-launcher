import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { ContractError } from "../../../packages/contracts/src/index.ts";
import { buildCliPromptProfile } from "../../../packages/prompt-system/src/profile.ts";
import { loadTemplateBundle, selectDomainTemplate } from "../../../packages/prompt-system/src/templates.ts";

const repository = fileURLToPath(new URL("../../../", import.meta.url));
const bundleDirectory = join(repository, "packages", "prompt-system", "resources", "modes-v2");
const skillPath = join(repository, "docs", "assets", "chipdeck", "skills", "build-diagnose", "SKILL.md");

function sha256(text: string): string {
    return createHash("sha256").update(text, "utf8").digest("hex");
}

function expectCode(action: () => unknown, code: string, label: string): void {
    assert.throws(action, (error: unknown) => {
        assert.ok(error instanceof ContractError, `${label}: expected ContractError, got ${String(error)}`);
        assert.equal(error.code, code, `${label}: expected ${code}, got ${error.code}`);
        return true;
    });
}

test("CLI prompt profile composes ask and build modes distinctly", () => {
    const ask = buildCliPromptProfile({ bundleDirectory, workMode: "ask" as any });
    const build = buildCliPromptProfile({ bundleDirectory, workMode: "build" as any });

    assert.ok(ask.systemPrompt.length > 0);
    assert.ok(build.systemPrompt.length > 0);
    assert.notEqual(ask.systemPrompt, build.systemPrompt);

    assert.ok(ask.manifest.templateRefs.some(ref => ref.id === "chipdeck.roles.plan.ask"));
    assert.ok(build.manifest.templateRefs.some(ref => ref.id === "chipdeck.roles.build"));
    assert.ok(ask.manifest.sections.some(section => section.id === "chipdeck.roles.plan.ask"));
    assert.ok(build.manifest.sections.some(section => section.id === "chipdeck.roles.build"));

    for (const profile of [ask, build]) {
        assert.ok(profile.manifest.sections.some(section => section.id === "chipdeck.core"));
        assert.ok(profile.manifest.sections.some(section => section.id === "chipdeck.runtime-context"));
    }
});

test("CLI prompt profile includes an explicit skill only when selected", () => {
    const skillText = readFileSync(skillPath, "utf8").trim();
    const withSkill = buildCliPromptProfile({
        bundleDirectory,
        workMode: "build" as any,
        skills: [{ id: "chipdeck.build-diagnose", version: "1.0.0-design", text: skillText }],
    });
    const withoutSkill = buildCliPromptProfile({ bundleDirectory, workMode: "build" as any });

    assert.ok(withSkill.systemPrompt.includes(skillText));
    const skillSection = withSkill.manifest.sections.find(section => section.id === "skill.chipdeck.build-diagnose");
    assert.ok(skillSection, "expected a skill section");
    assert.equal(skillSection!.contentDigest, sha256(skillText));

    assert.ok(!withoutSkill.manifest.sections.some(section => section.role === "skill"));
});

test("CLI prompt profile adds a domain section only when requested", () => {
    const bundle = loadTemplateBundle(bundleDirectory);
    const domain = selectDomainTemplate(bundle, "chipdeck.domains.mcu");
    assert.ok(domain);

    const withDomain = buildCliPromptProfile({
        bundleDirectory,
        workMode: "build" as any,
        domainTemplateId: "chipdeck.domains.mcu",
    });
    const withoutDomain = buildCliPromptProfile({ bundleDirectory, workMode: "build" as any });

    assert.ok(withDomain.manifest.sections.some(section => section.id === "chipdeck.domains.mcu"));
    assert.ok(withDomain.systemPrompt.includes(domain!.text.trim()));
    assert.ok(!withoutDomain.manifest.sections.some(section => section.id === "chipdeck.domains.mcu"));
});

test("CLI prompt profile rejects invalid modes, duplicate skills, and empty skill text", () => {
    expectCode(() => buildCliPromptProfile({ bundleDirectory, workMode: "nope" as any }), "ModeUnavailable", "unknown mode");

    const skillText = readFileSync(skillPath, "utf8").trim();
    expectCode(() => buildCliPromptProfile({
        bundleDirectory,
        workMode: "build" as any,
        skills: [
            { id: "chipdeck.build-diagnose", version: "1.0.0-design", text: skillText },
            { id: "chipdeck.build-diagnose", version: "1.0.0-design", text: skillText },
        ],
    }), "InvalidInput", "duplicate skill");

    expectCode(() => buildCliPromptProfile({
        bundleDirectory,
        workMode: "build" as any,
        skills: [{ id: "chipdeck.build-diagnose", version: "1.0.0-design", text: "   " }],
    }), "InvalidInput", "empty skill text");
});

test("CLI prompt profile manifest digests are well-formed", () => {
    const profile = buildCliPromptProfile({ bundleDirectory, workMode: "ask" as any });
    assert.ok(profile.systemPrompt.length > 0);
    for (const section of profile.manifest.sections) {
        assert.match(section.contentDigest, /^[0-9a-f]{64}$/u);
    }
});
