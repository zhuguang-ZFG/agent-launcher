#if INTEGRATION_TESTS
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private async Task RunConfigurationFormFailureChecksAsync(Action<string,bool> check)
    {
        await saveTask;
        var original=config;var wasPolling=timer.IsEnabled;var wasPumping=taskTimer.IsEnabled;
        Guid? fixtureSlotId=null;
        timer.Stop();taskTimer.Stop();
        var host=new RemoteHost(Guid.NewGuid(),"原主机","fixture.invalid",22,"user","agent",["codex"],null);
        try
        {
            config=new Configuration();config.Draft.Project=Store.Root;config.Draft.Slots=[new(){AgentId="codex",CustomName="原名称"}];
            config.RemoteHosts=[host];
            Render();await SaveFormConfigurationAsync();
            async Task ExerciseForm(string label,Action open,Action<FormWindow> edit,Func<Configuration,bool> unchanged)
            {
                using(var blocked=new FileStream(configPath,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    var exercise=Dispatcher.InvokeAsync(async()=>
                    {
                        var form=OwnedWindows.OfType<FormWindow>().Single();
                        try
                        {
                            edit(form);var apply=FindLogical(form).OfType<Button>().Single(button=>button.IsDefault);
                            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            for(var i=0;i<150&&form.ApplyError.Length==0;i++)await Task.Delay(20);
                            check("UX17 "+label+" failed save retains draft and rolls back live configuration",form.IsVisible&&form.ApplyError.Length>0&&unchanged(config));
                        }
                        finally{form.Close();}
                    });
                    open();await exercise.Task.Unwrap();
                }
                await RetrySaveAsync();
                check("UX17 "+label+" cancelled draft is absent after global save retry",unchanged(Store.Read<Configuration>(configPath)!));
            }
            var slotId=config.Draft.Slots[0].Id;
            fixtureSlotId=slotId;presetSlotDefaults[slotId]=config.Draft.Slots[0].Copy();
            await ExerciseForm("rename",()=>RenameSlot(slotId),form=>form.SetValue("name","取消的名称"),value=>value.Draft.Slots[0].CustomName=="原名称");
            check("UX17 failed slot edit restores scale preset edit tracking",!presetEditedSlots.Contains(slotId));
            var originalTheme=config.Theme;
            var originalTerminalTheme=config.TerminalTheme;
            await ExerciseForm("settings",()=>SettingsClick(this,new RoutedEventArgs()),form=>{form.SetValue("theme",originalTheme=="dark"?"light":"dark");form.SetValue("terminalTheme","light");},value=>value.Theme==originalTheme&&value.TerminalTheme==originalTerminalTheme);
            var saveTheme=Dispatcher.InvokeAsync(async()=>
            {
                var form=OwnedWindows.OfType<FormWindow>().Single();
                try
                {
                    form.SetValue("terminalTheme","light");
                    FindLogical(form).OfType<Button>().Single(button=>button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for(var i=0;i<150&&form.IsVisible&&form.ApplyError.Length==0;i++)await Task.Delay(20);
                    var saved=Store.Read<Configuration>(configPath)!;
                    check("ET39 设置保存终端配色并保持应用主题",!form.IsVisible&&form.ApplyError.Length==0&&config.TerminalTheme=="light"&&saved.TerminalTheme=="light"&&saved.Theme==originalTheme);
                }
                finally{if(form.IsVisible)form.Close();}
            });
            SettingsClick(this,new RoutedEventArgs());await saveTheme.Task.Unwrap();
            var reopened=CreateSettingsDialog();
            try{check("ET39 再次打开设置恢复已保存的终端配色",reopened.ReadValue("terminalTheme")=="light");}finally{reopened.Close();}
            await ExerciseForm("template",()=>SaveTemplateClick(this,new RoutedEventArgs()),form=>form.SetValue("name","取消的组合"),value=>!value.Templates.ContainsKey("取消的组合"));

            check("R42 local form saves preserve legacy remote host records",System.Text.Json.JsonSerializer.Serialize(Store.Read<Configuration>(configPath)!.RemoteHosts.Single(),Store.Json)==System.Text.Json.JsonSerializer.Serialize(host,Store.Json));
        }
        finally
        {
            if(fixtureSlotId is {} slotId){presetSlotDefaults.Remove(slotId);presetEditedSlots.Remove(slotId);}
            config=original;await SaveFormConfigurationAsync();ApplyTheme();Render();
            if(wasPolling)timer.Start();if(wasPumping)taskTimer.Start();
        }
    }
}
#endif
