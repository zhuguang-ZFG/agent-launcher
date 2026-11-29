using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using AgentLauncher.Core;

namespace AgentLauncher.App;
public sealed class ResourceSettingsWindow : Window
{
    internal readonly TextBox CpuPercent=new();
    internal readonly TextBlock MemoryStatus=new(){Text="内存不限额",FontWeight=FontWeights.SemiBold};
    internal readonly TextBlock ValidationMessage=new();
    private readonly Button apply=new(){Content="保存设置",IsDefault=true};
    private readonly ResourceSettings initial;
    private readonly MemorySnapshot sample;
    private readonly bool readOnly;
    internal ResourceSettings? Value { get; private set; }

    public ResourceSettingsWindow(Window owner,ResourceSettings settings,MemorySnapshot memory,bool hasActiveOrUnknown,bool isReadOnly)
    {
        initial=settings.Copy();sample=memory;readOnly=isReadOnly;
        Owner=owner;Title="资源设置";Width=Math.Min(620,SystemParameters.WorkArea.Width-32);Height=Math.Min(470,SystemParameters.WorkArea.Height-32);WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Style=(Style)Application.Current.Resources[typeof(Window)];
        var root=new DockPanel{Margin=new(24)};
        var footer=new StackPanel{Margin=new(0,12,0,0)};DockPanel.SetDock(footer,Dock.Bottom);
        ValidationMessage.SetResourceReference(TextBlock.ForegroundProperty,"ErrorInk");AutomationProperties.SetLiveSetting(ValidationMessage,AutomationLiveSetting.Assertive);
        var errorShell=Shell(ValidationMessage);
        var hideEmpty=new DataTrigger{Binding=new Binding(nameof(TextBlock.Text)){Source=ValidationMessage},Value=""};
        hideEmpty.Setters.Add(new Setter(UIElement.VisibilityProperty,Visibility.Collapsed));
        var errorStyle=new Style(typeof(Border));errorStyle.Triggers.Add(hideEmpty);errorShell.Style=errorStyle;
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var cancel=new Button{Content="取消",IsCancel=true,Margin=new(0,0,8,0),MinWidth=88,MinHeight=36};
        apply.Style=(Style)FindResource("PrimaryButton");apply.MinWidth=104;apply.MinHeight=36;apply.Padding=new(18,6,18,6);
        var buttonsBar=new Border{BorderThickness=new(0,1,0,0),Padding=new(0,12,0,0),Child=buttons};buttonsBar.SetResourceReference(Border.BorderBrushProperty,"SubtleLine");
        buttons.Children.Add(cancel);buttons.Children.Add(apply);footer.Children.Add(errorShell);footer.Children.Add(buttonsBar);root.Children.Add(footer);

        var panel=new StackPanel();
        AutomationProperties.SetName(MemoryStatus,"内存不限额");panel.Children.Add(MemoryStatus);
        panel.Children.Add(new TextBlock{Text="新任务只显示内存使用，不设置内存上限，也不因内存读数暂停工具。",TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,12)});
        panel.Children.Add(new TextBlock{Text=ResourcePolicy.IsSampleValid(sample)?$"当前系统可用内存 {sample.Available/(double)ResourcePolicy.GiB:0.0} GiB":"当前内存读数暂不可用",Style=(Style)FindResource("Caption"),Margin=new(0,0,0,16)});
        const string cpuLabel="CPU 使用上限（0 表示不限制；15～100）";
        AutomationProperties.SetName(CpuPercent,cpuLabel);CpuPercent.Margin=new(0,4,0,12);
        CpuPercent.Text=(initial.CpuRate/100m).ToString("0.##",CultureInfo.CurrentCulture);
        CpuPercent.IsReadOnly=readOnly;CpuPercent.IsTabStop=!CpuPercent.IsReadOnly;
        panel.Children.Add(new Label{Target=CpuPercent,Padding=new(0),Content=cpuLabel});panel.Children.Add(CpuPercent);
        panel.Children.Add(Shell(new TextBlock{Text=readOnly?"当前配置或运行状态只读，不能保存设置。":"CPU 设置由全部本机任务共享，保存后对正在运行和之后启动的任务生效。",TextWrapping=TextWrapping.Wrap}));
        panel.Children.Add(new TextBlock{Text="正在运行的旧任务保持启动时设置；历史记录中的内存上限仍按原任务显示。",Style=(Style)FindResource("Caption"),TextWrapping=TextWrapping.Wrap});
        root.Children.Add(new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});Content=root;
        apply.IsEnabled=!readOnly;UiScale.Apply(this);apply.Click+=(_,_)=>{if(TryApplySettings())DialogResult=true;};Loaded+=(_,_)=>{if(!CpuPercent.IsReadOnly)CpuPercent.Focus();};
        Border Shell(UIElement child)
        {
            var border=new Border{Padding=new(10,6,10,6),Margin=new(0,0,0,12),Child=child};
            border.SetResourceReference(Border.BackgroundProperty,"Raised");border.SetResourceReference(Border.BorderBrushProperty,"InputLine");
            border.BorderThickness=new(1);border.CornerRadius=new(6);return border;
        }
    }

    internal bool TryApplySettings()
    {
        Value=null;
        if(readOnly){ValidationMessage.Text="当前资源设置只读，未保存。";return false;}
        try
        {
            if(!int.TryParse(CpuPercent.Text.Trim(),NumberStyles.None,CultureInfo.CurrentCulture,out var percent)||(percent!=0&&percent is <15 or >100))
                throw new InvalidDataException("CPU 上限请输入 0（不限制）或 15～100 的整数百分比；未保存。");
            var next=new ResourceSettings{Mode=ResourcePolicy.UnlimitedMode,CpuRate=percent*100,Pool=ResourcePolicy.PoolIndependent,PoolMemoryLimit=null};
            ResourcePolicy.ValidateSettings(next,sample.Total,sample.CommitLimit);Value=next;ValidationMessage.Text="";return true;
        }
        catch(InvalidDataException error){ValidationMessage.Text=error.Message;return false;}
    }
}
