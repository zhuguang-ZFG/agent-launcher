using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace AgentLauncher.App;
public sealed class FormWindow : Window
{
    public Dictionary<string,string> Values { get; }=[];
    public Dictionary<string,string[]> ArgumentValues { get; }=[];
    private readonly Dictionary<string,ArgumentEditor> argumentEditors=[];
    private readonly Dictionary<string,Func<string>> readers=[];
    private readonly Dictionary<string,Action<string>> writers=[];
    private readonly Dictionary<string,Button> actionButtons=[];
    private TextBlock? noteBlock;
    private readonly TextBlock errorBlock=new(){TextWrapping=TextWrapping.Wrap};
    private readonly Border errorBanner=new(){CornerRadius=new(8),BorderThickness=new(1),Padding=new(12,8,12,8),Margin=new(0,10,0,0),Visibility=Visibility.Collapsed};
    private bool applying;
    /// <summary>Validates and persists the captured values before closing. False or an exception leaves the draft open.</summary>
    public Func<FormWindow,Task<bool>>? ApplyAsync { get; set; }
    public string ApplyError=>errorBlock.Text;
    public void SetError(string text){errorBlock.Text=text;errorBanner.Visibility=string.IsNullOrWhiteSpace(text)?Visibility.Collapsed:Visibility.Visible;}
    public string ReadValue(string key)=>readers.TryGetValue(key,out var read)?read():Values.GetValueOrDefault(key)??"";
    public string[] ReadArguments(string key)=>argumentEditors.TryGetValue(key,out var editor)?editor.Arguments:[..ArgumentValues.GetValueOrDefault(key)??[]];
    public void SetNote(string text){if(noteBlock is not null)noteBlock.Text=text;}
    public void SetValue(string key,string value){if(writers.TryGetValue(key,out var write))write(value);else throw new ArgumentException("该字段不能直接填写："+key);}
    public void SetActionEnabled(string label,bool enabled){if(actionButtons.TryGetValue(label,out var button))button.IsEnabled=enabled;}
    /// <summary>Replaces one argument list in place so actions apply to the same editor the user sees.</summary>
    public void SetArguments(string key,string[] arguments)
    {
        if(!argumentEditors.TryGetValue(key,out var editor))throw new ArgumentException("没有该参数编辑器："+key,nameof(key));
        editor.Replace(arguments);ArgumentValues[key]=[..arguments];
    }
    public FormWindow(Window owner,string title,(string Key,string Label,string Value,bool Multiline)[] fields,string note,Dictionary<string,(string Value,string Label)[]>? choices=null,string[]? bools=null,Dictionary<string,string[]>? suggestions=null,Dictionary<string,string[]>? argumentLists=null,Dictionary<string,Action<Window>>? actions=null,string applyLabel="应用",string[]? secrets=null)
    {
        Owner=owner;Title=title;Width=Math.Min(660,SystemParameters.WorkArea.Width-32);Height=Math.Min(620,SystemParameters.WorkArea.Height-32);WindowStartupLocation=WindowStartupLocation.CenterOwner;
        // Implicit styles do not apply to derived Window classes; opt in explicitly or the dialog renders unthemed (white in dark mode).
        Style=(Style)Application.Current.Resources[typeof(Window)];
        var root=new DockPanel{Margin=new(22,20,22,18)};
        // Actions are docked outside the scrolling form so Enter/Esc keep the same reachable buttons at large text scales.
        var footerButtons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var cancel=new Button{Content="取消",IsCancel=true,Margin=new(0,0,8,0),MinWidth=88,MinHeight=36};var apply=new Button{Content=applyLabel,Style=(Style)FindResource("PrimaryButton"),IsDefault=true,MinWidth=96,MinHeight=36,Padding=new(18,6,18,6)};footerButtons.Children.Add(cancel);footerButtons.Children.Add(apply);
        var footer=new Border{BorderThickness=new(0,1,0,0),Padding=new(0,14,0,0),Margin=new(0,12,0,0),Child=footerButtons};
        footer.SetResourceReference(Border.BorderBrushProperty,"SubtleLine");
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        errorBlock.SetResourceReference(TextBlock.ForegroundProperty,"ErrorInk");AutomationProperties.SetName(errorBlock,"表单保存错误");
        errorBanner.SetResourceReference(Border.BackgroundProperty,"WarningSurface");errorBanner.SetResourceReference(Border.BorderBrushProperty,"WarningInk");errorBanner.Child=errorBlock;
        DockPanel.SetDock(errorBanner,Dock.Bottom);root.Children.Add(errorBanner);
        var panel=new StackPanel{Margin=new(0,0,4,0)};
        var noteCard=new Border{CornerRadius=new(8),BorderThickness=new(1),Padding=new(12,9,12,9),Margin=new(0,0,0,14),Visibility=string.IsNullOrWhiteSpace(note)?Visibility.Collapsed:Visibility.Visible};
        noteCard.SetResourceReference(Border.BackgroundProperty,"HeaderSurface");noteCard.SetResourceReference(Border.BorderBrushProperty,"SubtleLine");
        noteBlock=new TextBlock{Text=note,FontSize=12.5,TextWrapping=TextWrapping.Wrap,Foreground=(Brush)FindResource("Muted")};noteCard.Child=noteBlock;panel.Children.Add(noteCard);
        if(actions!=null){var actionRow=new WrapPanel{Margin=new(0,0,0,14)};foreach(var action in actions){var button=new Button{Content=action.Key,Style=(Style)FindResource("ChipButton"),Margin=new(0,0,8,6)};button.Click+=(_,_)=>action.Value(this);actionButtons[action.Key]=button;actionRow.Children.Add(button);}panel.Children.Add(actionRow);}
        Control? first=null;
        foreach(var f in fields)
        {
            if(secrets?.Contains(f.Key)==true)
            {
                var password=new PasswordBox{MinHeight=36};
                AutomationProperties.SetName(password,f.Label);readers[f.Key]=()=>password.Password;writers[f.Key]=value=>password.Password=value;
                Closed+=(_,_)=>{password.Clear();Values.Remove(f.Key);};
                panel.Children.Add(FieldLabel(f.Label,password));panel.Children.Add(FieldRow(password));first??=password;continue;
            }
            if(argumentLists?.TryGetValue(f.Key,out var arguments)==true)
            {
                var editor=new ArgumentEditor(arguments);argumentEditors[f.Key]=editor;
                panel.Children.Add(new TextBlock{Text=f.Label,FontWeight=FontWeights.SemiBold,Margin=new(0,8,0,8)});panel.Children.Add(editor);continue;
            }
            if(choices?.TryGetValue(f.Key,out var options)==true)
            {
                var combo=new ComboBox();
                foreach(var (value,text) in options)combo.Items.Add(new ComboBoxItem{Content=text,Tag=value});
                var selected=Array.FindIndex(options,o=>o.Value==f.Value);
                if(selected<0){combo.Items.Add(new ComboBoxItem{Content=f.Value,Tag=f.Value});selected=combo.Items.Count-1;}
                combo.SelectedIndex=selected;
                AutomationProperties.SetName(combo,f.Label);readers[f.Key]=()=>(combo.SelectedItem as ComboBoxItem)?.Tag as string??f.Value;
                writers[f.Key]=value=>combo.SelectedItem=combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item=>Equals(item.Tag,value))??throw new ArgumentException("未知选项："+value);
                panel.Children.Add(FieldLabel(f.Label,combo));panel.Children.Add(FieldRow(combo));first??=combo;continue;
            }
            if(bools?.Contains(f.Key)==true)
            {
                var check=new CheckBox{Content=Wrapping(f.Label),IsChecked="true".Equals(f.Value,StringComparison.OrdinalIgnoreCase),Margin=new(0,4,0,12)};
                AutomationProperties.SetName(check,f.Label);
                readers[f.Key]=()=>check.IsChecked==true?"true":"false";writers[f.Key]=value=>check.IsChecked=string.Equals(value,"true",StringComparison.OrdinalIgnoreCase);panel.Children.Add(check);first??=check;continue;
            }
            if(suggestions?.TryGetValue(f.Key,out var found)==true)
            {
                // Discovered local installs offered as an editable dropdown; typing and the picker button still work.
                var combo=new ComboBox{IsEditable=true,IsTextSearchEnabled=false,Text=f.Value};
                foreach(var path in found)combo.Items.Add(path);
                AutomationProperties.SetName(combo,f.Label);readers[f.Key]=()=>combo.Text;writers[f.Key]=value=>combo.Text=value;
                panel.Children.Add(FieldLabel(f.Label,combo));
                if(f.Key is "exe" or "terminal" or "cwd" or "worktree" or "project")panel.Children.Add(FieldRow(combo,Picker(f.Label,f.Key is "cwd" or "worktree" or "project",path=>combo.Text=path)));
                else panel.Children.Add(FieldRow(combo));
                first??=combo;continue;
            }
            var box=new TextBox{Text=f.Value,AcceptsReturn=f.Multiline,MinHeight=f.Multiline?80:36,TextWrapping=f.Multiline?TextWrapping.Wrap:TextWrapping.NoWrap,HorizontalScrollBarVisibility=f.Multiline?ScrollBarVisibility.Disabled:ScrollBarVisibility.Hidden,VerticalScrollBarVisibility=f.Multiline?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled};
            AutomationProperties.SetName(box,f.Label);readers[f.Key]=()=>box.Text;writers[f.Key]=value=>box.Text=value;
            var rowButtons=new List<Button>();
            if(f.Key=="cwd")rowButtons.Add(InheritButton(box));
            if(f.Key is "exe" or "terminal" or "cwd" or "worktree" or "project")rowButtons.Add(Picker(f.Label,f.Key is "cwd" or "worktree" or "project",path=>box.Text=path));
            if(f.Key=="note")rowButtons.Add(CopyButton(box));
            panel.Children.Add(FieldLabel(f.Label,box));panel.Children.Add(FieldRow(box,rowButtons.ToArray()));first??=box;
        }
        root.Children.Add(new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});Content=root;
        UiScale.Apply(this);
        apply.Click+=async(_,_)=>
        {
            if(applying)return;
            applying=true;apply.IsEnabled=false;cancel.IsEnabled=false;panel.IsEnabled=false;SetError("");
            var saved=false;
            try
            {
                foreach(var pair in readers)Values[pair.Key]=pair.Value();
                foreach(var pair in argumentEditors)ArgumentValues[pair.Key]=pair.Value.Arguments;
                saved=ApplyAsync is null||await ApplyAsync(this);
                if(!saved&&ApplyError.Length==0)SetError("尚未保存，请检查填写内容后重试。");
            }
            catch(Exception e)when(e is not OutOfMemoryException){SetError(e.Message);}
            finally{applying=false;apply.IsEnabled=true;cancel.IsEnabled=true;panel.IsEnabled=true;}
            if(saved)DialogResult=true;
        };
        Closing+=(_,e)=>{if(applying)e.Cancel=true;};
        Loaded+=(_,_)=>first?.Focus();
        Label FieldLabel(string text,Control? target)=>new(){Target=target,Padding=new(0,4,0,0),Content=Wrapping(text)};
        Grid FieldRow(Control input,params Button[] buttons)
        {
            // Input stays the first logical child so Tab reaches the text before the side buttons; the star column keeps long values readable.
            var grid=new Grid{Margin=new(0,4,0,12)};
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            input.Margin=new(0);Grid.SetColumn(input,0);grid.Children.Add(input);
            if(buttons.Length>0)
            {
                var actions=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Top,Margin=new(8,0,0,0)};
                for(var i=0;i<buttons.Length;i++){var button=buttons[i];button.VerticalAlignment=VerticalAlignment.Top;button.Margin=new(0,0,i==buttons.Length-1?0:8,0);actions.Children.Add(button);}
                Grid.SetColumn(actions,1);grid.Children.Add(actions);
            }
            return grid;
        }
        Button Picker(string fieldLabel,bool folder,Action<string> assign)
        {
            // File and folder pickers are labeled by their effect so the two kinds stay distinguishable.
            var button=new Button{Content=folder?"选择文件夹…":"选择文件…"};
            AutomationProperties.SetName(button,(folder?"选择文件夹：":"选择文件：")+fieldLabel);
            button.Click+=(_,_)=>{if(folder){var picker=new OpenFolderDialog();if(picker.ShowDialog(this)==true)assign(picker.FolderName);}else{var picker=new OpenFileDialog{Filter="程序|*.exe;*.cmd|所有文件|*.*"};if(picker.ShowDialog(this)==true)assign(picker.FileName);}};
            return button;
        }
        Button InheritButton(TextBox box)
        {
            var inherit=new Button{Content="使用项目目录"};AutomationProperties.SetName(inherit,"使用项目目录：清空并继承项目目录");
            inherit.Click+=(_,_)=>{box.Text="";Values["inheritDirectory"]="true";};
            return inherit;
        }
        Button CopyButton(TextBox box)
        {
            var copy=new Button{Content="复制分工"};AutomationProperties.SetName(copy,"复制分工备注到剪贴板");
            copy.Click+=(_,_)=>{try{Clipboard.SetText(box.Text);}catch(System.Runtime.InteropServices.COMException){MessageBox.Show(this,"剪贴板正忙，请稍后重试。");}};
            return copy;
        }
    }
    private static TextBlock Wrapping(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap};
}
