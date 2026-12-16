import { parseArgs } from 'node:util';
import { createHash } from 'node:crypto';
import { lstatSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { preparePiModelData } from './prepare-pi-model-data.mjs';

const repository = fileURLToPath(new URL('../', import.meta.url));
const digest = (bytes) => createHash('sha256').update(bytes).digest('hex');

const rawStdinPatches = [
    ['packages/coding-agent/src/cli/args.ts', [
        ['\tprint?: boolean;\n', '\tprint?: boolean;\n\t/** Keep piped stdin text verbatim instead of trimming it. */\n\tstdinRaw?: boolean;\n'],
        ['\t\t} else if (arg === "--export" && i + 1 < args.length) {',
            '\t\t} else if (arg === "--stdin-raw") {\n\t\t\tresult.stdinRaw = true;\n\t\t} else if (arg === "--export" && i + 1 < args.length) {'],
        ['  --print, -p                    Non-interactive mode: process prompt and exit\n',
            '  --print, -p                    Non-interactive mode: process prompt and exit\n  --stdin-raw                    Use piped stdin bytes verbatim as the prompt (no trim)\n'],
    ]],
    ['packages/coding-agent/src/main.ts', [
        ['async function readPipedStdin(): Promise<string | undefined> {', 'async function readPipedStdin(raw = false): Promise<string | undefined> {'],
        ['resolve(data.trim() || undefined);', 'resolve(raw ? (data || undefined) : (data.trim() || undefined));'],
        ['stdinContent = await readPipedStdin();', 'stdinContent = await readPipedStdin(parsed.stdinRaw);'],
    ]],
];

// Kimi Code CLI palette, mapped to Pi's theme slots. Sources:
// https://github.com/MoonshotAI/kimi-code apps/kimi-code/src/tui/theme/colors.ts (MIT).
const kimiDarkTheme = {
    $schema: 'https://pi.dev/schemas/theme.schema.json',
    name: 'dark',
    appearance: 'dark',
    colors: {
        accent: '#4FA8FF',
        border: '#5A5A5A',
        borderAccent: '#E8A838',
        borderMuted: '#5A5A5A',
        success: '#4EC87E',
        error: '#E85454',
        warning: '#E8A838',
        muted: '#888888',
        dim: '#6B6B6B',
        text: '#E0E0E0',
        thinkingText: '#888888',
        selectedBg: '#2A2A2A',
        scrollbarTrack: '#3A3A3A',
        scrollbarThumb: '#6B6B6B',
        searchMatchBg: '#3A3320',
        searchMatchText: '#E8A838',
        userMessageBg: '#262626',
        userMessageText: '#FFCB6B',
        customMessageBg: '#2A2A2A',
        customMessageText: '#E0E0E0',
        customMessageLabel: '#4FA8FF',
        toolPendingBg: '#262626',
        toolSuccessBg: '#1E3326',
        toolErrorBg: '#3B2020',
        toolTitle: '#F5F5F5',
        toolOutput: '#E0E0E0',
        mdHeading: '#E0E0E0',
        mdLink: '#4FA8FF',
        mdLinkUrl: '#6B6B6B',
        mdCode: '#4FA8FF',
        mdCodeBlock: '#E0E0E0',
        mdCodeBlockBorder: '#6B6B6B',
        mdQuote: '#888888',
        mdQuoteBorder: '#888888',
        mdHr: '#5A5A5A',
        mdListBullet: '#E0E0E0',
        toolDiffAdded: '#4EC87E',
        toolDiffRemoved: '#E85454',
        toolDiffContext: '#6B6B6B',
        syntaxComment: '#6B6B6B',
        syntaxKeyword: '#4FA8FF',
        syntaxFunction: '#E8A838',
        syntaxVariable: '#7DD3FC',
        syntaxString: '#C3E88D',
        syntaxNumber: '#F78C6C',
        syntaxType: '#C792EA',
        syntaxOperator: '#888888',
        syntaxPunctuation: '#6B6B6B',
        thinkingOff: '#5A5A5A',
        thinkingMinimal: '#5A5A5A',
        thinkingLow: '#5A5A5A',
        thinkingMedium: '#5A5A5A',
        thinkingHigh: '#5A5A5A',
        thinkingXhigh: '#5A5A5A',
        thinkingMax: '#5A5A5A',
        bashMode: '#BD93F9',
    },
    export: { pageBg: '#161616', cardBg: '#1E1E1E', infoBg: '#202020' },
};

const kimiLightTheme = {
    $schema: 'https://pi.dev/schemas/theme.schema.json',
    name: 'light',
    appearance: 'light',
    colors: {
        accent: '#1565C0',
        border: '#737373',
        borderAccent: '#92660A',
        borderMuted: '#737373',
        success: '#0E7A38',
        error: '#B91C1C',
        warning: '#92660A',
        muted: '#454545',
        dim: '#5F5F5F',
        text: '#1A1A1A',
        thinkingText: '#454545',
        selectedBg: '#E6E6E6',
        scrollbarTrack: '#E0E0E0',
        scrollbarThumb: '#737373',
        searchMatchBg: '#FFF4EB',
        searchMatchText: '#92660A',
        userMessageBg: '#F2F2F2',
        userMessageText: '#9A4A00',
        customMessageBg: '#F0F0F0',
        customMessageText: '#1A1A1A',
        customMessageLabel: '#1565C0',
        toolPendingBg: '#F2F2F2',
        toolSuccessBg: '#E8F5EC',
        toolErrorBg: '#FBEBEB',
        toolTitle: '#1A1A1A',
        toolOutput: '#1A1A1A',
        mdHeading: '#1A1A1A',
        mdLink: '#1565C0',
        mdLinkUrl: '#5F5F5F',
        mdCode: '#1565C0',
        mdCodeBlock: '#1A1A1A',
        mdCodeBlockBorder: '#5F5F5F',
        mdQuote: '#454545',
        mdQuoteBorder: '#454545',
        mdHr: '#737373',
        mdListBullet: '#1A1A1A',
        toolDiffAdded: '#0E7A38',
        toolDiffRemoved: '#B91C1C',
        toolDiffContext: '#5F5F5F',
        syntaxComment: '#5F5F5F',
        syntaxKeyword: '#1565C0',
        syntaxFunction: '#92660A',
        syntaxVariable: '#0F6FAF',
        syntaxString: '#0E7A38',
        syntaxNumber: '#92660A',
        syntaxType: '#6D4BC2',
        syntaxOperator: '#454545',
        syntaxPunctuation: '#5F5F5F',
        thinkingOff: '#737373',
        thinkingMinimal: '#737373',
        thinkingLow: '#737373',
        thinkingMedium: '#737373',
        thinkingHigh: '#737373',
        thinkingXhigh: '#737373',
        thinkingMax: '#737373',
        bashMode: '#7C3AED',
    },
    export: { pageBg: '#FFFFFF', cardBg: '#F8F8F8', infoBg: '#F2F2F2' },
};

const embitWelcomeSource = `import type { Component } from "@earendil-works/pi-tui";
import { truncateToWidth, visibleWidth } from "@earendil-works/pi-tui";
import { theme } from "../theme/theme.ts";

export interface EmbitWelcomeProps {
	version: string;
	cwd: string;
	sessionId: string;
	model?: string;
}

export class EmbitWelcomeComponent implements Component {
	private readonly props: EmbitWelcomeProps;

	constructor(props: EmbitWelcomeProps) {
		this.props = props;
	}

	invalidate(): void {}

	render(width: number): string[] {
		const safeWidth = Math.max(0, width);
		const primary = (s: string): string => theme.fg("accent", s);
		const boldPrimary = (s: string): string => theme.bold(theme.fg("accent", s));
		const dim = (s: string): string => theme.fg("muted", s);
		const boldDim = (s: string): string => theme.bold(theme.fg("muted", s));
		const warning = (s: string): string => theme.fg("warning", s);
		const loggedOut = this.props.model === undefined;
		if (safeWidth < 24) {
			const title = boldPrimary("Welcome to Embit!");
			const prompt = loggedOut
				? warning("Run /login or /provider to get started.")
				: dim("Send /help for help information.");
			const model = loggedOut ? warning("not set, run /login or /provider") : (this.props.model ?? "");
			return ["", title, prompt, "Model: " + model].map((line) => truncateToWidth(line, safeWidth, "…"));
		}
		const innerWidth = Math.max(1, safeWidth - 4);
		const pad = "  ";
		const logo = ["▐█▛█▛█▌", "▐█████▌"];
		const logoWidth = Math.max(...logo.map((row) => visibleWidth(row)));
		const gap = "  ";
		const textWidth = Math.max(4, innerWidth - logoWidth - gap.length);
		const rightRow0 = truncateToWidth(boldPrimary("Welcome to Embit!"), textWidth, "…");
		const rightRow1 = truncateToWidth(
			dim(loggedOut ? "Run /login or /provider to get started." : "Send /help for help information."),
			textWidth,
			"…",
		);
		const headerLines = [
			theme.fg("accent", logo[0].padEnd(logoWidth)) + gap + rightRow0,
			theme.fg("accent", logo[1].padEnd(logoWidth)) + gap + rightRow1,
		];
		const modelValue = loggedOut ? warning("not set, run /login or /provider") : (this.props.model ?? "");
		const infoLines = [
			boldDim("Directory: ") + theme.fg("text", this.props.cwd),
			boldDim("Session:   ") + theme.fg("text", this.props.sessionId),
			boldDim("Model:     ") + modelValue,
			boldDim("Version:   ") + theme.fg("text", this.props.version),
		];
		const contentLines = [...headerLines, "", ...infoLines];
		const inner = Math.max(0, safeWidth - 2);
		const lines: string[] = [
			"",
			primary("╭" + "─".repeat(inner) + "╮"),
			primary("│") + " ".repeat(inner) + primary("│"),
		];
		for (const content of contentLines) {
			const truncated = truncateToWidth(content, innerWidth, "…");
			const vis = visibleWidth(truncated);
			const rightPad = Math.max(0, innerWidth - vis);
			lines.push(primary("│") + pad + truncated + " ".repeat(rightPad) + primary("│"));
		}
		lines.push(primary("│") + " ".repeat(inner) + primary("│"));
		lines.push(primary("╰" + "─".repeat(inner) + "╯"));
		lines.push("");
		return lines.map((line) => truncateToWidth(line, safeWidth, "…"));
	}
}
`;

const embitUserMessageSource = `import type { MarkdownTheme } from "@earendil-works/pi-tui";
import { Container, Text, truncateToWidth } from "@earendil-works/pi-tui";
import type { MarkdownTransformer } from "../../../core/extensions/types.ts";
import { getMarkdownTheme, theme } from "../theme/theme.ts";

export class UserMessageComponent extends Container {
	private readonly text: string;

	constructor(
		text: string,
		_markdownTheme: MarkdownTheme = getMarkdownTheme(),
		_outputPad = 1,
		_markdownTransformers: readonly MarkdownTransformer[] = [],
		_messageId?: string,
		_timestamp?: string,
	) {
		super();
		this.text = text;
	}

	setOutputPad(_padding: number): void {}

	override render(width: number): readonly string[] {
		if (width <= 0) {
			return [""];
		}
		const marker = theme.bold(theme.fg("userMessageText", "❯ "));
		const contentWidth = Math.max(1, width - 2);
		const styled = theme.bold(theme.fg("userMessageText", this.text));
		const body = new Text(styled, 0, 0).render(contentWidth);
		const lines: string[] = [""];
		for (let i = 0; i < body.length; i++) {
			lines.push(truncateToWidth((i === 0 ? marker : "  ") + body[i], width, "…"));
		}
		return lines;
	}
}
`;

const embitFooterSource = `import { isAbsolute, relative, resolve, sep } from "node:path";
import type { Component } from "@earendil-works/pi-tui";
import { truncateToWidth, visibleWidth } from "@earendil-works/pi-tui";
import type { AgentSession } from "../../../core/agent-session.ts";
import type { ReadonlyFooterDataProvider } from "../../../core/footer-data-provider.ts";
import { theme } from "../theme/theme.ts";

export function formatTokens(count: number): string {
	if (count < 1000) return count.toString();
	if (count < 10000) return (count / 1000).toFixed(1) + "k";
	if (count < 1000000) return Math.round(count / 1000) + "k";
	if (count < 10000000) return (count / 1000000).toFixed(1) + "M";
	return Math.round(count / 1000000) + "M";
}

export function formatCwdForFooter(cwd: string, home: string | undefined): string {
	if (!home) return cwd;
	const resolvedCwd = resolve(cwd);
	const resolvedHome = resolve(home);
	const relativeToHome = relative(resolvedHome, resolvedCwd);
	const isInsideHome =
		relativeToHome === "" ||
		(relativeToHome !== ".." && !relativeToHome.startsWith(".." + sep) && !isAbsolute(relativeToHome));
	if (!isInsideHome) return cwd;
	return relativeToHome === "" ? "~" : "~" + sep + relativeToHome;
}

function sanitizeStatusText(text: string): string {
	return text.replace(/[\\r\\n\\t]/g, " ").replace(/ +/g, " ").trim();
}

const TIPS = [
	"shift+enter: newline",
	"ctrl+c: cancel",
	"/help: show commands",
	"@: mention files",
	"! to run a shell command",
	"/model: switch model",
];

function shortenCwd(cwd: string, home: string | undefined): string {
	const formatted = formatCwdForFooter(cwd, home);
	const segments = formatted.split(/[\\\\/]/).filter((segment) => segment.length > 0);
	if (segments.length <= 3) return formatted;
	return "…" + sep + segments.slice(-3).join(sep);
}

function formatContextStatus(usage: ReturnType<AgentSession["getContextUsage"]>): string {
	if (!usage || usage.contextWindow <= 0) return "context: ?";
	if (usage.percent === null) return "context: ?/" + formatTokens(usage.contextWindow);
	const percent = Math.round(usage.percent);
	if (usage.tokens !== null) {
		return "context: " + percent + "% (" + formatTokens(usage.tokens) + "/" + formatTokens(usage.contextWindow) + ")";
	}
	return "context: " + percent + "%";
}

interface FooterStats {
	session: AgentSession;
	sessionId: string;
	leafId: string | null;
	entryCount: number;
	limitsModel: unknown;
	contextUsage: ReturnType<AgentSession["getContextUsage"]>;
}

export class FooterComponent implements Component {
	private autoCompactEnabled = true;
	private session: AgentSession;
	private readonly footerData: ReadonlyFooterDataProvider;
	private sessionStats: FooterStats | undefined;

	constructor(session: AgentSession, footerData: ReadonlyFooterDataProvider) {
		this.session = session;
		this.footerData = footerData;
	}

	setSession(session: AgentSession): void {
		this.session = session;
	}

	setAutoCompactEnabled(enabled: boolean): void {
		this.autoCompactEnabled = enabled;
	}

	invalidate(): void {}

	dispose(): void {}

	private getContextUsage(): ReturnType<AgentSession["getContextUsage"]> {
		const manager = this.session.sessionManager;
		const sessionId = manager.getSessionId();
		const leafId = manager.getLeafId();
		const entryCount = manager.getEntryCount();
		const limitsModel = this.session.routedModel?.model ?? this.session.model;
		const cached = this.sessionStats;
		if (
			cached &&
			cached.session === this.session &&
			cached.sessionId === sessionId &&
			cached.leafId === leafId &&
			cached.entryCount === entryCount &&
			cached.limitsModel === limitsModel
		) {
			return cached.contextUsage;
		}
		const contextUsage = this.session.getContextUsage();
		this.sessionStats = { session: this.session, sessionId, leafId, entryCount, limitsModel, contextUsage };
		return contextUsage;
	}

	render(width: number): string[] {
		const safeWidth = Math.max(1, width);
		const state = this.session.state;
		const leftParts: string[] = [];
		if (state.model && state.model.provider !== "unknown" && state.model.id !== "unknown") {
			leftParts.push(theme.fg("text", state.model.provider + "/" + state.model.id));
		}
		const cwd = shortenCwd(this.session.sessionManager.getCwd(), process.env.HOME || process.env.USERPROFILE);
		leftParts.push(theme.fg("muted", cwd));
		const branch = this.footerData.getGitBranch();
		if (branch) {
			leftParts.push(theme.fg("muted", branch));
		}
		const statuses = this.footerData.getExtensionStatuses();
		for (const [, text] of Array.from(statuses.entries()).sort((a, b) => a[0].localeCompare(b[0]))) {
			const cleaned = sanitizeStatusText(text);
			if (cleaned) leftParts.push(theme.fg("dim", cleaned));
		}
		const left = leftParts.join("  ");
		const tip = TIPS[Math.floor(Date.now() / 10000) % TIPS.length] ?? "";
		const right = theme.fg("dim", tip);
		let line1: string;
		if (visibleWidth(left) + 2 + visibleWidth(right) <= safeWidth) {
			line1 = left + " ".repeat(safeWidth - visibleWidth(left) - visibleWidth(right)) + right;
		} else {
			line1 = truncateToWidth(left, safeWidth, "…");
		}
		const context = theme.fg("text", formatContextStatus(this.getContextUsage()));
		const contextWidth = visibleWidth(context);
		const shortcut = theme.fg(
			"muted",
			this.autoCompactEnabled ? "ctrl+o expand · /help commands" : "/help commands",
		);
		const shortcutWidth = visibleWidth(shortcut);
		const line2 =
			shortcutWidth + 1 + contextWidth <= safeWidth
				? shortcut + " ".repeat(safeWidth - shortcutWidth - contextWidth) + context
				: " ".repeat(Math.max(0, safeWidth - contextWidth)) + context;
		return [truncateToWidth(line1, safeWidth, "…"), truncateToWidth(line2, safeWidth, "…")];
	}
}
`;

const interactivePatches = [
    ['packages/coding-agent/src/modes/interactive/theme/theme-controller.ts', [
        [
            '\t\treturn resolveThemeSetting(this.getThemeSetting(), getTerminalTheme()) ?? SYSTEM_THEME_NAME;',
            '\t\treturn resolveThemeSetting(this.getThemeSetting(), getTerminalTheme()) ?? (getTerminalTheme() === "light" ? "light" : "dark");',
        ],
        [
            '\t\tthis.setAutoSync(parseAutoThemeSetting(themeSetting) !== undefined || themeName === SYSTEM_THEME_NAME);',
            '\t\tthis.setAutoSync(themeSetting === undefined || parseAutoThemeSetting(themeSetting) !== undefined || themeName === SYSTEM_THEME_NAME);',
        ],
    ]],
    ['packages/coding-agent/src/modes/interactive/interactive-mode.ts', [
        [
            'import { UserMessageComponent } from "./components/user-message.ts";',
            'import { UserMessageComponent } from "./components/user-message.ts";\nimport { EmbitWelcomeComponent } from "./components/embit-welcome.ts";',
        ],
        [
            '\t\tthis.keybindings = KeybindingsManager.create();\n\t\tsetKeybindings(this.keybindings);\n\t\tconst editorPaddingX = this.settingsManager.getEditorPaddingX();',
            '\t\tthis.keybindings = KeybindingsManager.create();\n\t\tsetKeybindings(this.keybindings);\n\t\tconst editorPaddingX = 4;',
        ],
        [
            '\t\tconst editorPaddingX = this.settingsManager.getEditorPaddingX();\n\t\tconst autocompleteMaxVisible = this.settingsManager.getAutocompleteMaxVisible();\n\t\tthis.defaultEditor.setPaddingX(editorPaddingX);',
            '\t\tconst editorPaddingX = 4;\n\t\tconst autocompleteMaxVisible = this.settingsManager.getAutocompleteMaxVisible();\n\t\tthis.defaultEditor.setPaddingX(editorPaddingX);',
        ],
        [
            '\t\t\tif (showLogo) header.onLogoClick = (column, row) => playPiLogo3d(this.renderer, column, row);\n\t\t\tthis.builtInHeader = header;\n\n\t\t\t// Setup UI layout\n\t\t\tthis.headerContainer.addChild(new Spacer(1));\n\t\t\tthis.headerContainer.addChild(this.builtInHeader);\n\t\t\tthis.headerContainer.addChild(new Spacer(1));',
            '\t\t\tthis.builtInHeader = new EmbitWelcomeComponent({\n\t\t\t\tversion: this.version,\n\t\t\t\tcwd: this.sessionManager.getCwd(),\n\t\t\t\tsessionId: this.sessionManager.getSessionId(),\n\t\t\t\tmodel: this.session.model && !isUnknownModel(this.session.model) ? this.session.model.provider + "/" + this.session.model.id : undefined,\n\t\t\t});\n\n\t\t\t// Setup UI layout\n\t\t\tthis.headerContainer.addChild(this.builtInHeader);',
        ],
    ]],
    ['packages/coding-agent/src/modes/interactive/components/custom-editor.ts', [
        [
            'import { Editor, type EditorOptions, type EditorTheme, type TUI, visibleWidth } from "@earendil-works/pi-tui";',
            'import { Editor, type EditorOptions, type EditorTheme, type TUI, truncateToWidth, visibleWidth } from "@earendil-works/pi-tui";',
        ],
        [
            '\thandleInput(data: string): void {\n\t\t// Check extension-registered shortcuts first',
            '\tprivate renderNarrow(width: number): string[] {\n\t\tconst plain = this.getText().replace(/\\r?\\n/g, " ").replace(/\\t/g, "   ");\n\t\tconst safeWidth = Math.max(1, width);\n\t\tif (safeWidth < 4) {\n\t\t\treturn [truncateToWidth("> " + plain, safeWidth, "…")];\n\t\t}\n\t\tconst inner = safeWidth - 2;\n\t\tconst body = truncateToWidth("> " + plain, inner, "…");\n\t\tconst pad = " ".repeat(Math.max(0, inner - visibleWidth(body)));\n\t\tconst side = this.borderColor("│");\n\t\treturn [\n\t\t\tthis.borderColor("╭" + "─".repeat(inner) + "╮"),\n\t\t\tside + body + pad + side,\n\t\t\tthis.borderColor("╰" + "─".repeat(inner) + "╯"),\n\t\t];\n\t}\n\n\toverride render(width: number): string[] {\n\t\tif (width < 8) {\n\t\t\treturn this.renderNarrow(width);\n\t\t}\n\t\tconst lines = super.render(width - 2);\n\t\tif (lines.length < 2) {\n\t\t\treturn lines;\n\t\t}\n\t\tconst side = this.borderColor("│");\n\t\tlet seenTop = false;\n\t\tlet contentSeen = false;\n\t\treturn lines.map((line) => {\n\t\t\tconst plain = line.replace(/\\u001b\\[[0-9;]*m/g, "");\n\t\t\tif (plain.length > 0 && plain[0] === "─") {\n\t\t\t\tconst left = seenTop ? "╰" : "╭";\n\t\t\t\tconst right = seenTop ? "╯" : "╮";\n\t\t\t\tseenTop = true;\n\t\t\t\treturn this.borderColor(left + plain + right);\n\t\t\t}\n\t\t\tif (seenTop && !contentSeen) {\n\t\t\t\tcontentSeen = true;\n\t\t\t\tif (plain.startsWith("    ")) {\n\t\t\t\t\treturn side + "  " + this.borderColor(">") + " " + line.slice(4) + side;\n\t\t\t\t}\n\t\t\t}\n\t\t\tif (seenTop) {\n\t\t\t\treturn side + line + side;\n\t\t\t}\n\t\t\treturn line;\n\t\t}).map((line) => truncateToWidth(line, width, ""));\n\t}\n\n\thandleInput(data: string): void {\n\t\t// Check extension-registered shortcuts first',
        ],
    ]],
    ['packages/coding-agent/src/modes/interactive/components/assistant-message.ts', [
        [
            'import {\n\ttype Component,\n\tContainer,\n\tMarkdown,\n\ttype MarkdownTheme,\n\tMouseRegion,\n\tSpacer,\n\tText,\n} from "@earendil-works/pi-tui";',
            'import {\n\ttype Component,\n\tContainer,\n\tMarkdown,\n\ttype MarkdownTheme,\n\tMouseRegion,\n\tSpacer,\n\tText,\n\ttruncateToWidth,\n} from "@earendil-works/pi-tui";',
        ],
        [
            '\toverride render(width: number): readonly string[] {\n\t\tconst lines = super.render(width);\n\t\tif (this.hasToolCalls || lines.length === 0) {\n\t\t\treturn lines;\n\t\t}\n\n\t\t// Container output is shared across frames; copy it once per change instead of mutating it.\n\t\tif (this.zoneLines?.source !== lines) {\n\t\t\tconst zoned = [...lines];\n\t\t\tzoned[0] = OSC133_ZONE_START + zoned[0];\n\t\t\tzoned[zoned.length - 1] = OSC133_ZONE_END + OSC133_ZONE_FINAL + zoned[zoned.length - 1];\n\t\t\tthis.zoneLines = { source: lines, lines: zoned };\n\t\t}\n\t\treturn this.zoneLines.lines;\n\t}',
            '\toverride render(width: number): readonly string[] {\n\t\tconst contentWidth = Math.max(1, width - 2);\n\t\tconst lines = super.render(contentWidth);\n\t\tif (lines.length === 0) {\n\t\t\treturn lines;\n\t\t}\n\t\tconst bullet = this.hasToolCalls ? "  " : theme.fg("text", "● ");\n\t\tconst prefixed = lines.map((line, index) =>\n\t\t\ttruncateToWidth((index === 0 ? bullet : "  ") + line, Math.max(1, width), "…"),\n\t\t);\n\t\tif (this.hasToolCalls) {\n\t\t\treturn prefixed;\n\t\t}\n\t\tif (this.zoneLines?.source !== lines) {\n\t\t\tconst zoned = [...prefixed];\n\t\t\tzoned[0] = OSC133_ZONE_START + zoned[0];\n\t\t\tzoned[zoned.length - 1] = OSC133_ZONE_END + OSC133_ZONE_FINAL + zoned[zoned.length - 1];\n\t\t\tthis.zoneLines = { source: lines, lines: zoned };\n\t\t}\n\t\treturn this.zoneLines.lines;\n\t}',
        ],
    ]],
];

const rewrites = new Map([
    ['packages/coding-agent/src/modes/interactive/theme/dark.json', JSON.stringify(kimiDarkTheme, null, 2) + '\n'],
    ['packages/coding-agent/src/modes/interactive/theme/light.json', JSON.stringify(kimiLightTheme, null, 2) + '\n'],
    ['packages/coding-agent/src/modes/interactive/components/user-message.ts', embitUserMessageSource],
    ['packages/coding-agent/src/modes/interactive/components/footer.ts', embitFooterSource],
]);

const additions = new Map([
    ['packages/coding-agent/src/modes/interactive/components/embit-welcome.ts', embitWelcomeSource],
]);

function readStaged(piRoot, path, description) {
    const file = join(piRoot, path);
    if (!lstatSync(file, { throwIfNoEntry: false })?.isFile()) {
        throw new Error('Missing Pi staging file: ' + description + ': ' + path);
    }
    return readFileSync(file, 'utf8');
}

// preparePiModelData verifies the original source tree and returns a fresh physical copy.
// All Embit adapters (raw stdin, Kimi-style TUI) only touch the staged copy and record
// exact input/output digests; the verified upstream source tree is never modified.
export async function preparePiRuntime(root, lockPath, destination) {
    const generated = await preparePiModelData(root, lockPath, destination);
    const recorded = new Map();
    const record = (path, inputSha256, outputSha256) => {
        if (recorded.has(path)) throw new Error('Duplicate Pi runtime adapter path: ' + path);
        recorded.set(path, { path, inputSha256, outputSha256 });
    };
    for (const [groupPath, patches] of [...rawStdinPatches, ...interactivePatches]) {
        if (recorded.has(groupPath)) throw new Error('Duplicate Pi runtime patch group: ' + groupPath);
        const original = readStaged(generated.piRoot, groupPath, 'patch source');
        let content = original;
        for (const [before, after] of patches) {
            const index = content.indexOf(before);
            if (index < 0 || content.indexOf(before, index + before.length) !== -1) {
                throw new Error('Pinned Pi adapter anchor no longer matches once: ' + groupPath);
            }
            content = content.replace(before, after);
        }
        writeFileSync(join(generated.piRoot, groupPath), content);
        record(groupPath, digest(original), digest(content));
    }
    for (const [path, content] of rewrites) {
        const original = readStaged(generated.piRoot, path, 'rewrite source');
        writeFileSync(join(generated.piRoot, path), content);
        record(path, digest(original), digest(content));
    }
    for (const [path, content] of additions) {
        const target = join(generated.piRoot, path);
        if (lstatSync(target, { throwIfNoEntry: false })) {
            throw new Error('Pi runtime adapter addition already exists: ' + path);
        }
        mkdirSync(dirname(target), { recursive: true });
        writeFileSync(target, content, { flag: 'wx' });
        record(path, null, digest(content));
    }
    const runtimeAdapter = {
        id: 'raw-stdin-v1+kimi-tui-v1',
        sha256: digest(readFileSync(fileURLToPath(import.meta.url))),
        files: [...recorded.values()],
    };
    writeFileSync(join(generated.piRoot, 'pi-runtime-patches.json'), JSON.stringify({
        schemaVersion: 1, commit: generated.commit, catalogLockSha256: generated.catalogLockSha256, runtimeAdapter,
    }, null, 2) + '\n', { flag: 'wx' });
    return { ...generated, runtimeAdapter };
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
    try {
        const { values } = parseArgs({ options: {
            'input-manifest': { type: 'string' }, 'output-directory': { type: 'string' },
        } });
        if (!values['input-manifest'] || !values['output-directory']) {
            throw new Error('Usage: node scripts/prepare-pi-runtime.mjs --input-manifest <lock.json> --output-directory <new staging path>');
        }
        const result = await preparePiRuntime(repository, resolve(values['input-manifest']), resolve(values['output-directory']));
        console.log(JSON.stringify(result));
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
