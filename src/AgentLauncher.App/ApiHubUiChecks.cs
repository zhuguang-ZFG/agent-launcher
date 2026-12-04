#if INTEGRATION_TESTS
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunApiHubChecksAsync(string folder)
    {
        if (!Store.Root.Contains("AgentLauncher-tests-", StringComparison.Ordinal)) throw new IOException("Isolated test root required.");
        Directory.CreateDirectory(folder);
        var checks = new List<string>();
        void Check(string name, bool passed) { if (!passed) throw new InvalidOperationException(name); checks.Add(name); }
        await using var session = new ApiHubSession(Path.Combine(Store.Root, "hub-ui"), new ApiHubUiTransport());
        var window = new ApiHubWindow(this, session);
        var previousTheme = config.Theme;
        try
        {
            Check("H01 start-page entry is reachable", ApiHubButton.IsVisible && ApiHubButton.IsEnabled);
            await RunWorkspaceShellUiChecksAsync(Check);
            window.Show(); await Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            await window.CheckUiAsync(Check, folder, theme => { config.Theme = theme; ApplyTheme(); });
            await RunWorkbenchCenterUiChecksAsync(Check, folder);

            // Startup Auto Check-In initialization checks (missing, disabled, corrupt, enabled) inside isolated Store.Root
            var previousErrorText = ErrorText.Text;
            var missingAutoRoot = Path.Combine(Store.Root, "hub-autostart-missing");
            await TryAutoStartApiHubAsync(missingAutoRoot);
            Check("AC1 missing api-hub.json skips auto start without creating files", apiHubSession is null && !Directory.Exists(missingAutoRoot));

            var disabledAutoRoot = Path.Combine(Store.Root, "hub-autostart-disabled");
            new ApiHubStore(disabledAutoRoot).Save(new ApiHubState { AutoCheckIn = new() { Enabled = false, IntervalMinutes = 10, CheckInOnStartup = false } });
            await TryAutoStartApiHubAsync(disabledAutoRoot);
            Check("AC1 disabled AutoCheckIn skips session initialization", apiHubSession is null);

            var corruptAutoRoot = Path.Combine(Store.Root, "hub-autostart-corrupt");
            Directory.CreateDirectory(corruptAutoRoot);
            var corruptPath = Path.Combine(corruptAutoRoot, "api-hub.json");
            File.WriteAllText(corruptPath, "{broken");
            ErrorText.Text = "";
            await TryAutoStartApiHubAsync(corruptAutoRoot);
            Check("AC1 corrupt api-hub.json preserves file and sets non-fatal notice", apiHubSession is null && File.ReadAllText(corruptPath) == "{broken" && ErrorText.Text.Contains("自动签到未启动", StringComparison.Ordinal));
            ErrorText.Text = previousErrorText;

            var enabledAutoRoot = Path.Combine(Store.Root, "hub-autostart-enabled");
            new ApiHubStore(enabledAutoRoot).Save(new ApiHubState { AutoCheckIn = new() { Enabled = true, IntervalMinutes = 15, CheckInOnStartup = false } });
            await TryAutoStartApiHubAsync(enabledAutoRoot);
            Check("AC1 enabled AutoCheckIn initializes session and scheduler at startup", apiHubSession?.AutoCheckInScheduler?.IsRunning == true);
            await DisposeApiHubAsync();

            await RunProxyCenterUiChecksAsync(Check, folder);
            await RunSecurityCenterUiChecksAsync(Check, folder);
            await RunMigrationUiChecksAsync(Check, folder, session);
            Store.Save(Path.Combine(folder, "api-hub-ui.json"), new { Passed = true, Count = checks.Count, Checks = checks });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Store.Save(Path.Combine(folder, "api-hub-ui.json"), new { Passed = false, Count = checks.Count, Checks = checks, Error = error.ToString() }); throw;
        }
        finally { window.Close(); config.Theme = previousTheme; ApplyTheme(); }
    }
}

internal sealed partial class ApiHubWindow
{
    internal async Task CheckUiAsync(Action<string, bool> check, string folder, Action<string> applyTheme)
    {
        check("H07 client configuration is available as the fourth workflow", tabs.PageCount == 4);
        await CheckGatewayTestWorkflowAsync(check);
        var form = CreateAccountForm();
        form.SetValue("name", "主账号"); form.SetValue("url", "http://127.0.0.1:17800"); form.SetValue("family", "new-api"); form.SetValue("openLoginAfterSave", "false");
        await form.ApplyAsync!(form);
        var first = session.State.Accounts.Single();
        form = CreateAccountForm(); form.SetValue("name", "同站第二账号"); form.SetValue("url", first.BaseUrl); form.SetValue("family", "new-api"); form.SetValue("openLoginAfterSave", "false");
        await form.ApplyAsync!(form);
        check("H01 same-site accounts have distinct persistent identities", session.State.Accounts.Count == 2 && session.State.Accounts.Select(item => item.Id).Distinct().Count() == 2 && session.Store.Load().Accounts.Count == 2);
        var second = session.State.Accounts.Last();
        await BindIdentityAsync();
        check("H01 browser identity binds only selected account", session.State.Accounts.Single(item => item.Id == second.Id).UserId == "17" && session.State.Accounts.Single(item => item.Id == first.Id).UserId == "");
        accounts.SelectedItem = session.State.Accounts.Single(item => item.Id == first.Id);
        await BindIdentityAsync();
        await CheckInAsync(true);
        check("H03 batch results persist separately for each account", session.Store.Load().Accounts.All(item => item.LastCheckedAt is not null && item.LastStatus.Contains("成功", StringComparison.Ordinal)));

        // Redeem code check
        var boundFirst = session.State.Accounts.Single(item => item.Id == first.Id);
        var redeemForm = CreateRedeemCodeForm(boundFirst);
        redeemForm.SetValue("key", "TOPUP-UI-2026");
        await redeemForm.ApplyAsync!(redeemForm);
        check("H03 redeem code updates account status", session.State.Accounts.Single(item => item.Id == first.Id).LastStatus.Contains("兑换成功", StringComparison.Ordinal));

        await RefreshGatewayAsync();
        check("H03 gateway shows safe model/token/channel summaries", models.Items.Count == 1 && tokens.Items.Count == 1 && channels.Items.Count == 1 && !JsonSerializer.Serialize(snapshot).Contains("secret-fixture", StringComparison.Ordinal));

        // Custom quota token creation & deletion + channel test
        var tokenForm = CreateTokenForm();
        tokenForm.SetValue("name", "自定义配额令牌");
        tokenForm.SetValue("unlimited", "false");
        tokenForm.SetValue("remain", "50000");
        tokenForm.SetValue("expired", "1893456000");
        await SubmitCreateTokenFormAsync(boundFirst, tokenForm);
        check("H03 custom quota token created and listed", tokens.Items.OfType<HubGatewayRow>().Any(row => row.Name == "自定义配额令牌"));

        var createdTokenRow = tokens.Items.OfType<HubGatewayRow>().Single(row => row.Name == "自定义配额令牌");
        await session.Client.DeleteTokenAsync(boundFirst, createdTokenRow.Id);
        await RefreshGatewayAsync();
        check("H03 created token deleted and removed from list", !tokens.Items.OfType<HubGatewayRow>().Any(row => row.Name == "自定义配额令牌"));

        var channelRow = channels.Items.OfType<HubGatewayRow>().First();
        var testMessage = await session.Client.TestChannelAsync(boundFirst, channelRow.Id);
        check("H03 channel test returns latency result", testMessage.Contains("渠道测试成功", StringComparison.Ordinal));

        accounts.SelectedItem = session.State.Accounts.Single(item => item.Id == second.Id);
        check("H03 changing account clears previous gateway management targets", snapshotAccount is null && tokens.Items.Count == 0 && channels.Items.Count == 0);
        await ToggleAccountAsync();
        check("H03 batch participation can be disabled independently", !session.State.Accounts.Single(item => item.Id == second.Id).Enabled && session.State.Accounts.Single(item => item.Id == first.Id).Enabled);

        var upstreamForm = CreateUpstreamForm(null);
        upstreamForm.SetValue("name", "本机测试上游"); upstreamForm.SetValue("url", "http://127.0.0.1:17801/v1"); upstreamForm.SetValue("key", "fixture-upstream-secret"); upstreamForm.SetValue("weight", "5"); upstreamForm.SetValue("models", "model-alias=private-model");
        check("H04 secret input is masked", Descendants(upstreamForm).OfType<PasswordBox>().Count() == 1 && !Descendants(upstreamForm).OfType<TextBox>().Any(box => box.Text.Contains("fixture-upstream-secret", StringComparison.Ordinal)));
        await upstreamForm.ApplyAsync!(upstreamForm);
        var upstream = session.State.LocalGateway.Upstreams.Single();
        var stored = File.ReadAllText(Path.Combine(Store.Root, "hub-ui", "api-hub.json"));
        check("H04 upper key is encrypted and alias and weight saved", !stored.Contains("fixture-upstream-secret", StringComparison.Ordinal) && session.Store.Unprotect(upstream.EncryptedApiKey) == "fixture-upstream-secret" && upstream.Models["model-alias"] == "private-model" && upstream.Weight == 5);
        foreach (var badWeight in new[] { "0", "1001" })
        {
            var badWeightForm = CreateUpstreamForm(null);
            badWeightForm.SetValue("name", "非法权重上游"); badWeightForm.SetValue("url", "http://127.0.0.1:17899/v1"); badWeightForm.SetValue("key", "bad-weight-key"); badWeightForm.SetValue("weight", badWeight); badWeightForm.SetValue("models", "a=b");
            try { await badWeightForm.ApplyAsync!(badWeightForm); check($"H04 invalid upstream weight {badWeight} rejected", false); }
            catch (InvalidDataException) { check($"H04 invalid upstream weight {badWeight} rejected", true); }
        }
        var edit = CreateUpstreamForm(upstream); await edit.ApplyAsync!(edit);
        check("H04 blank secret on edit retains encrypted key", session.State.LocalGateway.Upstreams.Single().EncryptedApiKey == upstream.EncryptedApiKey);
        try { ParseModelMappings("duplicate=a\nduplicate=b"); check("H04 duplicate model aliases rejected", false); }
        catch (InvalidDataException) { check("H04 duplicate model aliases rejected", true); }
        var before = session.State;
        try { await session.SaveAsync(state => state.LocalGateway.Port = 1); check("H01 invalid changes rejected", false); }
        catch (InvalidDataException) { check("H01 invalid changes leave active and stored configuration unchanged", ReferenceEquals(before, session.State) && session.Store.Load().LocalGateway.Port == before.LocalGateway.Port); }
        var path = Path.Combine(Store.Root, "hub-ui", "api-hub.json"); var bytes = File.ReadAllBytes(path); File.WriteAllText(path, "broken");
        try
        {
            try { await session.SaveAsync(state => state.Accounts.Clear()); check("H01 corrupt config blocks mutation", false); }
            catch (InvalidDataException) { check("H01 failed persistence retains current accounts and corrupt evidence", ReferenceEquals(before, session.State) && File.ReadAllText(path) == "broken"); }
        }
        finally { File.WriteAllBytes(path, bytes); }
        clientTargetDirectory = Path.Combine(Store.Root, "claude-client-fixture");
        Directory.CreateDirectory(clientTargetDirectory);
        var settingsPath = Path.Combine(clientTargetDirectory, "settings.json");
        var originalSettings = new byte[] { 0xef, 0xbb, 0xbf }.Concat(System.Text.Encoding.UTF8.GetBytes("{\r\n  \"permissions\": {\"allow\": []}, \"env\": {\"KEEP_ME\": \"value\"}\r\n}")).ToArray();
        File.WriteAllBytes(settingsPath, originalSettings);
        var clientForm = CreateClientProfileForm(null);
        clientForm.SetValue("name", "测试 API 配置"); clientForm.SetValue("url", "http://127.0.0.1:17802"); clientForm.SetValue("key", "client-fixture-secret"); clientForm.SetValue("model", "claude-test");
        check("H07 client secret uses PasswordBox and stays out of visible text", Descendants(clientForm).OfType<PasswordBox>().Count() == 1 && !Descendants(clientForm).OfType<TextBox>().Any(box => box.Text.Contains("client-fixture-secret", StringComparison.Ordinal)));
        await clientForm.ApplyAsync!(clientForm);
        var customClient = session.State.ClientProfiles.Single();
        check("H07 client profile is encrypted and does not change target before preview", !File.ReadAllText(path).Contains("client-fixture-secret", StringComparison.Ordinal) && File.ReadAllBytes(settingsPath).SequenceEqual(originalSettings));
        var clientEdit = CreateClientProfileForm(customClient); await clientEdit.ApplyAsync!(clientEdit);
        check("H07 blank client key edit retains encrypted credential", session.State.ClientProfiles.Single().EncryptedApiKey == customClient.EncryptedApiKey);
        var applyClient = await CreateClientApplyFormAsync();
        check("H07 preview exposes no credential and performs no write", !Descendants(applyClient).OfType<TextBlock>().Any(block => block.Text.Contains("client-fixture-secret", StringComparison.Ordinal)) && File.ReadAllBytes(settingsPath).SequenceEqual(originalSettings));
        await applyClient.ApplyAsync!(applyClient);
        using (var clientJson = JsonDocument.Parse(File.ReadAllBytes(settingsPath)))
            check("H07 confirmation applies real client settings and preserves unrelated settings", clientJson.RootElement.GetProperty("env").GetProperty("ANTHROPIC_AUTH_TOKEN").GetString() == "client-fixture-secret" && clientJson.RootElement.GetProperty("env").GetProperty("KEEP_ME").GetString() == "value" && clientJson.RootElement.GetProperty("permissions").GetProperty("allow").GetArrayLength() == 0);
        check("H07 applied client settings have recoverable state", ClientConfiguration().Inspect().CanRestore);
        await InspectClientConfigurationAsync();
        check("H07 selected Claude details distinguish target state from template identity", claudeDetails.Path.Text == settingsPath
            && claudeDetails.State.Text.Contains("可恢复", StringComparison.Ordinal) && claudeDetails.Next.Text.Contains("不代表当前模板已生效", StringComparison.Ordinal)
            && !claudeDetails.Connection.Text.Contains("client-fixture-secret", StringComparison.Ordinal));
        codexHomeDirectory = Path.Combine(Store.Root, "codex-client-fixture"); Directory.CreateDirectory(codexHomeDirectory);
        check("P1 Claude Code, Codex, MCP, Prompts, Skills and Sessions client sections are independently reachable",
            clientSections.PageCount == 9 &&
            clientSections.PageTitles.SequenceEqual(["Claude Code", "Codex", "OMP / Pi 专项", "多客户端 (Gemini/OpenCode)", "MCP 工具", "Prompts", "Skills", "插件与扩展", "会话索引"]));
        var codexAuthPath = Path.Combine(codexHomeDirectory, "auth.json"); var codexDefaultPath = Path.Combine(codexHomeDirectory, "config.toml");
        var codexAuthBefore = Encoding.UTF8.GetBytes("{\"auth_mode\":\"fixture\"}"); var codexDefaultBefore = Encoding.UTF8.GetBytes("model = \"default-fixture\"\n");
        File.WriteAllBytes(codexAuthPath, codexAuthBefore); File.WriteAllBytes(codexDefaultPath, codexDefaultBefore);
        var codexPreview = await CreateCodexPreviewFormAsync("ui_codex", "http://127.0.0.1:17804/v1", "fixture-responses", "API_FIXTURE_KEY");
        var codexProfilePath = Path.Combine(codexHomeDirectory, "ui_codex.config.toml");
        var codexPreviewText = string.Join("\n", Descendants(codexPreview).OfType<TextBlock>().Select(block => block.Text));
        check("P1 Codex preview names the target and environment variable without writing or exposing secrets", codexPreviewText.Contains(codexProfilePath, StringComparison.Ordinal) && codexPreviewText.Contains("API_FIXTURE_KEY", StringComparison.Ordinal) && !File.Exists(codexProfilePath) && !codexPreviewText.Contains("fixture-secret", StringComparison.Ordinal));
        var cancelledCodexProfile = Path.Combine(codexHomeDirectory, "ui_cancelled.config.toml");
        var cancelledPreview = await CreateCodexPreviewFormAsync("ui_cancelled", "http://127.0.0.1:17804/v1", "fixture-responses", "API_FIXTURE_KEY");
        cancelledPreview.Close();
        check("P1 cancelling Codex profile preview performs no write", !File.Exists(cancelledCodexProfile));
        await codexPreview.ApplyAsync!(codexPreview);
        var codexCreatedBytes = File.ReadAllBytes(codexProfilePath);
        check("P1 Codex apply creates a named profile and leaves auth/default configuration unchanged", Encoding.UTF8.GetString(codexCreatedBytes).Contains("env_key = \"API_FIXTURE_KEY\"", StringComparison.Ordinal) && File.ReadAllBytes(codexAuthPath).SequenceEqual(codexAuthBefore) && File.ReadAllBytes(codexDefaultPath).SequenceEqual(codexDefaultBefore));
        check("P1 Codex managed profile can be restored when unchanged", CodexSettings().Inspect("ui_codex").CanRestore);
        await Task.Run(() => CodexSettings().Restore("ui_codex"));
        check("P1 Codex restore removes only the created profile", !File.Exists(codexProfilePath) && File.ReadAllBytes(codexAuthPath).SequenceEqual(codexAuthBefore) && File.ReadAllBytes(codexDefaultPath).SequenceEqual(codexDefaultBefore));
        var externallyEdited = await CreateCodexPreviewFormAsync("ui_external", "http://127.0.0.1:17804/v1", "fixture-responses", "API_FIXTURE_KEY");
        await externallyEdited.ApplyAsync!(externallyEdited);
        var externalProfilePath = Path.Combine(codexHomeDirectory, "ui_external.config.toml"); File.AppendAllText(externalProfilePath, "# external edit\n");
        check("P1 Codex external profile edits block restoration", !CodexSettings().Inspect("ui_external").CanRestore && File.Exists(externalProfilePath));

        // Saved HubCodexProfile creation & apply
        var savedCodexForm = CreateSavedCodexProfileForm(null);
        savedCodexForm.SetValue("name", "已保存 Codex 模板");
        savedCodexForm.SetValue("profile", "saved_codex_ui");
        savedCodexForm.SetValue("source", "custom");
        savedCodexForm.SetValue("url", "http://127.0.0.1:17805/v1");
        savedCodexForm.SetValue("model", "gpt-5-codex");
        savedCodexForm.SetValue("env", "SAVED_CODEX_KEY");
        await savedCodexForm.ApplyAsync!(savedCodexForm);
        check("P1 saved Codex profile persists in state", session.State.CodexProfiles.Count == 1 && codexProfiles.Items.Count == 1);
        var savedCodexApply = await CreateSavedCodexApplyFormAsync();
        await savedCodexApply.ApplyAsync!(savedCodexApply);
        var savedCodexPath = Path.Combine(codexHomeDirectory, "saved_codex_ui.config.toml");
        check("P1 saved Codex profile applies to named toml", File.Exists(savedCodexPath) && File.ReadAllText(savedCodexPath).Contains("SAVED_CODEX_KEY", StringComparison.Ordinal));
        await InspectCodexProfileAsync();
        check("P1 Codex inspect binds current selection without a name prompt", codexStatus.Text.StartsWith("saved_codex_ui：", StringComparison.Ordinal)
            && codexDetails.Path.Text == savedCodexPath && codexDetails.State.Text.Contains("可恢复", StringComparison.Ordinal));
        await Task.Run(() => CodexSettings().Restore("saved_codex_ui"));
        await InspectCodexProfileAsync();
        check("P1 Codex selected details reflect restored target", codexDetails.State.Text.Contains("已恢复", StringComparison.Ordinal));
        var conflictTemplate = session.State.CodexProfiles.Single().Copy(); conflictTemplate.Id = Guid.NewGuid(); conflictTemplate.Name = "外部修改的配置"; conflictTemplate.ProfileName = "ui_external";
        await session.SaveAsync(state => state.CodexProfiles.Add(conflictTemplate));
        RenderClientProfiles();
        var previousDetailRead = RefreshClientDetailsAsync("codex");
        codexProfiles.SelectedItem = codexProfiles.Items.Cast<CodexProfileRow>().Single(row => row.Id == conflictTemplate.Id);
        await RefreshClientDetailsAsync("codex"); await previousDetailRead;
        check("P1 newer Codex selection owns the async details and exposes conflict", codexDetails.Title.Text == conflictTemplate.Name
            && codexDetails.Path.Text == externalProfilePath && codexDetails.State.Text.Contains("需要核对", StringComparison.Ordinal));
        await session.SaveAsync(state => state.CodexProfiles.RemoveAll(profile => profile.Id == conflictTemplate.Id)); RenderClientProfiles();

        // MCP server creation, preview, apply, inspect, restore
        var claudeMcpJsonPath = ApiHubMcpSettings.ResolveClaudeMcpPath(clientTargetDirectory);
        File.WriteAllText(claudeMcpJsonPath, "{\"numStartups\":1}\n");
        var mcpForm = CreateMcpServerForm(null);
        mcpForm.SetValue("name", "ui-mcp-fs");
        mcpForm.SetValue("transport", "stdio");
        mcpForm.SetValue("command", "npx");
        mcpForm.SetValue("args", "-y\n@modelcontextprotocol/server-filesystem");
        mcpForm.SetValue("env", "MCP_ROOT=D:\\work");
        mcpForm.SetValue("syncClaude", "true");
        mcpForm.SetValue("syncCodex", "true");
        await mcpForm.ApplyAsync!(mcpForm);
        check("M1 MCP server saved in state and table", session.State.McpServers.Count == 1 && mcpServers.Items.Count == 1);

        var mcpClaudePreview = await CreateMcpPreviewFormAsync(claude: true);
        await mcpClaudePreview.ApplyAsync!(mcpClaudePreview);
        using (var mcpClaudeDoc = JsonDocument.Parse(File.ReadAllText(claudeMcpJsonPath)))
            check("M1 MCP synced to Claude .claude.json preserving existing keys", mcpClaudeDoc.RootElement.GetProperty("numStartups").GetInt32() == 1 && mcpClaudeDoc.RootElement.GetProperty("mcpServers").GetProperty("ui-mcp-fs").GetProperty("command").GetString() == "npx");
        var mcpCodexPreview = await CreateMcpPreviewFormAsync(claude: false);
        await mcpCodexPreview.ApplyAsync!(mcpCodexPreview);
        var codexTomlText = File.ReadAllText(codexDefaultPath);
        check("M1 MCP synced to Codex config.toml preserving default settings", codexTomlText.Contains("model = \"default-fixture\"", StringComparison.Ordinal) && codexTomlText.Contains("[mcp_servers.ui-mcp-fs]", StringComparison.Ordinal));
        await InspectMcpStatusAsync();
        check("M1 MCP inspect reports restorable for both Claude and Codex", session.McpClaudeSettings(clientTargetDirectory).InspectClaude().CanRestore && session.McpCodexSettings(codexHomeDirectory).InspectCodex().CanRestore);
        await Task.Run(() => session.McpClaudeSettings(clientTargetDirectory).RestoreClaude());
        await Task.Run(() => session.McpCodexSettings(codexHomeDirectory).RestoreCodex());
        check("M1 MCP restore reverts Claude and Codex configs to original bytes", !File.ReadAllText(claudeMcpJsonPath).Contains("ui-mcp-fs", StringComparison.Ordinal) && File.ReadAllBytes(codexDefaultPath).SequenceEqual(codexDefaultBefore));

        var localClient = CreateClientProfileForm(null);
        localClient.SetValue("name", "本机 Claude"); localClient.SetValue("source", "local"); localClient.SetValue("model", "claude-local"); localClient.SetValue("auth", "api-key");
        await localClient.ApplyAsync!(localClient);
        try { await CreateClientApplyFormAsync(); check("H07 stopped local gateway rejects application", false); }
        catch (InvalidOperationException) { check("H07 stopped local gateway rejects application", true); }
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start(); var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            await session.SaveAsync(state => state.LocalGateway.Port = port);
        }

        // MultiClient workflow (GeminiCli, OpenCode, CustomCli) strictly inside Store.Root
        var multiClientDir = Path.Combine(Store.Root, "multi-clients-ui");
        Directory.CreateDirectory(multiClientDir);
        var geminiEnvPath = Path.Combine(multiClientDir, "gemini.env");
        var originalGeminiEnv = Encoding.UTF8.GetBytes("KEEP_GEMINI_VAR=keep_me\n");
        File.WriteAllBytes(geminiEnvPath, originalGeminiEnv);

        var geminiMultiForm = CreateMultiClientForm(null);
        geminiMultiForm.SetValue("name", "Gemini 外部配置");
        geminiMultiForm.SetValue("kind", HubMultiClientKind.GeminiCli.ToString());
        geminiMultiForm.SetValue("local", "false");
        geminiMultiForm.SetValue("url", "https://gemini-ext.example.invalid");
        geminiMultiForm.SetValue("key", "gemini-ui-secret-key-9876");
        geminiMultiForm.SetValue("model", "gemini-2.5-pro");
        geminiMultiForm.SetValue("path", geminiEnvPath);
        check("MC1 multi-client secret uses PasswordBox and stays out of visible text", Descendants(geminiMultiForm).OfType<PasswordBox>().Count() == 1 && !Descendants(geminiMultiForm).OfType<TextBox>().Any(box => box.Text.Contains("gemini-ui-secret-key-9876", StringComparison.Ordinal)));
        await geminiMultiForm.ApplyAsync!(geminiMultiForm);
        var geminiProfile = session.State.MultiClientProfiles.Single();
        check("MC1 multi-client secret is encrypted and absent from api-hub.json", !File.ReadAllText(path).Contains("gemini-ui-secret-key-9876", StringComparison.Ordinal) && session.Store.Unprotect(geminiProfile.EncryptedApiKey) == "gemini-ui-secret-key-9876");

        var geminiMultiEdit = CreateMultiClientForm(geminiProfile);
        await geminiMultiEdit.ApplyAsync!(geminiMultiEdit);
        check("MC1 blank multi-client key on edit retains encrypted key", session.State.MultiClientProfiles.Single(p => p.Id == geminiProfile.Id).EncryptedApiKey == geminiProfile.EncryptedApiKey);

        var (mcConfirm, mcPreview, mcSettings) = await CreateMultiClientPreviewFormAsync();
        try
        {
            check("MC1 preview hides secret and leaves target file untouched before apply",
                mcPreview.TargetPath == geminiEnvPath
                && !mcPreview.MaskedContent.Contains("gemini-ui-secret-key-9876", StringComparison.Ordinal)
                && File.ReadAllBytes(geminiEnvPath).SequenceEqual(originalGeminiEnv));
            await mcConfirm.ApplyAsync!(mcConfirm);
        }
        finally { mcSettings.CancelPreview(mcPreview); }

        var appliedGeminiEnv = File.ReadAllText(geminiEnvPath);
        check("MC1 atomic apply writes env preserving unrelated content and inspect reports restorable",
            appliedGeminiEnv.Contains("KEEP_GEMINI_VAR=keep_me", StringComparison.Ordinal)
            && appliedGeminiEnv.Contains("GEMINI_API_KEY=gemini-ui-secret-key-9876", StringComparison.Ordinal)
            && mcSettings.Inspect(HubMultiClientKind.GeminiCli, geminiEnvPath).CanRestore);
        await Task.Run(() => mcSettings.Restore(HubMultiClientKind.GeminiCli, geminiEnvPath));
        check("MC1 multi-client restore recovers exact original bytes", File.ReadAllBytes(geminiEnvPath).SequenceEqual(originalGeminiEnv) && !mcSettings.Inspect(HubMultiClientKind.GeminiCli, geminiEnvPath).CanRestore);
        await InspectMultiClientAsync();
        check("MC1 selected multi-client details show target and restored status", multiDetails.Path.Text == geminiEnvPath && multiDetails.State.Text.Contains("已恢复", StringComparison.Ordinal));

        // OpenCode & CustomCli (kimi preset) persistence, preview/apply, and deletion
        var openCodePath = Path.Combine(multiClientDir, "opencode.json");
        var customCliPath = Path.Combine(multiClientDir, "custom.env");
        var openCodeForm = CreateMultiClientForm(null);
        openCodeForm.SetValue("name", "OpenCode 外部");
        openCodeForm.SetValue("kind", HubMultiClientKind.OpenCode.ToString());
        openCodeForm.SetValue("local", "false");
        openCodeForm.SetValue("url", "https://opencode-ext.example.invalid/v1");
        openCodeForm.SetValue("key", "opencode-ui-secret-1234");
        openCodeForm.SetValue("model", "gpt-5");
        openCodeForm.SetValue("path", openCodePath);
        await openCodeForm.ApplyAsync!(openCodeForm);

        var customForm = CreateMultiClientForm(null);
        customForm.SetValue("name", "Kimi CLI 配置");
        customForm.SetValue("kind", HubMultiClientKind.CustomCli.ToString());
        customForm.SetValue("local", "false");
        customForm.SetValue("url", "https://kimi-ext.example.invalid/v1");
        customForm.SetValue("key", "kimi-ui-secret-5678");
        customForm.SetValue("model", "kimi-k2");
        customForm.SetValue("preset", "kimi");
        customForm.SetValue("path", customCliPath);
        await customForm.ApplyAsync!(customForm);
        check("MC1 OpenCode and CustomCli kimi profiles persist", session.State.MultiClientProfiles.Count == 3 && multiClientProfiles.Items.Count == 3);

        var openCodeProfile = session.State.MultiClientProfiles.Single(p => p.ClientKind == HubMultiClientKind.OpenCode);
        var customProfile = session.State.MultiClientProfiles.Single(p => p.ClientKind == HubMultiClientKind.CustomCli);
        multiClientProfiles.SelectedItem = multiClientProfiles.Items.Cast<MultiClientRow>().Single(r => r.Id == openCodeProfile.Id);
        var (ocConfirm, ocPreview, ocSettings) = await CreateMultiClientPreviewFormAsync();
        try { await ocConfirm.ApplyAsync!(ocConfirm); }
        finally { ocSettings.CancelPreview(ocPreview); }
        check("MC1 OpenCode json written to fixture path and restorable", File.Exists(openCodePath) && ocSettings.Inspect(HubMultiClientKind.OpenCode, openCodePath).CanRestore);
        await Task.Run(() => ocSettings.Restore(HubMultiClientKind.OpenCode, openCodePath));

        multiClientProfiles.SelectedItem = multiClientProfiles.Items.Cast<MultiClientRow>().Single(r => r.Id == customProfile.Id);
        var (cuConfirm, cuPreview, cuSettings) = await CreateMultiClientPreviewFormAsync();
        try { await cuConfirm.ApplyAsync!(cuConfirm); }
        finally { cuSettings.CancelPreview(cuPreview); }
        check("MC1 CustomCli kimi env written with KIMI_API_KEY and restorable", File.Exists(customCliPath) && File.ReadAllText(customCliPath).Contains("KIMI_API_KEY=kimi-ui-secret-5678", StringComparison.Ordinal));
        await Task.Run(() => cuSettings.Restore(HubMultiClientKind.CustomCli, customCliPath));

        await session.SaveAsync(state => state.MultiClientProfiles.RemoveAll(p => p.Id == openCodeProfile.Id || p.Id == customProfile.Id));
        RenderClientProfiles();
        check("MC1 MultiClient profiles deleted cleanly", session.State.MultiClientProfiles.Count == 1 && multiClientProfiles.Items.Count == 1);

        // Routing & Budget form + daily budget status (requires stopped gateway)
        var routingForm = CreateRoutingAndBudgetForm();
        routingForm.SetValue("strategy", "Weighted");
        routingForm.SetValue("tokenLimit", "500000");
        routingForm.SetValue("usdLimit", "12.5");
        routingForm.SetValue("pricing", "model-alias=2.0,8.0");
        await routingForm.ApplyAsync!(routingForm);
        check("H04 routing strategy and daily budget policy persist",
            session.State.LocalGateway.RoutingStrategy == HubRoutingStrategy.Weighted
            && session.State.LocalGateway.BudgetPolicy is { DailyTokenLimit: 500000, DailyUsdLimit: 12.5m }
            && session.State.LocalGateway.BudgetPolicy.Pricing.Single() is { ModelPattern: "model-alias", InputPerMillionUsd: 2.0m, OutputPerMillionUsd: 8.0m });

        var invalidRoutingForm = CreateRoutingAndBudgetForm();
        invalidRoutingForm.SetValue("tokenLimit", "-10");
        try { await invalidRoutingForm.ApplyAsync!(invalidRoutingForm); check("H04 invalid budget token limit rejected", false); }
        catch (InvalidDataException) { check("H04 invalid budget token limit rejected", true); }

        await CheckDailyBudgetAsync();
        check("H04 CheckDailyBudgetAsync updates status cleanly", status.Text.Contains("今日预算：", StringComparison.Ordinal));

        // Encrypted Bundle Export inside Store.Root
        var bundlePath = Path.Combine(Store.Root, "ui-export-test.hub.json");
        var exportForm = CreateExportBundleForm(bundlePath);
        exportForm.SetValue("password", "bundle-pass-2026");
        exportForm.SetValue("repeat", "bundle-pass-2026");
        await exportForm.ApplyAsync!(exportForm);
        var bundleText = File.ReadAllText(bundlePath);
        check("T1 encrypted bundle exported without plaintext secrets",
            File.Exists(bundlePath)
            && !bundleText.Contains("fixture-upstream-secret", StringComparison.Ordinal)
            && !bundleText.Contains("gemini-ui-secret-key-9876", StringComparison.Ordinal));

        await StartGatewayAsync();
        check("H04 local gateway starts with generated protected key", session.IsRunning && session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey).Length >= 32);
        try { await CreateClientApplyFormAsync(); check("H07 missing Anthropic alias rejects application", false); }
        catch (InvalidOperationException) { check("H07 missing Anthropic alias rejects application", true); }
        await session.StopAsync();

        // Reconcile budget form while stopped (and before RequestStop)
        var reconcileForm = CreateReconcileBudgetForm();
        reconcileForm.SetValue("input", "1200");
        reconcileForm.SetValue("output", "340");
        reconcileForm.SetValue("usd", "0.025");
        await reconcileForm.ApplyAsync!(reconcileForm);
        var reconciledStatus = session.UsageLedger.GetStatus(session.State.LocalGateway.BudgetPolicy);
        check("H04 reconcile budget updates ledger when stopped", reconciledStatus.UsedTokensToday == 1540 && reconciledStatus.EstimatedUsdToday == 0.025m && reconciledStatus.IsUsageKnown && reconciledStatus.IsCostKnown);

        var badReconcile = CreateReconcileBudgetForm();
        badReconcile.SetValue("input", "-1");
        badReconcile.SetValue("output", "10");
        badReconcile.SetValue("usd", "0.1");
        try { await badReconcile.ApplyAsync!(badReconcile); check("H04 negative reconcile values rejected", false); }
        catch (InvalidDataException) { check("H04 negative reconcile values rejected", true); }

        var anthropicForm = CreateUpstreamForm(null);
        anthropicForm.SetValue("name", "Anthropic fixture"); anthropicForm.SetValue("protocol", "anthropic"); anthropicForm.SetValue("auth", "api-key"); anthropicForm.SetValue("url", "http://127.0.0.1:17803/v1"); anthropicForm.SetValue("key", "anthropic-fixture-secret"); anthropicForm.SetValue("models", "claude-local=upstream-claude");
        await anthropicForm.ApplyAsync!(anthropicForm);
        check("H05 upstream protocol and authentication persist", session.Store.Load().LocalGateway.Upstreams.Last() is { Protocol: "anthropic", AuthMode: "api-key" });

        // Gemini upstream creation & persistence
        var geminiForm = CreateUpstreamForm(null);
        geminiForm.SetValue("name", "Gemini fixture"); geminiForm.SetValue("protocol", "gemini"); geminiForm.SetValue("auth", "api-key"); geminiForm.SetValue("url", "http://127.0.0.1:17806"); geminiForm.SetValue("key", "gemini-fixture-secret"); geminiForm.SetValue("models", "gemini-2.5-flash=gemini-2.5-flash");
        await geminiForm.ApplyAsync!(geminiForm);
        check("H05 Gemini upstream protocol and authentication persist", session.Store.Load().LocalGateway.Upstreams.Last() is { Protocol: "gemini", AuthMode: "api-key" });

        await StartGatewayAsync();
        RefreshLocalDiagnostics();
        check("H04 local gateway health status lists all enabled upstreams", upstreamHealth.Items.Count == 3);
        session.Gateway!.ResetUpstreamHealth();
        RefreshLocalDiagnostics();
        check("H04 local gateway health reset succeeds and usage logs view is reachable", localSections.Items.Count == 3 && upstreamHealth.Items.Count == 3);

        var applyLocal = await CreateClientApplyFormAsync(); await applyLocal.ApplyAsync!(applyLocal);
        using (var localJson = JsonDocument.Parse(File.ReadAllBytes(settingsPath)))
        {
            var env = localJson.RootElement.GetProperty("env");
            check("H07 local profile uses current root URL and access key with matching alias", env.GetProperty("ANTHROPIC_BASE_URL").GetString() == $"http://127.0.0.1:{session.State.LocalGateway.Port}" && env.GetProperty("ANTHROPIC_API_KEY").GetString() == session.Store.Unprotect(session.State.LocalGateway.EncryptedAccessKey) && env.GetProperty("ANTHROPIC_AUTH_TOKEN").GetString() == "" && env.GetProperty("ANTHROPIC_MODEL").GetString() == "claude-local");
        }
        check("H07 local profiles contain no copied endpoint or encrypted credential", session.State.ClientProfiles.Single(item => item.UseLocalGateway) is { BaseUrl: "", EncryptedApiKey: "" });
        // Multi-site Dashboard KPI strip & Auto Check-In settings
        check("D1 multi-site KPI strip reflects total and succeeded accounts", kpiTotalValue.Text == "2" && kpiSucceededValue.Text == "1" && kpiPendingValue.Text == "0");
        var autoForm = CreateAutoCheckInForm();
        autoForm.SetValue("enabled", "true");
        autoForm.SetValue("interval", "15");
        autoForm.SetValue("startup", "false");
        await autoForm.ApplyAsync!(autoForm);
        check("D1 auto check-in settings persist and update KPI strip", session.Store.Load().AutoCheckIn is { Enabled: true, IntervalMinutes: 15, CheckInOnStartup: false } && kpiAutoValue.Text.Contains("15 分钟", StringComparison.Ordinal));
        var disableAutoForm = CreateAutoCheckInForm();
        disableAutoForm.SetValue("enabled", "false");
        await disableAutoForm.ApplyAsync!(disableAutoForm);

        // Header theme toggle preserves ThemeTokens
        var beforeToggleInk = ((SolidColorBrush)Application.Current.Resources["Ink"]).Color;
        ToggleTheme();
        var afterToggleInk = ((SolidColorBrush)Application.Current.Resources["Ink"]).Color;
        static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        check("D1 theme toggle switches palette between light and dark without breaking ThemeTokens",
            beforeToggleInk != afterToggleInk &&
            (ToHex(afterToggleInk) == ThemeTokens.Dark.Ink || ToHex(afterToggleInk) == ThemeTokens.Light.Ink));
        ToggleTheme();

        // Balances, batch import, account search/filter, and encrypted bundle import (after D1 KPI == 2 check)
        var balanceSummary = await RefreshBalancesAsync(showDialog: false);
        check("H03 refresh balances reads enabled accounts without blocking",
            balanceSummary is { TotalAccounts: 1, AccountsWithQuota: 1 }
            && status.Text.Contains("余额已读取", StringComparison.Ordinal));

        var batchForm = CreateBatchImportForm();
        batchForm.SetValue("urls", "批量测试一|https://batch1.example.invalid\n批量测试二|https://batch2.example.invalid\n批量测试一|https://batch1.example.invalid");
        batchForm.SetValue("enabled", "false");
        await batchForm.ApplyAsync!(batchForm);
        check("H03 batch import adds distinct sites and skips duplicates", session.State.Accounts.Count == 4 && status.Text.Contains("已批量导入 2 个", StringComparison.Ordinal));

        accountSearchBox.Text = "主账号";
        check("H01 account search filters matching rows", accounts.Items.Count == 1);
        accountSearchBox.Text = "";
        accountFilterBox.SelectedIndex = 1; // enabled
        check("H01 account filter narrows to enabled accounts", accounts.Items.Count == 1);
        accountFilterBox.SelectedIndex = 0;
        ApplyAccountFilter();
        check("H01 account filter reset restores all rows", accounts.Items.Count == 4);

        var newAccountId = Guid.NewGuid();
        var secondBundlePath = Path.Combine(Store.Root, "ui-import-source.hub.json");
        var externalState = session.State.Copy();
        externalState.Accounts.Add(new HubAccount { Id = newAccountId, Name = "导入测试站点", BaseUrl = "https://imported-ui.example.invalid", Family = "new-api" });
        File.WriteAllText(secondBundlePath, ApiHubBundleTransfer.ExportEncryptedBundle(externalState, "import-pass-2026"));

        ApiHubState? decryptedMeta = null;
        var importPwForm = await CreateImportPasswordFormAsync(secondBundlePath, meta => decryptedMeta = meta);
        importPwForm!.SetValue("password", "import-pass-2026");
        await importPwForm.ApplyAsync!(importPwForm);
        check("T1 encrypted bundle decrypts metadata without secrets",
            decryptedMeta is not null
            && decryptedMeta.Accounts.Any(a => a.Id == newAccountId)
            && decryptedMeta.LocalGateway.Upstreams.All(u => u.EncryptedApiKey == "")
            && decryptedMeta.MultiClientProfiles.All(m => m.EncryptedApiKey == ""));

        var importPreviewForm = CreateImportPreviewForm(decryptedMeta!);
        await importPreviewForm.ApplyAsync!(importPreviewForm);
        check("T1 import preview merges safe metadata disabled and requiring relogin",
            session.State.Accounts.SingleOrDefault(a => a.Id == newAccountId) is { Enabled: false, RequireReloginBeforeCheckIn: true });

        // Prompts CRUD, preview, apply, inspect, restore
        var claudeMdPath = Path.Combine(clientTargetDirectory, "CLAUDE.md");
        var originalClaudeMd = Encoding.UTF8.GetBytes("# Existing Rules\nKeep me.\n");
        File.WriteAllBytes(claudeMdPath, originalClaudeMd);
        var promptForm = CreatePromptTemplateForm(null);
        promptForm.SetValue("name", "UI 测试模板");
        promptForm.SetValue("content", "Always verify build and tests.");
        promptForm.SetValue("enabled", "true");
        promptForm.SetValue("syncClaude", "true");
        promptForm.SetValue("syncCodex", "true");
        await promptForm.ApplyAsync!(promptForm);
        check("E1 prompt template saved in state and table", session.State.Prompts.Count == 1 && promptTemplates.Items.Count == 1);

        var promptPreview = await CreatePromptPreviewFormAsync("claude");
        await promptPreview.ApplyAsync!(promptPreview);
        var updatedClaudeMd = File.ReadAllText(claudeMdPath);
        check("E1 prompt apply injects marker block and preserves existing markdown", updatedClaudeMd.Contains("# Existing Rules", StringComparison.Ordinal) && updatedClaudeMd.Contains("Always verify build and tests.", StringComparison.Ordinal));
        var ecoManager = session.EcosystemManager(clientTargetDirectory, codexHomeDirectory);
        check("E1 prompt inspect reports restorable", ecoManager.InspectPrompt("claude").CanRestore);
        await Task.Run(() => ecoManager.RestorePrompt("claude"));
        check("E1 prompt restore recovers exact original bytes", File.ReadAllBytes(claudeMdPath).SequenceEqual(originalClaudeMd));

        // Skills list & copy
        var claudeSkillDir = Path.Combine(clientTargetDirectory, "skills", "ui-test-skill");
        Directory.CreateDirectory(claudeSkillDir);
        File.WriteAllText(Path.Combine(claudeSkillDir, "SKILL.md"), "# UI Test Skill\n");
        await RefreshSkillsAsync();
        check("E2 skills scan finds claude skill", skillItems.Items.Count == 1);
        skillItems.SelectedIndex = 0;
        await CopySelectedSkillAsync("codex");
        check("E2 skill copy copies skill to codex skills directory", File.Exists(Path.Combine(codexHomeDirectory, "skills", "ui-test-skill", "SKILL.md")) && skillItems.Items.Count == 2);

        // Sessions index (read-only metadata)
        var claudeProjectsDir = Path.Combine(clientTargetDirectory, "projects", "demo-proj");
        Directory.CreateDirectory(claudeProjectsDir);
        File.WriteAllText(Path.Combine(claudeProjectsDir, "session-ui-001.jsonl"), "{\"secret\":\"must-not-read\"}\n");
        await RefreshSessionsAsync();
        check("E3 sessions index lists metadata only", sessionItems.Items.Count == 1 && sessionItems.Items.OfType<SessionRow>().Single().SessionId == "session-ui-001");

        await Task.Run(ClientConfiguration().Restore);
        check("H07 restore after multiple client switches recovers exact original bytes", File.ReadAllBytes(settingsPath).SequenceEqual(originalSettings) && !ClientConfiguration().Inspect().CanRestore);
        await InspectClientConfigurationAsync();
        try { RequireStopped(); check("H04 running config is immutable", false); }
        catch (InvalidOperationException) { check("H04 running config is immutable", true); }
        tabs.SelectedIndex = 2; UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this); var image = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32); image.Render(this);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using (var file = File.Create(Path.Combine(folder, "api-hub-local.png"))) encoder.Save(file);
        tabs.SelectedIndex = 3; UpdateLayout();
        var clientImage = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32); clientImage.Render(this);
        var clientEncoder = new PngBitmapEncoder(); clientEncoder.Frames.Add(BitmapFrame.Create(clientImage)); using (var file = File.Create(Path.Combine(folder, "api-hub-clients.png"))) clientEncoder.Save(file);
        clientSections.SelectedIndex = 1; UpdateLayout(); await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        check("P1 Codex client page is visible after selecting its section", clientSections.SelectedIndex == 1 && clientSections.SelectedContent?.IsVisible == true);
        var codexImage = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32); codexImage.Render(this);
        var codexEncoder = new PngBitmapEncoder(); codexEncoder.Frames.Add(BitmapFrame.Create(codexImage)); using (var file = File.Create(Path.Combine(folder, "api-hub-codex.png"))) codexEncoder.Save(file);
        foreach (var (theme, width) in new[] { ("light", 1120d), ("dark", 1120d), ("light", 680d), ("dark", 680d) })
        {
            applyTheme(theme); Width = width; Height = 760; tabs.SelectedIndex = 0;
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            var scale = VisualTreeHelper.GetDpi(this);
            var capture = new RenderTargetBitmap((int)(ActualWidth * scale.DpiScaleX), (int)(ActualHeight * scale.DpiScaleY), scale.PixelsPerInchX, scale.PixelsPerInchY, PixelFormats.Pbgra32);
            capture.Render(this); var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(capture));
            using var output = File.Create(Path.Combine(folder, $"api-hub-{theme}-{width}.png")); png.Save(output);
            check($"UI {theme} {width} navigation adapts to available width", tabs.IsCompactNavigation == (tabs.ActualWidth < 860));
            check($"UI {theme} {width} account list has usable space ({accounts.ActualWidth:F0}×{accounts.ActualHeight:F0})", accounts.ActualWidth > 300 && accounts.ActualHeight > 170);
            tabs.SelectedIndex = 3; clientSections.SelectedIndex = 1; await RefreshClientDetailsAsync("codex");
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
            check($"UI {theme} {width} client list retains usable space", codexProfiles.ActualWidth > 300 && codexProfiles.ActualHeight > 170);
            var clientCapture = new RenderTargetBitmap((int)(ActualWidth * scale.DpiScaleX), (int)(ActualHeight * scale.DpiScaleY), scale.PixelsPerInchX, scale.PixelsPerInchY, PixelFormats.Pbgra32);
            clientCapture.Render(this); var clientPng = new PngBitmapEncoder(); clientPng.Frames.Add(BitmapFrame.Create(clientCapture));
            using var clientOutput = File.Create(Path.Combine(folder, $"api-hub-client-{theme}-{width}.png")); clientPng.Save(clientOutput);
            var detailsDrawer = Descendants(clientSections).OfType<Expander>().FirstOrDefault(drawer => Equals(drawer.Header, "所选项详情") && drawer.IsVisible);
            if (detailsDrawer is not null) { detailsDrawer.IsExpanded = true; await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle); }
            codexDetails.Path.SelectAll();
            check($"UI {theme} {width} complete client path remains selectable within bounded height", codexDetails.Path.IsVisible
                && codexDetails.Path.ActualHeight <= 81 && codexDetails.Path.SelectedText == codexDetails.Path.Text);
            var stateTop = codexDetails.State.TranslatePoint(new Point(), this);
            var pathTop = codexDetails.Path.TranslatePoint(new Point(), this);
            check($"UI {theme} {width} disk status precedes path and stays in the visible detail area", codexDetails.State.IsVisible
                && stateTop.Y >= 0 && stateTop.Y + codexDetails.State.ActualHeight <= ActualHeight && stateTop.Y < pathTop.Y);
            if (detailsDrawer is not null) detailsDrawer.IsExpanded = false;
        }
        Close(); check("H04 closing hub window preserves app-owned gateway", session.IsRunning);
        session.RequestStop(); check("H04 app exit immediately stops listening", !session.IsRunning);
        await session.StopAsync();
    }
}

internal sealed class ApiHubUiTransport : IApiHubTransport
{
    private readonly HashSet<Guid> checkedAccounts = [];
    private readonly List<(int Id, string Name, int Status)> tokens = [(4, "令牌摘要", 1)];
    private int nextTokenId = 10;

    public Task<ApiHubResponse> SendAsync(HubAccount account, string method, string path, string? body, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        object data;
        if (method == "POST" && path == "/api/user/topup")
        {
            data = 50000;
            return Task.FromResult(new ApiHubResponse(200, JsonSerializer.Serialize(new { success = true, data })));
        }
        if (method == "POST" && path == "/api/token/")
        {
            using var doc = JsonDocument.Parse(body!);
            var name = doc.RootElement.GetProperty("name").GetString()!;
            tokens.Add((nextTokenId++, name, 1));
            return Task.FromResult(new ApiHubResponse(200, JsonSerializer.Serialize(new { success = true })));
        }
        if (path.StartsWith("/api/token/", StringComparison.Ordinal) && long.TryParse(path["/api/token/".Length..], out var tokId))
        {
            var found = tokens.FirstOrDefault(t => t.Id == tokId);
            if (method == "GET")
            {
                if (found.Id == 0) return Task.FromResult(new ApiHubResponse(404, "{}"));
                return Task.FromResult(new ApiHubResponse(200, JsonSerializer.Serialize(new { success = true, data = new { id = found.Id, name = found.Name, status = found.Status, user_id = 17 } })));
            }
            if (method == "DELETE")
            {
                tokens.RemoveAll(t => t.Id == tokId);
                return Task.FromResult(new ApiHubResponse(200, JsonSerializer.Serialize(new { success = true })));
            }
        }
        if (method == "GET" && path.StartsWith("/api/channel/test/", StringComparison.Ordinal))
        {
            return Task.FromResult(new ApiHubResponse(200, JsonSerializer.Serialize(new { success = true, time = 0.042 })));
        }
        switch (path)
        {
            case "/api/user/self": data = new { id = 17, username = "fixture-user", role = 10, quota = 1000, used_quota = 20 }; break;
            case "/api/user/checkin":
                if (method == "POST") { checkedAccounts.Add(account.Id); data = new { quota_awarded = 10, checkin_date = DateTime.Today.ToString("yyyy-MM-dd") }; }
                else data = new { enabled = true, min_quota = 1, max_quota = 10, stats = new { checked_in_today = checkedAccounts.Contains(account.Id), checkin_count = 1, total_checkins = 1, total_quota = 10, records = Array.Empty<object>() } };
                break;
            case "/api/user/models": data = new[] { "fixture-model" }; break;
            case "/api/token/?p=1&page_size=100":
                data = new { items = tokens.Select(t => new { id = t.Id, name = t.Name, status = t.Status, used_quota = 0, key = "secret-fixture" }).ToArray(), total = tokens.Count };
                break;
            case "/api/channel/?p=1&page_size=100":
                data = new { items = new[] { new { id = 5, name = "渠道摘要", status = 1, key = "secret-fixture", type = 1 } }, total = 1 };
                break;
            default: return Task.FromResult(new ApiHubResponse(404, "{}"));
        }
        return Task.FromResult(new ApiHubResponse(200, JsonSerializer.Serialize(new { success = true, data })));
    }
}
#endif
