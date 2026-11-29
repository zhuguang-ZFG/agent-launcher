using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private bool checkingLaunch;

    private void ChooseSlotDirectory(Guid id)
    {
        if (!CanEditSlot(id)) return;
        var slot = config.Draft.Slots.Single(s => s.Id == id);
        if(IsRemoteSlot(slot)){ErrorText.Text=LocalOnlyMessage;return;}
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择此 Agent 的工作目录" };
        var current = string.IsNullOrWhiteSpace(slot.Directory) ? config.Draft.Project : slot.Directory;
        if (Directory.Exists(current)) picker.InitialDirectory = current;
        if (picker.ShowDialog(this) == true) SetSlotDirectory(id, picker.FolderName);
    }

    private bool SetSlotDirectory(Guid id, string directory)
    {
        if (!CanEditSlot(id)) return false;
        if(IsRemoteSlot(config.Draft.Slots.Single(slot=>slot.Id==id))){ErrorText.Text=LocalOnlyMessage;return false;}
        return Edit(draft => { var slot = draft.Slots.Single(s => s.Id == id); slot.Directory = directory; slot.RequiresDirectory = false; });
    }

    private async void RefreshLaunchClick(object sender, RoutedEventArgs e) => await GuardAsync(RefreshLaunchChecksAsync);

    private async Task RefreshLaunchChecksAsync()
    {
        if (checkingLaunch || busy || loading || closeRequested) return;
        checkingLaunch = true;RefreshLaunchButton.IsEnabled = false;
        try
        {
            await ApplyProjectInputAsync();
            commandLabelCache.Clear();
            await CheckCommandsAsync();
            await LoadResourceViewAsync();
        }
        finally { checkingLaunch = false;UpdateSimpleStatus(); }
    }

    private void MoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button) { menu.PlacementTarget = button; menu.IsOpen = true; }
    }

    private void UpdateSimpleStatus()
    {
        RefreshLaunchButton.IsEnabled = !checkingLaunch && !busy && !loading && !closeRequested;
        if (windowMode != MainWindowMode.StartPage)
            LaunchOptionsExpander.Header = "启动选项 · 目录与分屏";
    }

    private void DirectoryModeClick(object sender, RoutedEventArgs e)
    {
        if (!CanEditSlots) return;
        var dialog = CreateDirectoryModeDialog();
        if (dialog.ShowDialog() == true && dialog.Values.TryGetValue("mode", out var mode) && !string.IsNullOrWhiteSpace(mode))
            Edit(draft => draft.DirectoryMode = mode);
    }

    private FormWindow CreateDirectoryModeDialog()
    {
        var mode = string.IsNullOrWhiteSpace(config.Draft.DirectoryMode) ? "isolated" : config.Draft.DirectoryMode;
        var note = DirectoryModeHelp();
        if (mode == "shared") note += "\n\n" + LaunchSurface.SharedDirectoryRisk;
        return new FormWindow(this, "目录方式",
            [("mode", "同项目目录策略", mode, false)],
            note,
            choices: new() { ["mode"] = [("isolated", "各自独立（互不影响）"), ("prepared", "用已准备好的目录"), ("shared", "共用同一个文件夹")] });
    }

    private void ManageTemplatesClick(object sender, RoutedEventArgs e) => ManageTemplates(this);

    private async void EditSelectedClick(object sender, RoutedEventArgs e)
    {
        var slot = config.Draft.Slots.FirstOrDefault(item => item.Id == selectedSlotId)
            ?? config.Draft.Slots.FirstOrDefault(item => item.Enabled)
            ?? config.Draft.Slots.FirstOrDefault();
        if (slot is not null) await GuardAsync(() => EditSlotAsync(slot.Id));
    }

}
