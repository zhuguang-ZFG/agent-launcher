using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private UIElement MultiClientPage()
    {
        var page = Page();
        var topCard = Card(new StackPanel(), section: true, margin: new(0, 0, 0, 12));
        var stack = (StackPanel)topCard.Child;
        stack.Children.Add(NoteText("为 Gemini CLI、OpenCode v1 和环境变量兼容 CLI 配置 API。绑定到启动项目后，下一次受管启动会接收所选配置。Kimi 需先配置默认 provider；其他 CLI 需确认支持所选变量。"));
        stack.Children.Add(Actions(
            ("添加多客户端配置", () => { CreateMultiClientForm(null).ShowDialog(); return Task.CompletedTask; }),
            ("编辑配置", () => { CreateMultiClientForm(SelectedMultiClientProfile()).ShowDialog(); return Task.CompletedTask; }),
            ("删除配置", RemoveMultiClientProfileAsync),
            ("绑定到启动项目", BindMultiClientAsync),
            ("预览应用", PreviewApplyMultiClientAsync),
            ("检查应用状态", InspectMultiClientAsync),
            ("恢复原配置", RestoreMultiClientAsync)));
        multiClientTarget.Margin = new(0, 2, 0, 4);
        multiClientStatus.Margin = new(0, 0, 0, 0);
        stack.Children.Add(multiClientTarget);
        stack.Children.Add(multiClientStatus);
        DockTop(page, topCard);

        page.Children.Add(Card(multiClientProfiles, section: false, margin: new(0)));
        return page;
    }

    private HubMultiClientProfile SelectedMultiClientProfile() =>
        multiClientProfiles.SelectedItem is MultiClientRow row
            ? session.State.MultiClientProfiles.First(p => p.Id == row.Id)
            : throw new InvalidOperationException("请先选择一个多客户端配置。");

    private ApiHubMultiClientSettings MultiClientSettings()
    {
        return new(Path.Combine(session.ClientConfigurationRoot, "multi-clients"));
    }

    private async Task BindMultiClientAsync()
    {
        if (Owner is not MainWindow main) throw new InvalidOperationException("请从主工作台打开 API Hub，再选择需要绑定的启动项目。");
        if (await main.BindHubMultiClientAsync(SelectedMultiClientProfile(), session))
            multiClientStatus.Text = "已将配置绑定到启动项目；下次启动时生效。";
    }

    private FormWindow CreateMultiClientForm(HubMultiClientProfile? existing)
    {
        var editing = existing is not null;
        var kindValue = (existing?.ClientKind ?? HubMultiClientKind.GeminiCli).ToString();
        var form = new FormWindow(this,
            editing ? "编辑多客户端配置" : "添加多客户端配置",
            [("name", "配置名称", existing?.Name ?? "", false),
             ("kind", "客户端类型", kindValue, false),
             ("local", "使用本机聚合网关", (existing?.UseLocalGateway ?? true).ToString().ToLowerInvariant(), false),
             ("url", "外部 API 地址（使用本机聚合时留空）", existing?.BaseUrl ?? "", false),
             ("key", editing ? "API 密钥（留空保留原加密密钥）" : "API 密钥（使用本机聚合时留空）", "", false),
             ("model", "默认模型名称", existing?.Model ?? "gemini-2.5-pro", false),
             ("auth", "认证方式", existing?.AuthMode ?? "bearer", false),
             ("preset", "自定义 CLI 环境变量预设", existing?.EnvironmentPreset ?? "openai", false),
             ("path", "自定义目标配置文件路径（可选）", existing?.CustomConfigPath ?? "", false)],
            "Gemini 使用 ~/.gemini/.env；OpenCode v1 使用 XDG_CONFIG_HOME/opencode（默认 ~/.config/opencode）。自定义 CLI 文件用于环境交接，请绑定到启动项目；OpenAI 预设要求 CLI 支持 OPENAI_BASE_URL / OPENAI_API_KEY / MODEL，Kimi 预设使用 KIMI_*。密钥加密保存。",
            choices: new()
            {
                ["kind"] =
                [
                    (HubMultiClientKind.GeminiCli.ToString(), "Gemini CLI"),
                    (HubMultiClientKind.OpenCode.ToString(), "OpenCode"),
                    (HubMultiClientKind.CustomCli.ToString(), "自定义环境 CLI / Kimi")
                ],
                ["preset"] = [("openai", "OpenAI 环境变量"), ("kimi", "Kimi 环境变量")],
                ["auth"] =
                [
                    ("bearer", "Bearer Token"),
                    ("api-key", "x-api-key")
                ]
            },
            bools: ["local"],
            secrets: ["key"],
            applyLabel: "保存配置");

        form.ApplyAsync = async draft =>
        {
            var useLocal = draft.ReadValue("local") == "true";
            var rawKey = draft.ReadValue("key");
            var encryptedKey = "";
            if (!useLocal)
            {
                if (string.IsNullOrWhiteSpace(rawKey))
                {
                    if (editing && !string.IsNullOrWhiteSpace(existing!.EncryptedApiKey))
                        encryptedKey = existing.EncryptedApiKey;
                    else
                        throw new InvalidDataException("使用外部地址时请填写 API 密钥。");
                }
                else
                {
                    encryptedKey = session.Store.Protect(rawKey.Trim());
                }
            }

            if (!Enum.TryParse<HubMultiClientKind>(draft.ReadValue("kind"), out var kind))
                throw new InvalidDataException("客户端类型无效。");

            var customPath = draft.ReadValue("path").Trim();
            var candidate = new HubMultiClientProfile
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                Name = draft.ReadValue("name").Trim(),
                ClientKind = kind,
                UseLocalGateway = useLocal,
                BaseUrl = useLocal ? "" : HubUrls.Normalize(draft.ReadValue("url").Trim()),
                EncryptedApiKey = encryptedKey,
                Model = draft.ReadValue("model").Trim(),
                AuthMode = draft.ReadValue("auth").Trim(),
                CustomConfigPath = string.IsNullOrWhiteSpace(customPath) ? null : customPath,
                EnvironmentPreset = draft.ReadValue("preset")
            };
            candidate.Validate();

            await session.SaveAsync(state =>
            {
                var idx = state.MultiClientProfiles.FindIndex(p => p.Id == candidate.Id);
                if (idx >= 0) state.MultiClientProfiles[idx] = candidate;
                else state.MultiClientProfiles.Add(candidate);
            });
            RenderClientProfiles();
            multiClientStatus.Text = $"已保存多客户端配置「{candidate.Name}」。";
            return true;
        };
        return form;
    }

    private async Task RemoveMultiClientProfileAsync()
    {
        var selected = SelectedMultiClientProfile();
        if (MessageBox.Show(this, $"删除配置「{selected.Name}」？已写入客户端磁盘的文件不会自动删除。", "删除多客户端配置", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return;
        await session.SaveAsync(state => state.MultiClientProfiles.RemoveAll(p => p.Id == selected.Id));
        RenderClientProfiles();
        multiClientStatus.Text = $"已删除配置「{selected.Name}」。";
    }

    private async Task PreviewApplyMultiClientAsync()
    {
        var selected = SelectedMultiClientProfile();
        string apiKey;
        if (selected.UseLocalGateway)
        {
            if (string.IsNullOrWhiteSpace(session.State.LocalGateway.EncryptedAccessKey))
                throw new InvalidOperationException("请先启动本机聚合网关生成访问密钥，再应用本机聚合配置。");
            apiKey = session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey);
        }
        else
        {
            apiKey = session.Store.Unprotect(selected.EncryptedApiKey);
        }

        var settings = MultiClientSettings();
        var preview = await Task.Run(() => settings.PreviewApply(selected, apiKey, session.State.LocalGateway.Port));
        var confirm = new FormWindow(this,
            $"确认应用到 {selected.ClientKind}",
            [("content", "待写入配置（已脱敏）", preview.MaskedContent, true)],
            $"目标文件：{preview.TargetPath}\n摘要：{preview.Summary}\n保留说明：{preview.PreservedNotes}",
            applyLabel: "确认写入");
        confirm.ApplyAsync = async _ =>
        {
            await Task.Run(() => settings.Apply(preview));
            multiClientStatus.Text = $"已写入 {selected.ClientKind} 配置：{preview.TargetPath}";
            return true;
        };
        try { confirm.ShowDialog(); }
        finally { settings.CancelPreview(preview); }
    }

    private async Task InspectMultiClientAsync()
    {
        var selected = SelectedMultiClientProfile();
        var state = await Task.Run(() => MultiClientSettings().Inspect(selected.ClientKind, selected.CustomConfigPath));
        multiClientStatus.Text = state.Message;
    }

    private async Task RestoreMultiClientAsync()
    {
        var selected = SelectedMultiClientProfile();
        var settings = MultiClientSettings();
        var state = await Task.Run(() => settings.Inspect(selected.ClientKind, selected.CustomConfigPath));
        if (!state.CanRestore) throw new InvalidOperationException(state.Message);
        if (MessageBox.Show(this, $"恢复 {selected.ClientKind} 首次应用前的原始配置文件？", "恢复原配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await Task.Run(() => settings.Restore(selected.ClientKind, selected.CustomConfigPath));
        multiClientStatus.Text = $"已恢复 {selected.ClientKind} 原配置。";
    }
}
