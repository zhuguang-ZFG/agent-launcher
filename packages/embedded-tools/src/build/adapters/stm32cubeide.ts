import {
    DEFAULT_MAX_BYTES,
    checkSize,
    checkXmlSafety,
    diag,
    fail,
    getChildren,
    getDescendants,
    hasErrors,
    ok,
    parseXmlMinimal,
    type ParseBase,
    type ParseDiagnostic,
    type XmlElement,
} from "./common.ts";

export interface CubeIdeBuildConfiguration {
    name: string;
    artifactName?: string;
    projectType?: string;
    toolchainId?: string;
    mcu?: string;
    core?: string;
    debugLevel?: string;
    optimization?: string;
    cDefines: string[];
    cIncludes: string[];
}

export interface CubeIdeResult extends ParseBase {
    format: "stm32cubeide-cproject";
    projectName?: string;
    configurations: CubeIdeBuildConfiguration[];
    selectedConfigurations: CubeIdeBuildConfiguration[];
}

export interface ParseCubeIdeProjectInput {
    cproject: string;
    project?: string;
}

export interface ParseCubeIdeOptions {
    maxBytes?: number;
}

function collectOptionStrings(config: XmlElement, optionName: string, attr: "value" | "name"): string[] {
    const values: string[] = [];
    for (const option of getDescendants(config, "option")) {
        if (option.attrs.name !== optionName && !option.attrs.id?.includes(optionName)) continue;
        // superClass/id variants can vary; check listOptionValue children too
        if (attr === "value" && option.attrs.value) values.push(option.attrs.value);
    }
    // also gather listOptionValue entries under matching options
    for (const option of getDescendants(config, "option")) {
        const id = option.attrs.id ?? "";
        const name = option.attrs.name ?? "";
        const matches = id.includes(optionName) || name === optionName || option.attrs.superClass?.includes(optionName) === true;
        if (!matches) continue;
        for (const v of getChildren(option, "listOptionValue")) {
            const val = v.attrs.value;
            if (val) values.push(val);
        }
    }
    return [...new Set(values)].sort();
}

function parseCProject(input: string, diagnostics: ParseDiagnostic[]): CubeIdeBuildConfiguration[] {
    const safety = checkXmlSafety(input, ".cproject");
    if (safety) { diagnostics.push(safety); return []; }
    const parsed = parseXmlMinimal(input);
    if (parsed.error || !parsed.root) {
        diagnostics.push(diag("MalformedInput", "error", `.cproject XML is malformed: ${parsed.error ?? "unknown error"}.`));
        return [];
    }
    const root = parsed.root;
    if (root.name !== "cproject") {
        diagnostics.push(diag("MalformedInput", "error", `.cproject root element must be <cproject>, got <${root.name}>.`));
        return [];
    }
    const storageModules = getChildren(root, "storageModule");
    const cconfigStorage = storageModules.find((m) => m.attrs.moduleId === "org.eclipse.cdt.core.settings") ?? storageModules[0];
    if (!cconfigStorage) {
        diagnostics.push(diag("MalformedInput", "error", ".cproject has no storageModule for cdt settings."));
        return [];
    }
    const configs = getChildren(cconfigStorage, "cconfiguration");
    if (configs.length === 0) {
        diagnostics.push(diag("MissingRequiredField", "warning", ".cproject contains no cconfiguration entries."));
    }

    const result: CubeIdeBuildConfiguration[] = [];
    const names = new Set<string>();
    for (const cfg of configs) {
        const storage = getChildren(cfg, "storageModule");
        const settings = storage.find((s) => s.attrs.moduleId === "org.eclipse.cdt.core.settings");
        const cdtSettings = settings ?? getChildren(cfg, "storageModule")[0];
        const configName = cdtSettings?.attrs.name ?? cfg.attrs.id ?? "";
        if (!configName) {
            diagnostics.push(diag("MissingRequiredField", "error", "A cconfiguration is missing a name."));
            continue;
        }
        if (names.has(configName)) {
            diagnostics.push(diag("MalformedInput", "error", `Duplicate cconfiguration name "${configName}".`));
        } else {
            names.add(configName);
        }

        // toolChain info
        const toolChains = getDescendants(cfg, "toolChain");
        const toolChain = toolChains[0];
        const toolchainId = toolChain?.attrs.id ?? toolChain?.attrs.superClass;
        const projectType = toolChain?.attrs.superClass ?? cfg.attrs.id;

        const options = getDescendants(cfg, "option");
        const findOptionValue = (pred: (o: XmlElement) => boolean): string | undefined =>
            options.find(pred)?.attrs.value;

        const mcu = findOptionValue((o) =>
            (o.attrs.id?.includes("mcu") || o.attrs.name?.toLowerCase().includes("mcu")) === true && !!o.attrs.value,
        ) ?? findOptionValue((o) => o.attrs.superClass?.includes("mcu") === true && !!o.attrs.value);

        const core = findOptionValue((o) =>
            (o.attrs.id?.toLowerCase().includes("core") || o.attrs.name?.toLowerCase().includes("core")) === true && !!o.attrs.value,
        );

        const debugLevel = findOptionValue((o) =>
            (o.attrs.id?.toLowerCase().includes("debuglevel") || o.attrs.name?.toLowerCase().includes("debug level")) === true && !!o.attrs.value,
        );

        const optimization = findOptionValue((o) =>
            (o.attrs.id?.toLowerCase().includes("optimization.level") || o.attrs.name?.toLowerCase().includes("optimization level")) === true && !!o.attrs.value,
        );

        const artifactName = findOptionValue((o) =>
            (o.attrs.id?.toLowerCase().includes("artifactname") || o.attrs.name?.toLowerCase().includes("artifact name")) === true && !!o.attrs.value,
        );

        const cDefines = collectOptionStrings(cfg, "definedsymbols", "value");
        const cIncludes = collectOptionStrings(cfg, "includepaths", "value");

        result.push({
            name: configName,
            artifactName,
            projectType,
            toolchainId,
            mcu,
            core,
            debugLevel,
            optimization,
            cDefines,
            cIncludes,
        });
    }
    // Keep all configs (Debug/Release/etc) as required.
    return result;
}

function parseProjectName(input: string, diagnostics: ParseDiagnostic[]): string | undefined {
    const safety = checkXmlSafety(input, ".project");
    if (safety) { diagnostics.push(safety); return undefined; }
    const parsed = parseXmlMinimal(input);
    if (parsed.error || !parsed.root) {
        diagnostics.push(diag("MalformedInput", "error", `.project XML is malformed: ${parsed.error ?? "unknown error"}.`));
        return undefined;
    }
    if (parsed.root.name !== "projectDescription") {
        diagnostics.push(diag("MalformedInput", "error", `.project root element must be <projectDescription>, got <${parsed.root.name}>.`));
        return undefined;
    }
    const nameEl = getChildren(parsed.root, "name")[0];
    const name = nameEl?.text.trim();
    if (!name) {
        diagnostics.push(diag("MissingRequiredField", "warning", ".project is missing <name>."));
        return undefined;
    }
    return name;
}

export function parseCubeIdeProject(input: ParseCubeIdeProjectInput, options: ParseCubeIdeOptions = {}): CubeIdeResult {
    const maxBytes = options.maxBytes ?? DEFAULT_MAX_BYTES;
    const diagnostics: ParseDiagnostic[] = [];

    for (const [label, value] of [[".cproject", input.cproject], [".project", input.project]] as const) {
        if (typeof value !== "string") continue;
        const sizeIssue = checkSize(value, label, maxBytes);
        if (sizeIssue) diagnostics.push(sizeIssue);
    }
    if (hasErrors(diagnostics)) {
        return fail(input.cproject, diagnostics, {
            format: "stm32cubeide-cproject" as const,
            configurations: [],
            selectedConfigurations: [],
        });
    }

    const configurations = parseCProject(input.cproject, diagnostics);
    const projectName = input.project ? parseProjectName(input.project, diagnostics) : undefined;

    // selection: retain all configurations (Debug/Release); caller can choose.
    const selectedConfigurations = [...configurations];

    return ok(input.cproject, diagnostics, {
        format: "stm32cubeide-cproject" as const,
        projectName,
        configurations,
        selectedConfigurations,
    });
}
