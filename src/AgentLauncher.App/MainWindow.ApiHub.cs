using System.IO;
using System.Windows;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private ApiHubSession? apiHubSession;
    private ApiHubWindow? apiHubWindow;

    private async void ApiHubClick(object sender, RoutedEventArgs e) => await GuardAsync(() => OpenApiHubAsync(this));

    private async Task EnsureApiHubSessionAsync()
    {
        apiHubSession ??= new(Path.Combine(Store.Root, "api-hub"));
        await apiHubSession.InitializeAsync();
    }

    internal async Task TryAutoStartApiHubAsync(string? hubRoot = null)
    {
        if (closing || closeRequested) return;
        var root = hubRoot ?? Path.Combine(Store.Root, "api-hub");
        if (!ApiHubSession.ShouldAutoStartAtLaunch(root, out var loadError))
        {
            if (loadError is { Length: > 0 } && string.IsNullOrEmpty(ErrorText.Text))
                ErrorText.Text = "账号与网关自动签到未启动：" + loadError;
            return;
        }
        try
        {
            apiHubSession ??= new(root);
            await apiHubSession.InitializeAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            if (string.IsNullOrEmpty(ErrorText.Text))
                ErrorText.Text = "账号与网关自动签到未启动：" + ex.Message;
        }
    }

    private async Task OpenApiHubAsync(Window owner)
    {
        if (apiHubWindow is { IsLoaded: true }) { apiHubWindow.Activate(); return; }
        await EnsureApiHubSessionAsync();
        ShowApiHub(owner);
    }

    private void ShowApiHub(Window owner)
    {
        if (apiHubWindow is { IsLoaded: true }) { apiHubWindow.Activate(); return; }
        if (apiHubSession is null) throw new InvalidOperationException("账号与网关会话尚未初始化。");
        var window = new ApiHubWindow(owner, apiHubSession);
        apiHubWindow = window;
        window.Closed += (_, _) => apiHubWindow = null;
        window.ShowDialog();
    }

    internal void StopApiHubOnExit() => apiHubSession?.RequestStop();

    internal Task<bool> BindHubMultiClientAsync(HubMultiClientProfile profile, ApiHubSession session, Func<Guid, string, string, string> resolveLocalKey)
    {
        profile.Validate();
        if (profile.UseLocalGateway && !session.IsRunning) throw new InvalidOperationException("请先启动本机聚合，再绑定启动项目。");
        var port = session.State.LocalGateway.Port;
        var key = profile.UseLocalGateway ? resolveLocalKey(profile.Id, profile.Name, profile.Model) : session.Store.Unprotect(profile.EncryptedApiKey);
        var environment = ApiHubMultiClientSettings.BuildLaunchEnvironment(profile, key, port);
        var agentId = profile.ClientKind switch { HubMultiClientKind.GeminiCli => "gemini", HubMultiClientKind.OpenCode => "opencode", _ => profile.EnvironmentPreset == "kimi" ? "kimi" : null };
        void ValidateBinding()
        {
            if (profile.UseLocalGateway && (!session.IsRunning || session.State.LocalGateway.Port != port
                || session.ClientCredentials.ReadExisting(profile.Id, profile.Model, session.State.LocalGateway) != key))
                throw new InvalidOperationException("本机网关配置或访问令牌已变化，请重新绑定。");
        }
        return BindHubEnvironmentAsync(profile.Name, agentId, environment, session, validateBinding: ValidateBinding);
    }

    internal Task<bool> BindHubEnvironmentAsync(string name, string? agentId, Dictionary<string, string> environment, ApiHubSession session, CodexProfileBinding? codexBinding = null, Action? validateBinding = null)
    {
        var candidates = config.Draft.Slots.Where(slot => !IsRemoteSlot(slot) && CanEditSlot(slot.Id)
            && (agentId is null ? slot.AgentId == "custom" || Agents.IsCustomId(slot.AgentId) : slot.AgentId == agentId)).ToArray();
        if (candidates.Length == 0) throw new InvalidOperationException("请先在主窗口添加对应类型的本机项目，再绑定 API 配置。");
        var encrypted = environment.ToDictionary(pair => pair.Key, pair => session.Store.Protect(System.Text.Json.JsonSerializer.Serialize(pair.Value)), StringComparer.OrdinalIgnoreCase);
        LaunchEnvironment.Validate(encrypted);
        var revision = config.Draft.Revision;
        var form = new FormWindow(apiHubWindow is { IsLoaded: true } hub ? hub : this, "绑定 API 到启动项目",
            [("slot", "启动项目", candidates[0].Id.ToString(), false)],
            $"配置：{name}\n下次启动时生效，替换该项目已有 API 绑定。只保存加密值，不改变系统环境；API 地址、密钥或本机网关端口变更后需重新绑定。可在项目的「参数与目录」中解除绑定。",
            choices: new() { ["slot"] = candidates.Select(slot => (slot.Id.ToString(), $"{slot.DisplayName} · {ProjectDirectory(config.Draft, slot)}")).ToArray() }, applyLabel: "保存绑定");
        form.ApplyAsync = async draft =>
        {
            if (revision != config.Draft.Revision) throw new IOException("项目配置已改变，请关闭后重新选择。");
            var id = Guid.Parse(draft.ReadValue("slot"));
            var slot = config.Draft.Slots.Single(item => item.Id == id);
            if (!CanEditSlot(id)) throw new IOException("项目正在运行或配置不可编辑。");
            var profile = slot.Current.Copy();
            profile.EncryptedEnvironment = LaunchEnvironment.Copy(encrypted); profile.ApiBindingName = name;
            profile.CodexBinding = codexBinding;
            if (codexBinding is not null)
            {
                profile.Arguments = [.. LaunchEnvironment.WithoutProfile(profile.Arguments), "--profile", codexBinding.ProfileName];
            }
            validateBinding?.Invoke();
            _ = Commands.Resolve(slot.AgentId, profile, config.CustomAgents);
            if (codexBinding is not null)
            {
                var probe = Commands.ProbeCommand(slot.AgentId, profile, config.CustomAgents);
                var help = await AgentProbe.RunAsync(probe with { Arguments = [.. probe.Arguments, "--help"] }, Store.Root, TimeSpan.FromSeconds(8));
                if (help.ExitCode != 0 || help.TimedOut || help.Truncated || !(help.Output + help.Error).Contains("CONFIG_PROFILE_V2", StringComparison.Ordinal))
                    throw new InvalidDataException("当前 Codex 未确认支持命名 profile 文件。请更新到 0.173+ 并核对 --help 后重试。");
                if (revision != config.Draft.Revision || !CanEditSlot(id)) throw new IOException("版本检查期间项目已改变，请重新绑定。");
                validateBinding?.Invoke();
            }
            var original = config.Draft.Copy(); var manuallyEdited = config.ManuallyEdited; var edits = presetEditedSlots.ToHashSet();
            if (!Edit(next => next.Slots.Single(item => item.Id == id).Profiles[slot.AgentId] = profile)) throw new IOException("项目配置当前不可编辑。");
            revision = config.Draft.Revision;
            await SaveFormConfigurationAsync(() => { RestoreDraftAfterFailedForm(original, manuallyEdited, edits); revision = config.Draft.Revision; });
            return true;
        };
        return Task.FromResult(form.ShowDialog() == true);
    }
    private async Task DisposeApiHubAsync()
    {
        if (apiHubSession is not null) { await apiHubSession.DisposeAsync(); apiHubSession = null; }
    }
}
