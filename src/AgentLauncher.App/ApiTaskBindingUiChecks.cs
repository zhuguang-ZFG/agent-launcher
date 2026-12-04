#if INTEGRATION_TESTS
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunApiTaskBindingChecksAsync(Action<string, bool> check)
    {
        var originalBook = taskStore.Load(); var originalDraft = config.Draft.Copy();
        var protector = new ApiHubStore(Path.Combine(Store.Root, "api-task-binding-checks"));
        var codex = new AgentProfile { ApiBindingName = "Codex fixture API", EncryptedEnvironment = new()
            { ["OPENAI_API_KEY"] = protector.Protect(JsonSerializer.Serialize("codex-fixture-token")) } };
        var claude = new AgentProfile { ApiBindingName = "Claude fixture API", EncryptedEnvironment = new()
            { ["ANTHROPIC_API_KEY"] = protector.Protect(JsonSerializer.Serialize("claude-fixture-token")) } };
        try
        {
            Store.Save(taskStore.FilePath, new TaskBook()); await LoadTasksAsync();
            config.Draft.Project = Store.Root;
            config.Draft.Slots =
            [
                new() { Enabled = true, AgentId = "codex", Profiles = new() { ["codex"] = codex.Copy() } },
                new() { Enabled = false, AgentId = "claude", Profiles = new() { ["claude"] = claude.Copy() } }
            ];
            var inherited = ConfiguredTaskProfile("codex");
            check("F15 task inherits environment-only project with automatic executable discovery", LaunchEnvironment.Equal(inherited.EncryptedEnvironment, codex.EncryptedEnvironment)
                && inherited.ApiBindingName == codex.ApiBindingName && inherited.Executable.Length == 0 && inherited.Arguments.Length == 0);

            var create = Dispatcher.InvokeAsync(async () =>
            {
                var form = OwnedWindows.OfType<FormWindow>().Single(window => window.Title == "新建任务");
                try
                {
                    form.SetValue("name", "API 绑定任务"); form.SetValue("project", Store.Root);
                    await SubmitAsync(form);
                    var saved = taskStore.Load().Tasks.Single();
                    check("F15 new task retains inherited encrypted API binding", !form.IsVisible && LaunchEnvironment.Equal(saved.Profile.EncryptedEnvironment, codex.EncryptedEnvironment)
                        && saved.Profile.ApiBindingName == codex.ApiBindingName);
                }
                finally { if (form.IsVisible) form.Close(); }
            });
            await NewTaskAsync(); await create.Task.Unwrap();
            var taskId = taskStore.Load().Tasks.Single().Id;
            var edit = Dispatcher.InvokeAsync(async () =>
            {
                var form = OwnedWindows.OfType<FormWindow>().Single(window => window.Title.StartsWith("任务 · ", StringComparison.Ordinal));
                try
                {
                    form.SetValue("name", "API 任务已改名");
                    await SubmitAsync(form);
                    var saved = taskStore.Load().Tasks.Single();
                    check("F15 editing task title preserves encrypted API binding", !form.IsVisible && saved.Name == "API 任务已改名"
                        && LaunchEnvironment.Equal(saved.Profile.EncryptedEnvironment, codex.EncryptedEnvironment) && saved.Profile.ApiBindingName == codex.ApiBindingName);
                }
                finally { if (form.IsVisible) form.Close(); }
            });
            await EditTaskAsync(taskId); await edit.Task.Unwrap();

            var changeAgent = Dispatcher.InvokeAsync(async () =>
            {
                var form = OwnedWindows.OfType<FormWindow>().Single(window => window.Title.StartsWith("任务 · ", StringComparison.Ordinal));
                try
                {
                    form.SetValue("agent", "claude"); await SubmitAsync(form);
                    check("F15 task client change rejects accidental reuse of original API credentials", form.IsVisible && form.ApplyError.Contains("继承", StringComparison.Ordinal)
                        && taskStore.Load().Tasks.Single().AgentId == "codex");
                    var inherit = ReviewFind<Button>(form).Single(button => button.Content?.ToString() == "继承所选 Agent 配置");
                    inherit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await SubmitAsync(form);
                    var saved = taskStore.Load().Tasks.Single();
                    check("F15 explicit client inheritance replaces task API binding consistently", !form.IsVisible && saved.AgentId == "claude"
                        && LaunchEnvironment.Equal(saved.Profile.EncryptedEnvironment, claude.EncryptedEnvironment) && saved.Profile.ApiBindingName == claude.ApiBindingName);
                }
                finally { if (form.IsVisible) form.Close(); }
            });
            await EditTaskAsync(taskId); await changeAgent.Task.Unwrap();
        }
        finally { config.Draft = originalDraft; Store.Save(taskStore.FilePath, originalBook); await LoadTasksAsync(); }

        async Task SubmitAsync(FormWindow form)
        {
            var apply = ReviewFind<Button>(form).Single(button => button.IsDefault);
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var index = 0; index < 100 && form.IsVisible && (!apply.IsEnabled || form.ApplyError.Length == 0); index++) await Task.Delay(20);
        }
    }
}
#endif
