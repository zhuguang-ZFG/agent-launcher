export type ParamKind = "required" | "optional" | "flag";

export interface RegistryParam {
    readonly name: string;
    readonly value: ParamKind;
    readonly help: string;
}

export interface RegistryAvailability {
    readonly state: "available" | "unavailable";
    readonly reason?: string;
    readonly backend?: string;
}

export interface RegistryCommand {
    readonly id: string;
    readonly aliases: readonly string[];
    readonly summary: string;
    readonly params?: readonly RegistryParam[];
    readonly actions?: readonly string[];
    readonly availability: RegistryAvailability;
    readonly actionAvailability?: Readonly<Record<string, RegistryAvailability>>;
}

export interface HelpAction {
    readonly name: string;
    readonly available: boolean;
    readonly reason: string | null;
}

export interface CommandHelpEntry {
    readonly commandId: string;
    readonly slash: string;
    readonly aliases: readonly string[];
    readonly summary: string;
    readonly available: boolean;
    readonly reason: string | null;
    readonly backend: string | null;
    readonly params: readonly RegistryParam[];
    readonly actions: readonly HelpAction[] | null;
}

export type WithheldReason =
    | "invalid-definition"
    | "missing-chinese-summary"
    | "missing-chinese-parameter-help"
    | "missing-availability"
    | "missing-unavailable-reason";

export interface WithheldContribution {
    readonly commandId: string;
    readonly reason: WithheldReason;
}

export interface CommandHelpCatalog {
    readonly entries: readonly CommandHelpEntry[];
    readonly withheld: readonly WithheldContribution[];
    readonly handbook: "docs/CHIPDECK-COMMANDS.md";
}

export interface CommandCandidate {
    readonly commandId: string;
    readonly slash: string;
    readonly summary: string;
    readonly available: boolean;
    readonly reason: string | null;
}

export type HelpLookup =
    | { readonly state: "found"; readonly entry: CommandHelpEntry }
    | { readonly state: "not-found"; readonly query: string }
    | { readonly state: "ambiguous"; readonly query: string; readonly commandIds: readonly string[] };

const chinese = /[\u4e00-\u9fff]/;

const isName = (value: unknown): value is string => typeof value === "string" && value.length > 0;

function withholdReason(command: RegistryCommand & Record<string, unknown>): WithheldReason | null {
    if (!isName(command?.id) || !Array.isArray(command.aliases) || !command.aliases.every(isName)) {
        return "invalid-definition";
    }
    if (typeof command.summary !== "string" || !chinese.test(command.summary)) return "missing-chinese-summary";
    for (const param of command.params ?? []) {
        if (typeof param?.help !== "string" || !chinese.test(param.help)) return "missing-chinese-parameter-help";
    }
    const availability = command.availability;
    if (!availability || !["available", "unavailable"].includes(availability.state)) return "missing-availability";
    if (availability.state === "unavailable" && !availability.reason) return "missing-unavailable-reason";
    return null;
}

// help 页、命令面板、斜杠候选与 CLI 共用注册表的中文释义和不可用原因；缺中文释义的
// 贡献保留在 withheld 中审计，但不生成可执行入口。
export function describeCommands(commands: readonly RegistryCommand[]): CommandHelpCatalog {
    const entries: CommandHelpEntry[] = [];
    const withheld: WithheldContribution[] = [];
    for (const command of commands) {
        const reason = withholdReason(command as RegistryCommand & Record<string, unknown>);
        if (reason) {
            withheld.push({ commandId: isName(command?.id) ? command.id : "(missing)", reason });
            continue;
        }
        const unavailable = command.availability.state === "unavailable";
        const actionAvailability = command.actionAvailability ?? {};
        const actions = Array.isArray(command.actions) && command.actions.length > 0
            ? command.actions.map((name) => {
                const state = actionAvailability[name] ?? command.availability;
                return {
                    name,
                    available: state.state === "available",
                    reason: state.state === "unavailable" ? state.reason ?? null : null,
                };
            })
            : null;
        entries.push({
            commandId: command.id,
            slash: `/${command.aliases[0]}`,
            aliases: Object.freeze([...command.aliases]),
            summary: command.summary,
            available: !unavailable,
            reason: unavailable ? command.availability.reason ?? null : null,
            backend: command.availability.backend ?? null,
            params: Object.freeze([...(command.params ?? [])]),
            actions: actions ? Object.freeze(actions.map((action) => Object.freeze(action))) : null,
        });
    }
    return { entries: Object.freeze(entries), withheld: Object.freeze(withheld), handbook: "docs/CHIPDECK-COMMANDS.md" };
}

// 斜杠候选与命令面板是同一目录的投影，不复制静态执行表。
export function candidates(catalog: CommandHelpCatalog): readonly CommandCandidate[] {
    return Object.freeze(catalog.entries.map((entry) => Object.freeze({
        commandId: entry.commandId,
        slash: entry.slash,
        summary: entry.summary,
        available: entry.available,
        reason: entry.reason,
    })));
}

// UI 点击、键盘与 CLI 都按同一 commandId 解析；别名不唯一时拒绝执行而不是挑一个。
export function resolveHelp(catalog: CommandHelpCatalog, query: string): HelpLookup {
    const key = String(query ?? "").trim();
    if (key.length === 0) return { state: "not-found", query: key };
    const byId = catalog.entries.find((entry) => entry.commandId === key);
    if (byId) return { state: "found", entry: byId };
    const byAlias = catalog.entries.filter((entry) => entry.aliases.includes(key));
    if (byAlias.length === 1) return { state: "found", entry: byAlias[0] };
    if (byAlias.length > 1) return { state: "ambiguous", query: key, commandIds: Object.freeze(byAlias.map((entry) => entry.commandId)) };
    return { state: "not-found", query: key };
}
