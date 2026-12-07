using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.App;
public partial class MainWindow
{
    private bool showingResourceSettings;

    private void RenderLaunchPreview(Slot[] active)
    {
        ExternalLayoutOptions.Visibility=config.EmbeddedTerminal?Visibility.Collapsed:Visibility.Visible;
        PreviewHeading.Text=config.EmbeddedTerminal?"标签预览":"分屏预览";
        PreviewHostLabel.Text=config.EmbeddedTerminal?"启动器内 · 点击标签切换会话":"Windows Terminal";
        Preview.Children.Clear();Preview.RowDefinitions.Clear();Preview.ColumnDefinitions.Clear();
        if(!config.EmbeddedTerminal)
        {
            if(active.Length==0)
            {
                var empty=new TextBlock{Text="勾选 Agent 后，这里预览实际窗格；未勾选项不会启动。",VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,Margin=new(8)};
                empty.SetResourceReference(TextBlock.ForegroundProperty,"PreviewMuted");Preview.Children.Add(empty);PaneCount.Text="0 个实际窗格";return;
            }
            Preview.Children.Add(CreatePreviewPane(active[0]));PaneCount.Text=$"{active.Length} 个实际窗格";return;
        }
        var content=new StackPanel();var tabs=new WrapPanel();content.Children.Add(tabs);
        foreach(var slot in active)
        {
            var tab=CreatePreviewPane(slot);tab.Padding=new(8,4,8,4);tab.ToolTip="终端标签："+slot.DisplayName;
            if(tab.Child is StackPanel lines)foreach(var extra in lines.Children.OfType<TextBlock>().Skip(1))extra.Visibility=Visibility.Collapsed;
            tabs.Children.Add(tab);
        }
        var guide=new TextBlock{Text=active.Length==0?"勾选 Agent 后，每项打开一个终端标签。":"一次查看一个会话；Ctrl+Tab 切换标签，滚轮回看输出。",TextWrapping=TextWrapping.Wrap,Margin=new(8,12,8,8)};
        guide.SetResourceReference(TextBlock.ForegroundProperty,"PreviewMuted");content.Children.Add(guide);Preview.Children.Add(content);
        PaneCount.Text=$"{active.Length} 个标签";
    }

    private static string ResourceGiB(decimal value)=>(value/ResourcePolicy.GiB).ToString("0.00",CultureInfo.CurrentCulture);
    private static string ResourceMiB(ulong value)=>(value/(decimal)ResourcePolicy.MiB).ToString("0.##",CultureInfo.CurrentCulture);
    private void UpdateMultipaneSummary()
    {
        var enabled=config.Draft.Slots.Count(s=>s.Enabled);
        SelectionSummary.Text=$"已选 {enabled} 个，共 {config.Draft.Slots.Count} 个";
    }

    private string SlotCostText(Slot slot)
    {
        var settings=config.Draft.Resource??new ResourceSettings();var cost=settings.Mode==ResourcePolicy.UnlimitedMode?"内存不限额":$"预计占用约 {ResourceMiB(settings.PlanningBytes)} MiB（估算），保护上限 {ResourceGiB(settings.JobMemoryLimit)} GiB";
        if(!slot.Enabled)return "未勾选：不启动";
        var active=config.Draft.Slots.Where(s=>s.Enabled).ToArray();
        var worktree=config.Draft.DirectoryMode switch
        {
            "shared"=>"多个 Agent 共用同一目录",
            "prepared"=>"使用已准备目录",
            _ when active.Length<=1=>"使用原目录",
            _=>"同目录多项会建独立副本（worktree）"
        };
        return cost+" · "+worktree+"。";
    }

    private async Task ShowResourceSettingsAsync()
    {
        if(showingResourceSettings||busy||loading||closeRequested)return;showingResourceSettings=true;
        try
        {
            await RefreshAsync();var sample=status?.Memory??MissingResourceSample();
            var revision=config.Draft.Revision;var initial=(config.Draft.Resource??new ResourceSettings()).Copy();
            var activeOrUnknown=status?.Ok!=true||status.Entries is null||status.Entries.Any(e=>!Store.IsTerminal(e));
            var dialog=new ResourceSettingsWindow(this,initial,sample,activeOrUnknown,readOnly||status?.Ok!=true);
            if(dialog.ShowDialog()!=true||dialog.Value is not {} next)return;
            if(readOnly||busy||closeRequested||revision!=config.Draft.Revision){ErrorText.Text="配置已改变或当前不可编辑，资源设置未应用；请重新打开。";return;}
            await RefreshAsync();
            if(status?.Ok!=true){ErrorText.Text="运行状态不可用，资源设置未应用；请稍后重试。";return;}
            if(revision!=config.Draft.Revision){ErrorText.Text="配置已改变，资源设置未应用；请重新打开。";return;}
            ResourcePolicy.ValidateSettings(next,status.Memory?.Total??0,status.Memory?.CommitLimit??0);
            if(!Edit(d=>d.Resource=next.Copy()))return;
            await saveTask;await RefreshAsync();
            ProgressText.Text=status?.RootCpuRate==next.CpuRate?$"CPU 设置已生效：{ResourcePolicy.CpuText(next.CpuRate)}。":"资源设置已保存，正在等待监控器应用 CPU 设置。";
        }
        finally{showingResourceSettings=false;}
    }
}
