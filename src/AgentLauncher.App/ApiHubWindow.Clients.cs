using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private readonly ListView clientProfiles = Table("Claude Code 配置列表", ("名称", "Name", 140), ("来源", "Source", 180), ("模型", "Model", 150), ("认证", "AuthMode", 70));
    private readonly ListView codexProfiles = Table("Codex 配置列表", ("名称", "Name", 140), ("Profile", "ProfileName", 130), ("模型", "Model", 150), ("密钥变量", "EnvVar", 130));
    private readonly ListView mcpServers = Table("MCP 工具列表", ("名称", "Name", 130), ("传输", "Transport", 65), ("命令 / 地址", "Target", 250), ("启用", "Enabled", 50), ("Claude", "SyncClaude", 65), ("Codex", "SyncCodex", 65), ("Pi", "SyncPi", 55));
    private readonly ListView promptTemplates = Table("Prompts 模板列表", ("名称", "Name", 180), ("同步 Claude", "SyncClaude", 90), ("同步 Codex", "SyncCodex", 90), ("启用", "Enabled", 60), ("内容摘要", "PreviewText", 380));
    private readonly ListView multiClientProfiles = Table("多客户端配置列表", ("名称", "Name", 140), ("客户端", "ClientLabel", 110), ("模型", "Model", 150), ("来源", "Source", 170));
    private readonly ListView skillItems = Table("Skills 列表", ("名称", "Name", 180), ("客户端", "Client", 85), ("SKILL.md", "HasSkillMarkdown", 80), ("大小", "SizeText", 90), ("目录路径", "DirectoryPath", 360));
    private readonly ListView pluginItems = Table("插件与扩展列表", ("客户端", "Client", 80), ("类型", "Kind", 95), ("名称", "Name", 220), ("版本 / 来源", "VersionOrSource", 130), ("启用", "Enabled", 60), ("路径", "Location", 300));
    private readonly ListView ompRoleItems = Table("OMP ModelRoles 列表", ("角色 (Role)", "Role", 180), ("目标模型 (Provider/Model)", "TargetModel", 460));
    private readonly ListView sessionItems = Table("会话索引列表", ("客户端", "Client", 90), ("会话 ID", "SessionId", 230), ("项目 / 目录", "ProjectOrTitle", 250), ("更新时间", "UpdatedAtText", 150), ("大小", "SizeText", 90));
    private readonly TextBlock clientTarget = Text("", 12);
    private readonly TextBlock clientStatus = Text("点击「预览应用」查看修改内容，确认后才会写入客户端配置。", 13);
    private readonly TextBlock codexTarget = Text("", 12);
    private readonly WorkspaceShell clientSections = new(compact: true);
    private readonly TextBlock codexStatus = Text("Codex profile 会保存为独立 TOML 文件，不读取或修改默认配置与登录状态。", 13);
    private readonly TextBlock mcpTarget = Text("", 12);
    private readonly TextBlock mcpStatus = Text("配置 MCP 工具后，可分别预览同步到 Claude Code (.claude.json)、Codex (config.toml) 或 Pi (~/.pi/agent/mcp.json)。", 13);
    private readonly TextBlock promptTarget = Text("", 12);
    private readonly TextBlock promptStatus = Text("统一管理全局提示词模板，通过标记区块安全同步到 CLAUDE.md / AGENTS.md，并支持写入 OMP/Pi 提示词目录。", 13);
    private readonly TextBlock multiClientTarget = Text("", 12);
    private readonly TextBlock multiClientStatus = Text("统一管理 Gemini CLI、OpenCode 与通用 CLI（Pi/Kimi 等）配置；支持安全预览写入与还原。", 13);
    private readonly TextBlock skillStatus = Text("扫描 Claude、Codex、OMP (~/.omp/agent/skills) 与 Pi (~/.pi/agent/skills) 的技能目录，支持跨 Agent 安全复制与新建。", 13);
    private readonly TextBlock pluginStatus = Text("统一管理 Claude 插件、OMP 插件/扩展/Hooks 与 Pi 扩展包（settings.json packages / extensions）。", 13);
    private readonly TextBlock ompPiStatus = Text("针对 Oh My Pi (OMP) 与 Pi Coding Agent 的专项管理：支持查看/修改 OMP modelRoles 与快速定位配置目录。", 13);
    private readonly TextBlock sessionStatus = Text("仅读取 .jsonl 文件元数据（文件名、目录、更新时间与大小），绝不读取或展示对话正文与密钥。", 13);
    private string codexHomeDirectory = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome
        ? codexHome : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    private ApiHubCodexSettings? codexSettings;
    private string? codexSettingsHome;
    private string clientTargetDirectory = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
        ? configured : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    private UIElement ClientsPage()
    {
        AttachClientDetailSelection();
        clientSections.SetResourceReference(BackgroundProperty, "Page");
        clientSections.SetResourceReference(ForegroundProperty, "Ink");
        clientSections.AddPage("Claude Code", "客户端", "", ClaudeClientsPage);
        clientSections.AddPage("Codex", "客户端", "", CodexClientsPage);
        clientSections.AddPage("OMP / Pi 专项", "客户端", "", OmpPiClientsPage);
        clientSections.AddPage("多客户端 (Gemini/OpenCode)", "客户端", "", MultiClientPage);
        clientSections.AddPage("MCP 工具", "配置生态", "", McpClientsPage);
        clientSections.AddPage("Prompts", "配置生态", "", PromptsPage);
        clientSections.AddPage("Skills", "配置生态", "", SkillsPage);
        clientSections.AddPage("插件与扩展", "配置生态", "", PluginsPage);
        clientSections.AddPage("会话索引", "配置生态", "", SessionsIndexPage);
        clientSections.SelectedIndex = 0;
        return clientSections;
    }

    private UIElement ClaudeClientsPage() => ClientWorkspace(clientProfiles, claudeDetails, clientStatus,
        [("添加配置", () => { CreateClientProfileForm(null).ShowDialog(); return Task.CompletedTask; }),
         ("预览应用", async () => { var form = await CreateClientApplyFormAsync(); form.ShowDialog(); }),
         ("绑定到启动项目", BindClaudeClientAsync),
         ("检查应用状态", InspectClientConfigurationAsync)],
        [("编辑配置", () => { CreateClientProfileForm(SelectedClientProfile()).ShowDialog(); return Task.CompletedTask; }),
         ("恢复原配置", RestoreClientConfigurationAsync),
         ("选择配置目录", EditClientTargetAsync),
         ("权限与 Hooks 预设", ApplyClaudePolicyPresetAsync),
         ("删除配置", RemoveClientProfileAsync)]);

    private UIElement CodexClientsPage() => ClientWorkspace(codexProfiles, codexDetails, codexStatus,
        [("添加 Codex 配置", () => { CreateSavedCodexProfileForm(null).ShowDialog(); return Task.CompletedTask; }),
         ("预览应用 Codex", async () => { var form = await CreateSavedCodexApplyFormAsync(); form.ShowDialog(); }),
         ("绑定到启动项目", BindCodexClientAsync),
         ("检查 Codex profile", InspectCodexProfileAsync)],
        [("编辑 Codex 配置", () => { CreateSavedCodexProfileForm(SelectedCodexProfile()).ShowDialog(); return Task.CompletedTask; }),
         ("恢复 Codex profile", RestoreCodexProfileAsync),
         ("设置 CODEX_HOME", EditCodexHomeAsync),
         ("删除 Codex 配置", RemoveSavedCodexProfileAsync)]);

    private UIElement McpClientsPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("统一管理 stdio / http / sse MCP 工具，安全同步到 Claude Code (.claude.json) 与 Codex (config.toml)，保留原配置其余字段与加密备份。"));
        stack.Children.Add(Actions(
            ("添加 MCP", () => { CreateMcpServerForm(null).ShowDialog(); return Task.CompletedTask; }),
            ("编辑 MCP", () => { CreateMcpServerForm(SelectedMcpServer()).ShowDialog(); return Task.CompletedTask; }),
            ("删除 MCP", RemoveMcpServerAsync),
            ("预览同步 Claude", async () => { var form = await CreateMcpPreviewFormAsync(claude: true); form.ShowDialog(); }),
            ("预览同步 Codex", async () => { var form = await CreateMcpPreviewFormAsync(claude: false); form.ShowDialog(); }),
            ("从 Pi 导入 MCP", ImportMcpFromPiAsync),
            ("同步到 Pi (mcp.json)", SyncMcpToPiAsync),
            ("检查状态", InspectMcpStatusAsync),
            ("恢复原配置", RestoreMcpAsync)));
        mcpTarget.Margin = new(0, 2, 0, 4);
        mcpStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(mcpTarget);
        stack.Children.Add(mcpStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(mcpServers, section: false, margin: new(0)));
        return page;
    }

    private UIElement PromptsPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("管理全局 Prompts 模板，支持预览同步到 Claude Code (CLAUDE.md) 与 Codex (AGENTS.md)，保留原有 Markdown 与加密备份。"));
        stack.Children.Add(Actions(
            ("添加模板", () => { CreatePromptTemplateForm(null).ShowDialog(); return Task.CompletedTask; }),
            ("编辑模板", () => { CreatePromptTemplateForm(SelectedPromptTemplate()).ShowDialog(); return Task.CompletedTask; }),
            ("删除模板", RemovePromptTemplateAsync),
            ("预览同步 Claude (CLAUDE.md)", async () => { var form = await CreatePromptPreviewFormAsync("claude"); form.ShowDialog(); }),
            ("预览同步 Codex (AGENTS.md)", async () => { var form = await CreatePromptPreviewFormAsync("codex"); form.ShowDialog(); }),
            ("导出到 OMP/Pi Prompts", ExportPromptToAgentDirAsync),
            ("扫描 Agent 提示词文件", ScanAgentPromptFilesAsync),
            ("检查状态", InspectPromptStatusAsync),
            ("恢复原文件", RestorePromptsAsync)));
        promptTarget.Margin = new(0, 2, 0, 4);
        promptStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(promptTarget);
        stack.Children.Add(promptStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(promptTemplates, section: false, margin: new(0)));
        return page;
    }

    private UIElement SkillsPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("扫描 Claude、Codex、OMP (~/.omp/agent/skills) 与 Pi (~/.pi/agent/skills) 技能目录（自动跳过符号链接/重解析点），支持跨 Agent 复制与新建技能模板。"));
        stack.Children.Add(Actions(
            ("刷新全部技能", RefreshSkillsAsync),
            ("新建 SKILL.md 模板", CreateNewSkillTemplateAsync),
            ("复制到 Claude", () => CopySelectedSkillAsync("claude")),
            ("复制到 Codex", () => CopySelectedSkillAsync("codex")),
            ("复制到 OMP", () => CopySelectedSkillAsync("omp")),
            ("复制到 Pi", () => CopySelectedSkillAsync("pi"))));
        skillStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(skillStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(skillItems, section: false, margin: new(0)));
        return page;
    }

    private UIElement SessionsIndexPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("仅读取文件元数据，绝不读取或展示对话正文与密钥。索引目录：<claudeDir>/projects 与 <codexHome>/sessions。"));
        stack.Children.Add(Actions(
            ("刷新索引", RefreshSessionsAsync)));
        sessionStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(sessionStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(sessionItems, section: false, margin: new(0)));
        return page;
    }

    // Prompts CRUD & Sync
    private HubPromptTemplate SelectedPromptTemplate()
    {
        if (promptTemplates.SelectedItem is not PromptRow row) throw new InvalidOperationException("请先选择一个提示词模板。");
        return session.State.Prompts.Single(item => item.Id == row.Id);
    }

    internal FormWindow CreatePromptTemplateForm(HubPromptTemplate? template)
    {
        var form = new FormWindow(this, template is null ? "添加提示词模板" : "编辑提示词模板",
            [("name", "模板名称", template?.Name ?? "", false),
             ("content", "Markdown 内容", template?.Content ?? "", true),
             ("enabled", "启用此模板", (template?.Enabled ?? true).ToString().ToLowerInvariant(), false),
             ("syncClaude", "同步到 Claude (CLAUDE.md)", (template?.SyncClaude ?? true).ToString().ToLowerInvariant(), false),
             ("syncCodex", "同步到 Codex (AGENTS.md)", (template?.SyncCodex ?? true).ToString().ToLowerInvariant(), false)],
            "提示词模板内容将通过独立标记区块写入目标文件，不会覆盖你在文件其它位置的手写内容。",
            bools: ["enabled", "syncClaude", "syncCodex"],
            applyLabel: "保存模板");
        form.ApplyAsync = async draft =>
        {
            var next = template?.Copy() ?? new HubPromptTemplate();
            next.Name = draft.ReadValue("name").Trim();
            next.Content = draft.ReadValue("content").Trim();
            next.Enabled = draft.ReadValue("enabled") == "true";
            next.SyncClaude = draft.ReadValue("syncClaude") == "true";
            next.SyncCodex = draft.ReadValue("syncCodex") == "true";
            next.Validate();
            await session.SaveAsync(state =>
            {
                var index = state.Prompts.FindIndex(item => item.Id == next.Id);
                if (index < 0) state.Prompts.Add(next); else state.Prompts[index] = next;
            });
            RenderClientProfiles(promptId: next.Id);
            promptStatus.Text = $"提示词模板「{next.Name}」已保存。";
            return true;
        };
        return form;
    }

    private async Task RemovePromptTemplateAsync()
    {
        var selected = SelectedPromptTemplate();
        if (MessageBox.Show(this, $"删除提示词模板「{selected.Name}」？已同步的客户端文件需重新同步才会更新。", "删除模板", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state => state.Prompts.RemoveAll(item => item.Id == selected.Id));
        RenderClientProfiles();
    }

    internal async Task<FormWindow> CreatePromptPreviewFormAsync(string targetClient)
    {
        var templates = session.State.Prompts.Select(p => p.Copy()).ToArray();
        var manager = session.EcosystemManager(clientTargetDirectory, codexHomeDirectory);
        var preview = await Task.Run(() => manager.PreviewPromptApply(targetClient, templates));
        var form = new FormWindow(this, targetClient == "claude" ? "确认同步到 CLAUDE.md" : "确认同步到 AGENTS.md", [],
            $"目标文件：{preview.ConfigPath}\n\n{preview.Summary}\n\n首次接管时将加密备份原文件，外部修改目标文件后将拒绝覆盖。",
            applyLabel: "确认同步");
        form.ApplyAsync = async _ =>
        {
            await Task.Run(() => manager.ApplyPrompt(preview));
            promptStatus.Text = $"已同步提示词到 {preview.ConfigPath}。";
            return true;
        };
        form.Closed += (_, _) => preview.Dispose();
        return form;
    }

    private async Task InspectPromptStatusAsync()
    {
        var manager = session.EcosystemManager(clientTargetDirectory, codexHomeDirectory);
        var claudeState = await Task.Run(() => manager.InspectPrompt("claude"));
        var codexState = await Task.Run(() => manager.InspectPrompt("codex"));
        promptStatus.Text = $"Claude：{claudeState.Message}\nCodex：{codexState.Message}";
    }

    private async Task RestorePromptsAsync()
    {
        var manager = session.EcosystemManager(clientTargetDirectory, codexHomeDirectory);
        var claudeState = await Task.Run(() => manager.InspectPrompt("claude"));
        var codexState = await Task.Run(() => manager.InspectPrompt("codex"));
        if (!claudeState.CanRestore && !codexState.CanRestore)
            throw new InvalidOperationException("Claude 与 Codex 均无可恢复的提示词备份。");

        var targets = new List<string>();
        if (claudeState.CanRestore) targets.Add($"Claude ({Path.Combine(clientTargetDirectory, "CLAUDE.md")})");
        if (codexState.CanRestore) targets.Add($"Codex ({Path.Combine(codexHomeDirectory, "AGENTS.md")})");
        if (MessageBox.Show(this, $"恢复以下提示词文件到第一次接管前的原始内容？\n{string.Join("\n", targets)}", "恢复原文件", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        if (claudeState.CanRestore) await Task.Run(() => manager.RestorePrompt("claude"));
        if (codexState.CanRestore) await Task.Run(() => manager.RestorePrompt("codex"));
        promptStatus.Text = "已恢复可恢复的提示词原文件。";
    }

    private Task ExportPromptToAgentDirAsync()
    {
        var selected = SelectedPromptTemplate();
        var form = new FormWindow(this, "导出提示词到 OMP / Pi / Claude Commands",
            [("target", "目标 Agent", "omp", false),
             ("filename", "文件名（.md）", selected.Name.Replace(' ', '-').ToLowerInvariant() + ".md", false)],
            "将把当前选中的提示词模板写入对应 Agent 的 prompts / commands 目录。",
            choices: new()
            {
                ["target"] = [("omp", "OMP (~/.omp/agent/prompts)"), ("pi", "Pi (~/.pi/agent/prompts)"), ("claude", "Claude (~/.claude/commands)")]
            },
            applyLabel: "确认导出");
        form.ApplyAsync = async draft =>
        {
            var client = draft.ReadValue("target");
            var fileName = draft.ReadValue("filename");
            await Task.Run(() => AgentEcosystemExtendedService.SavePromptFile(client, fileName, selected.Content, clientTargetDirectory));
            promptStatus.Text = $"已导出提示词「{selected.Name}」到 {client.ToUpperInvariant()} 目录。";
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task ScanAgentPromptFilesAsync()
    {
        var items = await Task.Run(() => AgentEcosystemExtendedService.ListPromptFiles(clientTargetDirectory));
        if (items.Count == 0)
        {
            promptStatus.Text = "未在 ~/.omp/agent/prompts、~/.pi/agent/prompts 或 ~/.claude/commands 中发现 .md 文件。";
            return;
        }
        var summary = string.Join("\n", items.Take(15).Select(i => $"[{i.Client}] {i.Name} ({FormatBytes(i.SizeBytes)}) — {i.Preview}"));
        promptStatus.Text = $"共扫描到 {items.Count} 个 Agent 提示词文件（显示前 15 条）：\n{summary}";
    }

    // Skills
    private async Task RefreshSkillsAsync()
    {
        var skills = await Task.Run(() => AgentEcosystemExtendedService.ListAllSkills(clientTargetDirectory, codexHomeDirectory));
        var rows = skills.Select(s => new SkillRow(
            s.Name,
            s.Client switch { "claude" => "Claude", "codex" => "Codex", "omp" => "OMP", "pi" => "Pi", _ => s.Client },
            s.HasSkillMarkdown,
            FormatBytes(s.SizeBytes),
            s.DirectoryPath)).ToArray();
        skillItems.ItemsSource = rows;
        skillStatus.Text = $"已扫描到 {rows.Length} 个技能目录（覆盖 Claude / Codex / OMP / Pi）。";
    }

    private Task CreateNewSkillTemplateAsync()
    {
        var form = new FormWindow(this, "新建 SKILL.md 技能模板",
            [("client", "目标 Agent", "omp", false),
             ("name", "技能目录名（英文/数字/-）", "", false),
             ("desc", "技能描述", "", true)],
            "将在所选 Agent 的 skills 目录下创建包含标准 YAML Frontmatter 的 SKILL.md 模板。",
            choices: new()
            {
                ["client"] = [("omp", "OMP (~/.omp/agent/skills)"), ("pi", "Pi (~/.pi/agent/skills)"), ("claude", "Claude (~/.claude/skills)"), ("codex", "Codex (~/.codex/skills)")]
            },
            applyLabel: "创建技能");
        form.ApplyAsync = async draft =>
        {
            var targetClient = draft.ReadValue("client");
            var root = ResolveSkillsRoot(targetClient);
            var created = await Task.Run(() => ApiHubEcosystemManager.CreateSkillTemplate(root, draft.ReadValue("name"), draft.ReadValue("desc")));
            await RefreshSkillsAsync();
            skillStatus.Text = $"已创建技能「{created.Name}」到 {created.DirectoryPath}。";
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private string ResolveSkillsRoot(string targetClient) => targetClient switch
    {
        "codex" => Path.Combine(codexHomeDirectory, "skills"),
        "omp" => Path.Combine(AgentEcosystemExtendedService.OmpAgentDir(), "skills"),
        "pi" => Path.Combine(AgentEcosystemExtendedService.PiAgentDir(), "skills"),
        _ => Path.Combine(clientTargetDirectory, "skills")
    };

    private async Task CopySelectedSkillAsync(string targetClient)
    {
        if (skillItems.SelectedItem is not SkillRow row)
            throw new InvalidOperationException("请先选择一个技能。");
        var targetRoot = ResolveSkillsRoot(targetClient);
        var copied = await Task.Run(() => ApiHubEcosystemManager.CopySkill(row.DirectoryPath, targetRoot, overwrite: false));
        await RefreshSkillsAsync();
        skillStatus.Text = $"已将技能「{copied.Name}」复制到 {targetRoot}。";
    }

    // Plugins & Extensions
    private UIElement PluginsPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("统一管理 Claude 插件 (~/.claude/plugins)、OMP 插件/扩展/Hooks (~/.omp) 与 Pi 扩展包 (~/.pi/agent/settings.json packages)。"));
        stack.Children.Add(Actions(
            ("刷新插件列表", RefreshPluginsAsync),
            ("启用 / 禁用本地扩展", ToggleSelectedExtensionAsync),
            ("添加 Pi 插件包", AddPiPackageAsync),
            ("移除 Pi 插件包", RemoveSelectedPiPackageAsync),
            ("打开所在目录", OpenSelectedPluginFolderAsync)));
        pluginStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(pluginStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(pluginItems, section: false, margin: new(0)));
        return page;
    }

    private async Task RefreshPluginsAsync()
    {
        var list = await Task.Run(() => AgentEcosystemExtendedService.ListPluginsAndExtensions(clientTargetDirectory));
        var rows = list.Select(p => new PluginRow(p.Client.ToUpperInvariant(), p.Kind, p.Name, p.VersionOrSource, p.Enabled, p.Location)).ToArray();
        pluginItems.ItemsSource = rows;
        pluginStatus.Text = $"已扫描到 {rows.Length} 个插件/扩展（Claude：{rows.Count(r => r.Client == "CLAUDE")} · OMP：{rows.Count(r => r.Client == "OMP")} · Pi：{rows.Count(r => r.Client == "PI")}）。";
    }

    private async Task ToggleSelectedExtensionAsync()
    {
        if (pluginItems.SelectedItem is not PluginRow row)
            throw new InvalidOperationException("请先选择一个本地扩展 (.js/.ts)。");
        if (row.Kind is not ("extension" or "hook"))
            throw new InvalidOperationException("仅本地扩展/Hook (.js/.ts) 支持直接启用/禁用切换；Pi 包请使用「添加/移除 Pi 插件包」。");
        var updated = await Task.Run(() => AgentEcosystemExtendedService.ToggleLocalExtension(row.Location));
        await RefreshPluginsAsync();
        pluginStatus.Text = $"已{(updated.Enabled ? "启用" : "禁用")}扩展：{updated.Name}";
    }

    private Task AddPiPackageAsync()
    {
        var form = new FormWindow(this, "添加 Pi 插件包",
            [("spec", "npm / git 包标识", "npm:", false)],
            "将写入 ~/.pi/agent/settings.json 的 packages 数组（例如 npm:pi-web-access 或 git:github.com/user/repo）。",
            applyLabel: "添加");
        form.ApplyAsync = async draft =>
        {
            var settingsPath = Path.Combine(AgentEcosystemExtendedService.PiAgentDir(), "settings.json");
            await Task.Run(() => AgentEcosystemExtendedService.UpsertPiPackage(settingsPath, draft.ReadValue("spec"), remove: false));
            await RefreshPluginsAsync();
            pluginStatus.Text = $"已添加 Pi 插件包：{draft.ReadValue("spec").Trim()}";
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task RemoveSelectedPiPackageAsync()
    {
        if (pluginItems.SelectedItem is not PluginRow row || row.Client != "PI" || row.Kind != "package")
            throw new InvalidOperationException("请先在列表中选择一个 Pi package（类型为 package）。");
        if (MessageBox.Show(this, $"从 ~/.pi/agent/settings.json 移除「{row.Name}」？", "移除 Pi 插件包", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var settingsPath = Path.Combine(AgentEcosystemExtendedService.PiAgentDir(), "settings.json");
        await Task.Run(() => AgentEcosystemExtendedService.UpsertPiPackage(settingsPath, row.Name, remove: true));
        await RefreshPluginsAsync();
        pluginStatus.Text = $"已移除 Pi 插件包：{row.Name}";
    }

    private Task OpenSelectedPluginFolderAsync()
    {
        if (pluginItems.SelectedItem is not PluginRow row)
            throw new InvalidOperationException("请先选择一个插件或扩展。");
        var dir = Directory.Exists(row.Location) ? row.Location : Path.GetDirectoryName(row.Location);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    // OMP / Pi 专项页
    private UIElement OmpPiClientsPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("专为 Oh My Pi (OMP) 与 Pi Coding Agent 优化：可视化管理 OMP config.yml modelRoles、查看关键目录状态并快捷跳转。"));
        stack.Children.Add(Actions(
            ("刷新 OMP 角色", RefreshOmpRolesAsync),
            ("修改 OMP 角色模型", EditOmpRoleAsync),
            ("打开 ~/.omp/agent", () => { OpenDirectoryIfExists(AgentEcosystemExtendedService.OmpAgentDir()); return Task.CompletedTask; }),
            ("打开 ~/.pi/agent", () => { OpenDirectoryIfExists(AgentEcosystemExtendedService.PiAgentDir()); return Task.CompletedTask; })));
        ompPiStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(ompPiStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(ompRoleItems, section: false, margin: new(0)));
        return page;
    }

    private async Task RefreshOmpRolesAsync()
    {
        var roles = await Task.Run(() => AgentEcosystemExtendedService.ReadOmpModelRoles());
        ompRoleItems.ItemsSource = roles.Select(kv => new OmpRoleRow(kv.Key, kv.Value)).ToArray();
        ompPiStatus.Text = roles.Count == 0
            ? "未检测到 ~/.omp/agent/config.yml 中的 modelRoles。"
            : $"已加载 {roles.Count} 个 OMP modelRoles（双击或选中后点击「修改 OMP 角色模型」可编辑，自动保留备份）。";
    }

    private Task EditOmpRoleAsync()
    {
        var selected = ompRoleItems.SelectedItem as OmpRoleRow;
        var form = new FormWindow(this, "修改 OMP modelRoles",
            [("role", "角色名（如 default / slow / plan / task）", selected?.Role ?? "default", false),
             ("target", "目标模型（provider/model[:effort]）", selected?.TargetModel ?? "", false)],
            "将安全更新 ~/.omp/agent/config.yml 的 modelRoles 字段，并在修改前自动备份为 config.yml.bak-agentlauncher。",
            applyLabel: "保存修改");
        form.ApplyAsync = async draft =>
        {
            await Task.Run(() => AgentEcosystemExtendedService.UpdateOmpModelRole(draft.ReadValue("role"), draft.ReadValue("target")));
            await RefreshOmpRolesAsync();
            ompPiStatus.Text = $"已更新 OMP 角色 {draft.ReadValue("role").Trim()} -> {draft.ReadValue("target").Trim()}。";
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private static void OpenDirectoryIfExists(string dir)
    {
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"目录不存在：{dir}");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    // Sessions Index (Read-Only Metadata)
    private Task RefreshSessionsAsync()
    {
        var list = ApiHubEcosystemManager.ListRecentSessions(clientTargetDirectory, codexHomeDirectory, maxItems: 50);
        var rows = list.Select(s => new SessionRow(
            s.Client == "claude" ? "Claude" : "Codex",
            s.SessionId,
            s.ProjectOrTitle,
            s.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            FormatBytes(s.SizeBytes))).ToArray();
        sessionItems.ItemsSource = rows;
        sessionStatus.Text = $"已索引 {rows.Length} 条最近会话元数据（仅读取文件名与时间，不读取正文）。";
        return Task.CompletedTask;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024.0):F2} MB"
    };

    // Saved Codex Profiles CRUD & Apply
    private HubCodexProfile SelectedCodexProfile()
    {
        if (codexProfiles.SelectedItem is not CodexProfileRow row) throw new InvalidOperationException("请先选择一个 Codex 配置。");
        return session.State.CodexProfiles.Single(item => item.Id == row.Id);
    }

    internal FormWindow CreateSavedCodexProfileForm(HubCodexProfile? profile)
    {
        var form = new FormWindow(this, profile is null ? "添加 Codex 配置" : "编辑 Codex 配置",
            [("name", "配置名称", profile?.Name ?? "", false),
             ("profile", "Profile 名称（仅字母、数字、_、-）", profile?.ProfileName ?? "agent-launcher", false),
             ("source", "连接来源", profile?.UseLocalGateway == true ? "local" : "custom", false),
             ("url", "Responses API 地址（本机聚合留空）", profile?.BaseUrl ?? "", false),
             ("model", "模型名称 / 本机模型别名", profile?.Model ?? "", false),
             ("env", "API 密钥环境变量名（可留空）", profile?.ApiKeyEnvironmentVariable ?? "OPENAI_API_KEY", false)],
            "保存 Codex 配置模板后，可随时预览并应用到 CODEX_HOME/<profile>.config.toml。本机聚合会自动使用当前运行端口的 /v1 地址。",
            choices: new()
            {
                ["source"] = [("custom", "自定义 API"), ("local", "本机聚合")]
            },
            applyLabel: "保存配置");
        form.ApplyAsync = async draft =>
        {
            var next = profile?.Copy() ?? new HubCodexProfile();
            next.Name = draft.ReadValue("name").Trim();
            next.ProfileName = draft.ReadValue("profile").Trim();
            next.UseLocalGateway = draft.ReadValue("source") == "local";
            next.Model = draft.ReadValue("model").Trim();
            next.ApiKeyEnvironmentVariable = draft.ReadValue("env").Trim();
            var url = draft.ReadValue("url").Trim();
            if (next.UseLocalGateway)
            {
                if (url.Length > 0) throw new InvalidDataException("本机聚合使用当前网关地址，请清空自定义地址。");
                next.BaseUrl = "";
            }
            else
            {
                next.BaseUrl = HubUrls.Normalize(url);
            }
            next.Validate();
            await session.SaveAsync(state =>
            {
                var index = state.CodexProfiles.FindIndex(item => item.Id == next.Id);
                if (index < 0) state.CodexProfiles.Add(next); else state.CodexProfiles[index] = next;
            });
            RenderClientProfiles(codexId: next.Id);
            codexStatus.Text = $"Codex 配置「{next.Name}」已保存。点击「预览应用 Codex」生成 {next.ProfileName}.config.toml。";
            return true;
        };
        return form;
    }

    internal async Task<FormWindow> CreateSavedCodexApplyFormAsync()
    {
        var profile = SelectedCodexProfile().Copy();
        var baseUrl = session.ResolveCodexConnection(profile);
        var confirm = await CreateCodexPreviewFormAsync(profile.ProfileName, baseUrl, profile.Model, profile.ApiKeyEnvironmentVariable);
        return confirm;
    }

    private async Task BindClaudeClientAsync()
    {
        if (Owner is not MainWindow main) throw new InvalidOperationException("请从主窗口打开账号与网关。");
        var profile = SelectedClientProfile().Copy(); var connection = session.ResolveClientConnection(profile, ResolveLocalClientKey);
        var environment = ApiHubClaudeSettings.BuildLaunchEnvironment(connection);
        void ValidateBinding() => RequireCurrentClaudeConnection(profile, connection);
        if (await main.BindHubEnvironmentAsync(profile.Name, "claude", environment, session, validateBinding: ValidateBinding))
            clientStatus.Text = "已绑定到项目；下次启动时使用此配置。";
    }

    private Task BindCodexClientAsync()
    {
        if (Owner is not MainWindow main) throw new InvalidOperationException("请从主窗口打开账号与网关。");
        var profile = SelectedCodexProfile().Copy();
        var baseUrl = session.ResolveCodexConnection(profile);
        var home = Path.GetFullPath(codexHomeDirectory);
        var configuration = CodexSettings();
        var candidate = ApiHubCodexProfile.CreateCandidate(profile.ProfileName, baseUrl, profile.Model, profile.ApiKeyEnvironmentVariable.Length == 0 ? null : profile.ApiKeyEnvironmentVariable);
        void ValidateBinding() => configuration.RequireAppliedCandidate(profile.ProfileName, candidate);
        ValidateBinding();
        var binding = new CodexProfileBinding(profile.ProfileName, Path.Combine(home, profile.ProfileName + ".config.toml"), Convert.ToHexString(SHA256.HashData(candidate)));
        if (profile.ApiKeyEnvironmentVariable.Equals("CODEX_HOME", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("密钥变量不能使用 CODEX_HOME，请更换专用 API 密钥变量名。");
        if (profile.ApiKeyEnvironmentVariable.Length > 0)
            LaunchEnvironment.Validate(new Dictionary<string, string> { [profile.ApiKeyEnvironmentVariable] = "validation" });
        var form = new FormWindow(this, "绑定 Codex API",
            [("key", "API 密钥（本机聚合无需填写；外部留空继承指定环境变量）", "", false)],
            $"配置目录：{codexHomeDirectory}\nProfile：{profile.ProfileName}\n密钥变量：{profile.ApiKeyEnvironmentVariable}\n使用 Codex 0.173+ 的命名配置文件。下一步选择启动项目；密钥加密保存到项目，启动时临时注入。", secrets: ["key"], applyLabel: "选择项目");
        form.ApplyAsync = async draft =>
        {
            if (profile.UseLocalGateway && profile.ApiKeyEnvironmentVariable.Length == 0)
                throw new InvalidDataException("此 profile 尚未声明密钥环境变量，请先编辑配置并重新创建 profile。");
            ValidateBinding();
            if (profile.UseLocalGateway && session.ResolveCodexConnection(profile) != baseUrl)
                throw new InvalidOperationException("本机网关配置已经变化，请重新预览。");
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["CODEX_HOME"] = home };
            var key = profile.UseLocalGateway ? ResolveLocalClientKey(profile.Id, profile.Name, profile.Model) : draft.ReadValue("key");
            if (profile.ApiKeyEnvironmentVariable.Length > 0)
            {
                if (key.Length == 0) key = Environment.GetEnvironmentVariable(profile.ApiKeyEnvironmentVariable) ?? "";
                if (key.Length == 0) throw new InvalidDataException("请输入 API 密钥，或先配置该环境变量。");
                environment.Add(profile.ApiKeyEnvironmentVariable, key);
            }
            else if (key.Length > 0 || profile.UseLocalGateway) throw new InvalidDataException("此 profile 尚未声明密钥环境变量，请先编辑配置并重新创建 profile。");
            void ValidateCurrent()
            {
                ValidateBinding();
                if (profile.UseLocalGateway && (session.ResolveCodexConnection(profile) != baseUrl || ReadLocalClientKey(profile.Id, profile.Model) != key))
                    throw new InvalidOperationException("本机网关配置或访问令牌已变化，请重新绑定。");
            }
            var bound = await main.BindHubEnvironmentAsync(profile.Name, "codex", environment, session, binding, ValidateCurrent);
            if (bound) codexStatus.Text = "已绑定 Codex profile、配置目录和密钥；下次启动时生效。";
            return bound;
        };
        form.ShowDialog(); return Task.CompletedTask;
    }

    private async Task RemoveSavedCodexProfileAsync()
    {
        var selected = SelectedCodexProfile();
        if (MessageBox.Show(this, $"删除保存的 Codex 配置「{selected.Name}」？已生成的 TOML 文件不受影响。", "删除 Codex 配置", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state => state.CodexProfiles.RemoveAll(item => item.Id == selected.Id));
        RenderClientProfiles();
    }

    // Preserved signatures for ApiHubUiChecks
    internal FormWindow CreateCodexProfileForm()
    {
        var form = new FormWindow(this, "新建 Codex Responses profile",
            [("name", "profile 名称（仅字母、数字、_、-）", "agent-launcher", false), ("url", "Responses API 地址", "https://", false),
             ("model", "模型名称", "", false), ("env", "API 密钥环境变量名（可留空）", "OPENAI_API_KEY", false)],
            $"将在 {codexHomeDirectory} 下创建一个新的 <名称>.config.toml。不会覆盖已有文件，不读取或改写 config.toml、auth.json、sessions 或其他 Codex 数据。候选文件只引用环境变量名，不包含密钥值。",
            applyLabel: "预览");
        form.ApplyAsync = async draft =>
        {
            var name = draft.ReadValue("name").Trim(); var url = draft.ReadValue("url").Trim();
            var model = draft.ReadValue("model").Trim(); var environmentVariable = draft.ReadValue("env").Trim();
            var confirm = await CreateCodexPreviewFormAsync(name, url, model, environmentVariable);
            confirm.ShowDialog();
            return true;
        };
        return form;
    }

    internal async Task<FormWindow> CreateCodexPreviewFormAsync(string name, string url, string model, string environmentVariable)
    {
        var candidate = ApiHubCodexProfile.CreateCandidate(name, url, model, environmentVariable.Length == 0 ? null : environmentVariable);
        var configuration = CodexSettings();
        HubCodexConfigPreview preview;
        try { preview = await Task.Run(() => configuration.Preview(name, candidate)); }
        finally { CryptographicOperations.ZeroMemory(candidate); }
        var confirm = new FormWindow(this, "确认创建 Codex profile", [],
            $"Profile：{name}\n目标：{preview.ProfilePath}\nAPI 地址：{url}\n模型：{model}\n密钥变量：{(environmentVariable.Length == 0 ? "未配置" : environmentVariable)}\n\n{preview.Summary}\n\n创建后可「绑定到启动项目」，自动携带 CODEX_HOME、--profile 与加密密钥。手动启动时使用 codex --profile {name}，并设置对应环境变量。需要 Codex 0.173+。",
            applyLabel: "确认创建");
        confirm.ApplyAsync = async _ =>
        {
            await Task.Run(() => configuration.Apply(preview));
            await RefreshClientDetailsAsync("codex");
            codexStatus.Text = $"已创建 Codex profile「{name}」，可继续绑定到启动项目。";
            return true;
        };
        confirm.Closed += (_, _) => preview.Dispose();
        return confirm;
    }

    private Task EditCodexHomeAsync()
    {
        var form = new FormWindow(this, "Codex 配置目录", [("cwd", "CODEX_HOME", codexHomeDirectory, false)],
            "选择目录后会核对当前所选 profile 的管理状态。默认使用 CODEX_HOME 或用户目录下的 .codex。", applyLabel: "选择目录");
        form.ApplyAsync = draft =>
        {
            var selected = draft.ReadValue("cwd");
            if (!Path.IsPathFullyQualified(selected)) throw new InvalidDataException("请选择绝对目录路径。");
            codexHomeDirectory = Path.GetFullPath(selected); codexSettings = null; codexSettingsHome = null; RenderClientProfiles(); codexStatus.Text = "已选择 CODEX_HOME，并刷新当前配置的目标状态。";
            return Task.FromResult(true);
        };
        form.ShowDialog(); return Task.CompletedTask;
    }

    private ApiHubCodexSettings CodexSettings()
    {
        if (!Path.IsPathFullyQualified(codexHomeDirectory)) throw new InvalidDataException("CODEX_HOME 不是绝对目录，请先设置目录。");
        var home = Path.GetFullPath(codexHomeDirectory);
        if (codexSettings is null || codexSettingsHome != home)
        {
            codexSettingsHome = home;
            codexSettings = new(Path.Combine(session.ClientConfigurationRoot, "codex-profiles"), home);
        }
        return codexSettings;
    }

    private async Task InspectCodexProfileAsync()
    {
        var profile = SelectedCodexProfile().Copy(); var configuration = CodexSettings();
        var state = await Task.Run(() => configuration.Inspect(profile.ProfileName));
        await RefreshClientDetailsAsync("codex");
        codexStatus.Text = $"{profile.ProfileName}：{state.Message}";
    }

    private async Task RestoreCodexProfileAsync()
    {
        var profile = SelectedCodexProfile().Copy(); var settings = CodexSettings();
        var targetPath = Path.Combine(codexHomeDirectory, ApiHubCodexProfile.GetFileName(profile.ProfileName));
        var state = await Task.Run(() => settings.Inspect(profile.ProfileName));
        if (!state.CanRestore) throw new InvalidOperationException(state.Message);
        if (MessageBox.Show(this, $"移除启动器创建且未被外部修改的 Codex profile 文件？\n配置：{profile.Name}\n{targetPath}", "恢复 Codex profile", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await Task.Run(() => settings.Restore(profile.ProfileName));
        await RefreshClientDetailsAsync("codex");
        codexStatus.Text = $"已恢复 {profile.ProfileName}；其他 Codex 文件未改变。";
    }

    private HubMcpServer SelectedMcpServer()
    {
        if (mcpServers.SelectedItem is not McpServerRow row) throw new InvalidOperationException("请先选择一个 MCP 工具。");
        return session.State.McpServers.Single(item => item.Id == row.Id);
    }

    internal FormWindow CreateMcpServerForm(HubMcpServer? server)
    {
        var argsText = server is null ? "" : string.Join("\n", server.Arguments);
        var envText = server is null ? "" : string.Join("\n", server.Environment.Select(p => p.Key + "=" + p.Value));
        var form = new FormWindow(this, server is null ? "添加 MCP 工具" : "编辑 MCP 工具",
            [("name", "MCP 名称（字母/数字/_/-）", server?.Name ?? "", false),
             ("transport", "传输方式", server?.Transport ?? "stdio", false),
             ("command", "stdio 命令（http/sse 留空）", server?.Command ?? "", false),
             ("args", "stdio 参数（每行一个）", argsText, true),
             ("url", "http/sse URL（stdio 留空）", server?.Url ?? "", false),
             ("env", "环境变量（每行 KEY=VALUE）", envText, true),
             ("enabled", "启用此 MCP", (server?.Enabled ?? true).ToString().ToLowerInvariant(), false),
             ("syncClaude", "同步到 Claude Code", (server?.SyncClaude ?? true).ToString().ToLowerInvariant(), false),
             ("syncCodex", "同步到 Codex", (server?.SyncCodex ?? true).ToString().ToLowerInvariant(), false),
             ("syncPi", "同步到 Pi (mcp.json)", (server?.SyncPi ?? true).ToString().ToLowerInvariant(), false)],
            "stdio 类型需填写命令与可选参数；http/sse 类型需填写有效 URL。环境变量每行填写 KEY=VALUE。",
            choices: new()
            {
                ["transport"] = [("stdio", "stdio（本地进程）"), ("http", "http（Streamable HTTP）"), ("sse", "sse（Server-Sent Events）")]
            },
            bools: ["enabled", "syncClaude", "syncCodex", "syncPi"],
            applyLabel: "保存 MCP");
        form.ApplyAsync = async draft =>
        {
            var next = server?.Copy() ?? new HubMcpServer();
            next.Name = draft.ReadValue("name").Trim();
            next.Transport = draft.ReadValue("transport");
            next.Command = draft.ReadValue("command").Trim();
            next.Arguments = draft.ReadValue("args").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            next.Url = draft.ReadValue("url").Trim();
            next.Environment = ParseMcpEnvironment(draft.ReadValue("env"));
            next.Enabled = draft.ReadValue("enabled") == "true";
            next.SyncClaude = draft.ReadValue("syncClaude") == "true";
            next.SyncCodex = draft.ReadValue("syncCodex") == "true";
            next.SyncPi = draft.ReadValue("syncPi") == "true";
            next.Validate();
            await session.SaveAsync(state =>
            {
                var index = state.McpServers.FindIndex(item => item.Id == next.Id);
                if (index < 0) state.McpServers.Add(next); else state.McpServers[index] = next;
            });
            RenderClientProfiles(mcpId: next.Id);
            mcpStatus.Text = $"MCP 工具「{next.Name}」已保存。";
            return true;
        };
        return form;
    }

    internal static Dictionary<string, string> ParseMcpEnvironment(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = line.Split('=', 2);
            if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[0]) || !result.TryAdd(pair[0].Trim(), pair[1]))
                throw new InvalidDataException("环境变量需每行填写 KEY=VALUE，键名不能为空或重复。");
        }
        return result;
    }

    private async Task RemoveMcpServerAsync()
    {
        var selected = SelectedMcpServer();
        if (MessageBox.Show(this, $"删除 MCP 工具「{selected.Name}」？已同步的客户端文件需重新同步才会移除。", "删除 MCP", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state => state.McpServers.RemoveAll(item => item.Id == selected.Id));
        RenderClientProfiles();
    }

    internal async Task<FormWindow> CreateMcpPreviewFormAsync(bool claude)
    {
        var servers = session.State.McpServers.Select(s => s.Copy()).ToArray();
        var mcp = claude ? session.McpClaudeSettings(clientTargetDirectory) : session.McpCodexSettings(codexHomeDirectory);
        var preview = await Task.Run(() => claude ? mcp.PreviewClaude(servers) : mcp.PreviewCodex(servers));
        var form = new FormWindow(this, claude ? "确认同步 MCP 到 Claude Code" : "确认同步 MCP 到 Codex", [],
            $"目标文件：{preview.ConfigPath}\n\n{preview.Summary}\n\n首次接管时将加密备份原文件，外部修改目标文件后将拒绝覆盖以保护现有配置。",
            applyLabel: "确认同步");
        form.ApplyAsync = async _ =>
        {
            await Task.Run(() => mcp.Apply(preview));
            mcpStatus.Text = $"已同步 MCP 配置到 {preview.ConfigPath}。";
            return true;
        };
        form.Closed += (_, _) => preview.Dispose();
        return form;
    }

    private async Task InspectMcpStatusAsync()
    {
        var claudeState = await Task.Run(() => session.McpClaudeSettings(clientTargetDirectory).InspectClaude());
        var codexState = await Task.Run(() => session.McpCodexSettings(codexHomeDirectory).InspectCodex());
        mcpStatus.Text = $"Claude：{claudeState.Message}\nCodex：{codexState.Message}";
    }

    private async Task RestoreMcpAsync()
    {
        var claudeMcp = session.McpClaudeSettings(clientTargetDirectory);
        var codexMcp = session.McpCodexSettings(codexHomeDirectory);
        var claudeState = await Task.Run(claudeMcp.InspectClaude);
        var codexState = await Task.Run(codexMcp.InspectCodex);
        if (!claudeState.CanRestore && !codexState.CanRestore)
            throw new InvalidOperationException("Claude 与 Codex 均无可恢复的 MCP 备份。");

        var targets = new List<string>();
        if (claudeState.CanRestore) targets.Add($"Claude ({ApiHubMcpSettings.ResolveClaudeMcpPath(clientTargetDirectory)})");
        if (codexState.CanRestore) targets.Add($"Codex ({Path.Combine(codexHomeDirectory, "config.toml")})");
        if (MessageBox.Show(this, $"恢复以下 MCP 配置到第一次接管前的原始内容？\n{string.Join("\n", targets)}", "恢复 MCP 配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        if (claudeState.CanRestore) await Task.Run(claudeMcp.RestoreClaude);
        if (codexState.CanRestore) await Task.Run(codexMcp.RestoreCodex);
        mcpStatus.Text = "已恢复可恢复的 MCP 原配置。";
    }

    private async Task ImportMcpFromPiAsync()
    {
        var piMcpPath = Path.Combine(AgentEcosystemExtendedService.PiAgentDir(), "mcp.json");
        var imported = await Task.Run(() => AgentEcosystemExtendedService.ImportPiMcpServers(piMcpPath));
        if (imported.Count == 0)
        {
            mcpStatus.Text = $"未在 {piMcpPath} 中发现可导入的 MCP 工具。";
            return;
        }
        var added = 0;
        await session.SaveAsync(state =>
        {
            foreach (var item in imported)
            {
                if (!state.McpServers.Any(existing => string.Equals(existing.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    state.McpServers.Add(item);
                    added++;
                }
            }
        });
        RenderClientProfiles();
        mcpStatus.Text = $"已从 Pi ({piMcpPath}) 扫描 {imported.Count} 个 MCP 工具，新增导入 {added} 个。";
    }

    private async Task SyncMcpToPiAsync()
    {
        var piMcpPath = Path.Combine(AgentEcosystemExtendedService.PiAgentDir(), "mcp.json");
        var servers = session.State.McpServers.Select(s => s.Copy()).ToArray();
        var count = await Task.Run(() => AgentEcosystemExtendedService.ExportToPiMcpJson(piMcpPath, servers));
        mcpStatus.Text = $"已将 {count} 个启用且勾选 Pi 的 MCP 工具同步到 {piMcpPath}（已自动备份原文件）。";
    }

    // Claude Code Profiles CRUD & Apply
    private HubClientProfile SelectedClientProfile()
    {
        if (clientProfiles.SelectedItem is not ClientProfileRow row) throw new InvalidOperationException("请先选择一个 Claude Code 配置。");
        return session.State.ClientProfiles.Single(item => item.Id == row.Id);
    }

    internal FormWindow CreateClientProfileForm(HubClientProfile? profile)
    {
        var form = new FormWindow(this, profile is null ? "添加 Claude Code 配置" : "编辑 Claude Code 配置",
            [("name", "配置名称", profile?.Name ?? "", false), ("source", "连接来源", profile?.UseLocalGateway == true ? "local" : "custom", false),
             ("url", "自定义 API 根地址（不要带 /v1）", profile?.BaseUrl ?? "", false), ("key", profile is null ? "自定义访问密钥" : "自定义访问密钥（留空保留）", "", false),
             ("model", "模型名称 / 本机模型别名", profile?.Model ?? "", false), ("auth", "客户端认证方式", profile?.AuthMode ?? "bearer", false)],
            "本机聚合会使用当前网关地址和密钥，自定义地址与密钥留空。自定义可连接支持 Anthropic Messages 的 API 或已有 CCS 订阅代理。启动器加密保存密钥；只有确认应用时才写入 Claude settings.json。",
            choices: new()
            {
                ["source"] = [("custom", "自定义 API / 已有订阅代理"), ("local", "本机聚合")],
                ["auth"] = [("bearer", "Bearer Token"), ("api-key", "x-api-key")]
            }, secrets: ["key"], applyLabel: "保存配置");
        form.ApplyAsync = async draft =>
        {
            var next = profile?.Copy() ?? new HubClientProfile();
            next.Name = draft.ReadValue("name").Trim(); next.UseLocalGateway = draft.ReadValue("source") == "local";
            next.Model = draft.ReadValue("model").Trim(); next.AuthMode = draft.ReadValue("auth");
            var url = draft.ReadValue("url").Trim(); var key = draft.ReadValue("key").Trim();
            if (next.UseLocalGateway)
            {
                if (url.Length > 0 || key.Length > 0) throw new InvalidDataException("本机聚合使用当前网关地址和密钥，请清空自定义地址与密钥。");
                next.BaseUrl = ""; next.EncryptedApiKey = "";
            }
            else
            {
                next.BaseUrl = HubUrls.Normalize(url);
                if (key.Length > 0) next.EncryptedApiKey = session.Store.Protect(key);
            }
            next.Validate();
            if (!next.UseLocalGateway) _ = session.ResolveClientConnection(next);
            await session.SaveAsync(state =>
            {
                var index = state.ClientProfiles.FindIndex(item => item.Id == next.Id);
                if (index < 0) state.ClientProfiles.Add(next); else state.ClientProfiles[index] = next;
            });
            RenderClientProfiles(next.Id); clientStatus.Text = "配置已加密保存。点击「预览应用」后可切换客户端。"; return true;
        };
        return form;
    }

    private Task EditClientTargetAsync()
    {
        var form = new FormWindow(this, "Claude Code 配置目录", [("cwd", "配置目录", clientTargetDirectory, false)],
            "将仅管理此目录中的 settings.json。默认使用 CLAUDE_CONFIG_DIR 或用户目录下的 .claude；选择目录后会只读核对目标配置与恢复记录。", applyLabel: "选择目录");
        form.ApplyAsync = draft =>
        {
            var selected = draft.ReadValue("cwd");
            if (!Path.IsPathFullyQualified(selected)) throw new InvalidDataException("请选择绝对目录路径。");
            clientTargetDirectory = Path.GetFullPath(selected); RenderClientProfiles();
            clientStatus.Text = "已选择配置目录，并刷新目标文件状态。"; return Task.FromResult(true);
        };
        form.ShowDialog(); return Task.CompletedTask;
    }

    private ApiHubClientConfiguration ClientConfiguration()
    {
        if (!Path.IsPathFullyQualified(clientTargetDirectory)) throw new InvalidDataException("Claude 配置目录不是绝对路径，请先设置配置目录。");
        return new(session.ClientConfigurationRoot, Path.Combine(clientTargetDirectory, "settings.json"));
    }

    private string ReadLocalClientKey(Guid id, string model) => session.ClientCredentials.ReadExisting(id, model, session.State.LocalGateway)
        ?? throw new InvalidOperationException("原网关客户端令牌已不可用，请重新预览。");

    private string ResolveLocalClientKey(Guid id, string name, string model)
    {
        var key = session.ClientCredentials.ReadExisting(id, model, session.State.LocalGateway);
        if (key is not null) return key;
        if (MessageBox.Show(this, $"为「{name}」签发本机访问令牌？它只允许模型「{model}」及该配置对应的一个上游。此操作只保存加密的令牌，不会写入客户端；可在下游令牌页撤销。",
            "签发客户端访问令牌", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            throw new InvalidOperationException("未签发客户端令牌，未写入配置。");
        return session.ClientCredentials.Resolve(id, name, model, session.State.LocalGateway);
    }

    private void RequireCurrentClaudeConnection(HubClientProfile profile, HubClientConnection expected)
    {
        if (!profile.UseLocalGateway) return;
        var current = session.ResolveClientConnection(profile, (id, _, model) => ReadLocalClientKey(id, model));
        if (current.BaseUrl != expected.BaseUrl || current.ApiKey != expected.ApiKey)
            throw new InvalidOperationException("本机网关配置或访问令牌已变化，请重新预览。");
    }

    internal async Task<FormWindow> CreateClientApplyFormAsync()
    {
        var profile = SelectedClientProfile().Copy(); var connection = session.ResolveClientConnection(profile, ResolveLocalClientKey);
        var configuration = ClientConfiguration(); var preview = await Task.Run(() => configuration.Preview(connection));
        var form = new FormWindow(this, "确认应用 Claude Code 配置", [],
            $"配置：{profile.Name}\n目标：{preview.SettingsPath}\nAPI 地址：{connection.BaseUrl}\n模型及 Haiku / Sonnet / Opus 别名：{connection.Model}\n认证方式：{connection.AuthMode}（密钥已隐藏）\n\n{preview.Summary}\n\nClaude Code 需要在目标 settings.json 中读取明文访问密钥；启动器保存的配置和原文件备份均加密。连续切换保留第一次接管前的原文件。其他工具修改文件后不再覆盖，仍可恢复到第一次接管前的原文件。\n\n应用后请重启 Claude Code，并用 /status 核对实际连接。", applyLabel: "确认应用");
        form.ApplyAsync = async _ =>
        {
            RequireCurrentClaudeConnection(profile, connection);
            await Task.Run(() => configuration.Apply(preview));
            await RefreshClientDetailsAsync("claude");
            clientStatus.Text = $"已应用「{profile.Name}」。请重启 Claude Code，用 /status 确认实际连接；可点击恢复原配置。"; return true;
        };
        return form;
    }

    private async Task InspectClientConfigurationAsync()
    {
        var configuration = ClientConfiguration(); var state = await Task.Run(configuration.Inspect);
        await RefreshClientDetailsAsync("claude"); clientStatus.Text = "目标 settings.json：" + state.Message;
    }

    private async Task RestoreClientConfigurationAsync()
    {
        var configuration = ClientConfiguration(); var state = await Task.Run(configuration.Inspect);
        if (!state.CanRestore) throw new InvalidOperationException(state.Message);
        if (MessageBox.Show(this, $"恢复 {Path.Combine(clientTargetDirectory, "settings.json")} 在第一次应用前的原始内容？\n第一次应用后的更改（包括其他工具写入的更改）会丢失；如果最初没有此文件，恢复会删除它。", "恢复原配置", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Task.Run(configuration.Restore); await RefreshClientDetailsAsync("claude");
        clientStatus.Text = "已恢复原配置。请重启 Claude Code 后核对。";
    }

    private async Task RemoveClientProfileAsync()
    {
        var selected = SelectedClientProfile();
        if (MessageBox.Show(this, $"删除保存的配置「{selected.Name}」？已应用的客户端文件不随此操作改变；需要撤销时请先恢复原配置。", "删除配置", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await session.SaveAsync(state => state.ClientProfiles.RemoveAll(item => item.Id == selected.Id)); RenderClientProfiles();
    }

    private void RenderClientProfiles(Guid? selectedId = null, Guid? codexId = null, Guid? mcpId = null, Guid? promptId = null)
    {
        selectedId ??= (clientProfiles.SelectedItem as ClientProfileRow)?.Id;
        var rows = session.State.ClientProfiles.Select(profile => new ClientProfileRow(profile.Id, profile.Name, profile.UseLocalGateway ? "本机聚合" : profile.BaseUrl, profile.Model, profile.AuthMode)).ToArray();
        clientProfiles.ItemsSource = rows; clientProfiles.SelectedItem = rows.FirstOrDefault(row => row.Id == selectedId) ?? rows.FirstOrDefault();

        codexId ??= (codexProfiles.SelectedItem as CodexProfileRow)?.Id;
        var codexRows = session.State.CodexProfiles.Select(profile => new CodexProfileRow(
            profile.Id,
            profile.Name,
            profile.ProfileName,
            profile.UseLocalGateway ? "本机聚合" : profile.BaseUrl,
            profile.Model,
            string.IsNullOrEmpty(profile.ApiKeyEnvironmentVariable) ? "未配置" : profile.ApiKeyEnvironmentVariable)).ToArray();
        codexProfiles.ItemsSource = codexRows;
        codexProfiles.SelectedItem = codexRows.FirstOrDefault(row => row.Id == codexId) ?? codexRows.FirstOrDefault();

        mcpId ??= (mcpServers.SelectedItem as McpServerRow)?.Id;
        var mcpRows = session.State.McpServers.Select(server => new McpServerRow(
            server.Id,
            server.Name,
            server.Transport,
            server.Transport == "stdio" ? server.Command : server.Url,
            server.Enabled,
            server.SyncClaude,
            server.SyncCodex,
            server.SyncPi)).ToArray();
        mcpServers.ItemsSource = mcpRows;
        mcpServers.SelectedItem = mcpRows.FirstOrDefault(row => row.Id == mcpId) ?? mcpRows.FirstOrDefault();

        promptId ??= (promptTemplates.SelectedItem as PromptRow)?.Id;
        var promptRows = session.State.Prompts.Select(p => new PromptRow(
            p.Id,
            p.Name,
            p.SyncClaude,
            p.SyncCodex,
            p.Enabled,
            p.Content.Replace("\r", "").Replace("\n", " ").Trim() is { Length: > 80 } preview ? preview[..80] + "…" : p.Content.Replace("\r", "").Replace("\n", " ").Trim())).ToArray();
        promptTemplates.ItemsSource = promptRows;
        promptTemplates.SelectedItem = promptRows.FirstOrDefault(row => row.Id == promptId) ?? promptRows.FirstOrDefault();

        var selectedMultiId = (multiClientProfiles.SelectedItem as MultiClientRow)?.Id;
        var multiRows = session.State.MultiClientProfiles.Select(p => new MultiClientRow(
            p.Id,
            p.Name,
            p.ClientKind switch
            {
                HubMultiClientKind.GeminiCli => "Gemini CLI",
                HubMultiClientKind.OpenCode => "OpenCode",
                _ => "通用 CLI"
            },
            p.UseLocalGateway ? "本机聚合" : p.BaseUrl,
            p.Model,
            p.AuthMode)).ToArray();
        multiClientProfiles.ItemsSource = multiRows;
        multiClientProfiles.SelectedItem = multiRows.FirstOrDefault(r => r.Id == selectedMultiId) ?? multiRows.FirstOrDefault();

        clientTarget.Text = "Claude 配置目录：" + clientTargetDirectory;
        codexTarget.Text = "Codex CODEX_HOME：" + codexHomeDirectory;
        multiClientTarget.Text = "支持目标：Gemini CLI (~/.gemini/.env) · OpenCode (~/.config/opencode/opencode.json) · 通用 CLI (~/.agent-cli/agent-env.json)";
        mcpTarget.Text = $"Claude 目标：{ApiHubMcpSettings.ResolveClaudeMcpPath(clientTargetDirectory)} · Codex 目标：{Path.Combine(codexHomeDirectory, "config.toml")}";
        promptTarget.Text = $"Claude 目标：{Path.Combine(clientTargetDirectory, "CLAUDE.md")} · Codex 目标：{Path.Combine(codexHomeDirectory, "AGENTS.md")}";
    }

    private Task ApplyClaudePolicyPresetAsync()
    {
        var presets = AgentPolicyManager.GetBuiltinClaudePresets();
        var choices = presets.Select(p => (p.Id, $"{p.Name} — {p.Description}")).ToArray();
        var settingsPath = Path.Combine(clientTargetDirectory, "settings.json");
        var form = new FormWindow(this, "应用 Claude 权限与 Hooks 预设",
            [("preset", "选择预设策略", presets[0].Id, false)],
            $"目标文件：{settingsPath}\n仅增量合并 permissions.allow/deny 与 hooks 节点，保留现有 env、model 与其他字段。",
            choices: new() { ["preset"] = choices },
            applyLabel: "预览并应用");
        form.ApplyAsync = async draft =>
        {
            var id = draft.ReadValue("preset");
            var selected = presets.Single(p => p.Id == id);
            var preview = await Task.Run(() => AgentPolicyManager.PreviewApplyClaudePolicy(settingsPath, selected));
            if (MessageBox.Show(this, $"{preview.Summary}\n\n确认写入 {preview.TargetPath}？", "确认应用策略预设", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return false;
            var before = File.Exists(settingsPath) ? await Task.Run(() => File.ReadAllBytes(settingsPath)) : null;
            await Task.Run(() => AgentPolicyManager.ApplyClaudePolicy(settingsPath, selected));
            var noted = ClientConfiguration().AcknowledgeOwnWrite(before, await Task.Run(() => File.ReadAllBytes(settingsPath)));
            await RefreshClientDetailsAsync("claude");
            clientStatus.Text = noted
                ? $"已应用策略预设「{selected.Name}」到 {settingsPath}，并更新了配置恢复记录。"
                : $"已应用策略预设「{selected.Name}」到 {settingsPath}。";
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private sealed record ClientProfileRow(Guid Id, string Name, string Source, string Model, string AuthMode);
    private sealed record CodexProfileRow(Guid Id, string Name, string ProfileName, string Source, string Model, string EnvVar);
    private sealed record McpServerRow(Guid Id, string Name, string Transport, string Target, bool Enabled, bool SyncClaude, bool SyncCodex, bool SyncPi);
    private sealed record PromptRow(Guid Id, string Name, bool SyncClaude, bool SyncCodex, bool Enabled, string PreviewText);
    private sealed record MultiClientRow(Guid Id, string Name, string ClientLabel, string Source, string Model, string AuthMode);
    private sealed record SkillRow(string Name, string Client, bool HasSkillMarkdown, string SizeText, string DirectoryPath);
    private sealed record PluginRow(string Client, string Kind, string Name, string VersionOrSource, bool Enabled, string Location);
    private sealed record OmpRoleRow(string Role, string TargetModel);
    private sealed record SessionRow(string Client, string SessionId, string ProjectOrTitle, string UpdatedAtText, string SizeText);
}
