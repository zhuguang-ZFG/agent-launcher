import assert from "node:assert/strict";
import test from "node:test";
import { parseCMakePresets, parseEspIdfProject } from "../../../packages/embedded-tools/src/build/adapters/cmake-espidf.ts";
import { parsePlatformIoIni } from "../../../packages/embedded-tools/src/build/adapters/platformio.ts";
import { parseCubeIdeProject } from "../../../packages/embedded-tools/src/build/adapters/stm32cubeide.ts";

const SHA = /^[a-f0-9]{64}$/u;

test("CMake presets parser extracts generator, toolchain, binary dir and build presets", () => {
    const input = JSON.stringify({
        version: 6,
        configurePresets: [
            { name: "debug", generator: "Ninja", binaryDir: "${sourceDir}/build/debug", toolchainFile: "cmake/arm-none-eabi.cmake",
                cacheVariables: { CMAKE_BUILD_TYPE: "Debug", CMAKE_EXPORT_COMPILE_COMMANDS: "ON" } },
            { name: "hidden-base", hidden: true },
        ],
        buildPresets: [{ name: "debug-build", configurePreset: "debug", targets: ["app"] }],
    });
    const result = parseCMakePresets(input);
    assert.equal(result.ok, true);
    assert.equal(result.executedCommands, 0);
    assert.match(result.sourceDigest, SHA);
    assert.equal(result.selectedConfigurations.length, 1);
    assert.equal(result.selectedConfigurations[0].name, "debug");
    assert.equal(result.selectedConfigurations[0].generator, "Ninja");
    assert.equal(result.selectedConfigurations[0].toolchainFile, "cmake/arm-none-eabi.cmake");
    assert.deepEqual(result.selectedConfigurations[0].cacheVariablesKeys, [
        "CMAKE_BUILD_TYPE", "CMAKE_EXPORT_COMPILE_COMMANDS",
    ]);
    assert.deepEqual(result.buildPresets[0], {
        name: "debug-build", configurePreset: "debug", targets: ["app"], inherits: [], hidden: false,
    });

    const malformed = parseCMakePresets("{broken");
    assert.equal(malformed.ok, false);
    assert.ok(malformed.diagnostics.filter((entry) => entry.severity === "error").length > 0);
    const oversized = parseCMakePresets(input, { maxBytes: 32 });
    assert.equal(oversized.ok, false);
    assert.ok(oversized.diagnostics.some((entry) => entry.code === "OversizedInput"));
});

test("ESP-IDF parser extracts target, sdkconfig values, project description and component lock", () => {
    const sdkconfig = 'CONFIG_IDF_TARGET="esp32s3"\n# CONFIG_FREERTOS_UNICORE is not set\nCONFIG_ESPTOOLPY_FLASHSIZE="4MB"\n';
    const projectDescription = JSON.stringify({ target: "esp32s3", project_name: "blink", project_version: "1.2.0" });
    const lock = JSON.stringify({ dependencies: { led_strip: { version: "2.5.1", hash: "abc123" } } });
    const result = parseEspIdfProject({ sdkconfig, projectDescription, idfComponentLock: lock });
    assert.equal(result.ok, true);
    assert.equal(result.executedCommands, 0);
    assert.equal(result.target, "esp32s3");
    assert.equal(result.sdkconfig["CONFIG_FREERTOS_UNICORE"], "n");
    assert.equal(result.sdkconfig["CONFIG_ESPTOOLPY_FLASHSIZE"], '"4MB"');
    assert.equal(result.projectDescription?.projectName, "blink");
    assert.deepEqual(result.componentLock?.entries, [{ name: "led_strip", version: "2.5.1", source: undefined, hash: "abc123" }]);
    assert.equal(result.selectedConfigurations[0].name, "espidf-esp32s3");

    const mismatch = parseEspIdfProject({
        sdkconfig,
        projectDescription: JSON.stringify({ target: "esp32" }),
    });
    assert.equal(mismatch.ok, true);
    assert.ok(mismatch.diagnostics.some((entry) => entry.message.includes("differs from sdkconfig")));
    const malformed = parseEspIdfProject({ sdkconfig, projectDescription: "{bad" });
    assert.equal(malformed.ok, false);
    assert.ok(malformed.diagnostics.some((entry) => entry.severity === "error" && entry.code === "MalformedInput"));
});

test("PlatformIO parser extracts envs, flags unfixed versions and rejects duplicate sections", () => {
    const input = [
        "[env:esp32]",
        "platform = espressif32 @ 6.9.0",
        "board = esp32dev",
        "framework = arduino, espidf",
        "build_type = debug",
        "upload_port = COM3",
        "",
        "[env:stm32]",
        "platform = ststm32",
        "board = nucleo_f103rb",
        "",
    ].join("\n");
    const result = parsePlatformIoIni(input);
    assert.equal(result.ok, true);
    assert.equal(result.executedCommands, 0);
    assert.deepEqual(result.envs.map((env) => env.name), ["esp32", "stm32"]);
    assert.deepEqual(result.envs[0].framework, ["arduino", "espidf"]);
    assert.equal(result.envs[0].buildType, "debug");
    assert.equal(result.envs[0].uploadPort, "COM3");
    assert.ok(result.diagnostics.some((entry) => entry.code === "UnpinnedVersion" && entry.path === "env:stm32.platform"));
    assert.equal(result.selectedConfigurations.length, 2);

    const duplicate = parsePlatformIoIni("[env:a]\nboard = b\n[env:a]\nboard = c\n");
    assert.equal(duplicate.ok, false);
    assert.ok(duplicate.diagnostics.some((entry) => entry.severity === "error" && entry.code === "MalformedInput"));
    const oversized = parsePlatformIoIni(input, { maxBytes: 16 });
    assert.equal(oversized.ok, false);
});

test("STM32CubeIDE parser retains Debug/Release configurations and rejects DTD or duplicate names", () => {
    const cproject = `<?xml version="1.0" encoding="UTF-8"?>
<cproject>
  <storageModule moduleId="org.eclipse.cdt.core.settings">
    <cconfiguration id="debug">
      <storageModule moduleId="org.eclipse.cdt.core.settings" name="Debug">
        <toolChain id="arm.toolchain" superClass="arm"/>
        <option id="mcu.id" value="STM32F103C8"/>
      </storageModule>
    </cconfiguration>
    <cconfiguration id="release">
      <storageModule moduleId="org.eclipse.cdt.core.settings" name="Release">
        <option id="mcu.id" value="STM32F103C8"/>
        <option id="optimization.level" value="-O2"/>
      </storageModule>
    </cconfiguration>
  </storageModule>
</cproject>`;
    const project = "<projectDescription><name>Blink</name></projectDescription>";
    const result = parseCubeIdeProject({ cproject, project });
    assert.equal(result.ok, true);
    assert.equal(result.executedCommands, 0);
    assert.equal(result.projectName, "Blink");
    assert.deepEqual(result.configurations.map((config) => config.name), ["Debug", "Release"]);
    assert.equal(result.configurations[0].mcu, "STM32F103C8");
    assert.equal(result.configurations[0].toolchainId, "arm.toolchain");
    assert.equal(result.selectedConfigurations.length, 2);

    const dtd = parseCubeIdeProject({ cproject: "<!DOCTYPE cproject>" + cproject });
    assert.equal(dtd.ok, false);
    assert.ok(dtd.diagnostics.some((entry) => entry.severity === "error" && (entry.code === "MalformedInput" || entry.code === "UnsafeXml")));
    const duplicate = parseCubeIdeProject({
        cproject: cproject.replace('name="Release"', 'name="Debug"'),
    });
    assert.equal(duplicate.ok, false);
    assert.ok(duplicate.diagnostics.some((entry) => entry.severity === "error" && entry.code === "MalformedInput"));
});
