using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AgentLauncher.Core;

namespace AgentLauncher.Windows;

public static class TerminalAppearance
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        public uint Size;
        public uint Flags;
        public IntPtr DefaultScheme;
    }
    [DllImport("user32.dll", CharSet=CharSet.Unicode, EntryPoint="SystemParametersInfoW")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action,uint size,ref HighContrast settings,uint flags);

    public static bool UseSystemColors
    {
        get
        {
            var settings=new HighContrast{Size=(uint)Marshal.SizeOf<HighContrast>()};
            return !SystemParametersInfo(0x0042,settings.Size,ref settings,0)||(settings.Flags&1)!=0;
        }
    }

    public static void AddPaneArguments(ProcessStartInfo start,LaunchItem item,bool useSystemColors,string? profile=null)=>AddPaneArguments(start.ArgumentList,item,useSystemColors,profile);

    internal static void AddPaneArguments(ICollection<string> arguments,LaunchItem item,bool useSystemColors,string? profile=null)
    {
        // Command-line overrides affect only this pane. The named profile ships as an app-owned JSON fragment
        // (TerminalProfile); the user's own settings.json is never read or written.
        if(profile!=null){arguments.Add("--profile");arguments.Add(profile);}
        arguments.Add("--title");
        arguments.Add(PaneTitle(item).Replace(";","\\;"));
        arguments.Add("--suppressApplicationTitle");
        arguments.Add("--startingDirectory");arguments.Add(item.Cwd.Replace(";","\\;"));
        if(!useSystemColors)
        {
            arguments.Add("--colorScheme");arguments.Add("One Half Dark");
            arguments.Add("--tabColor");arguments.Add(TabColor(item));
        }
    }

    public static string PaneTitle(LaunchItem item)=>LegacyPaneTitle(item)+" · "+item.BatchId.ToString("N");
    public static string LegacyPaneTitle(LaunchItem item)
    {
        var folder=Path.GetFileName(item.Cwd.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar));
        return $"{item.Position:00}  {DisplayText(item.Name,40)} · {DisplayText(folder,40)}";
    }

    private static string TabColor(LaunchItem item)
    {
        var id=item.AgentId;
        if(string.IsNullOrEmpty(id))
        {
            foreach(var agent in Agents.All)
                if(StringComparer.OrdinalIgnoreCase.Equals(agent.Name,item.Name)||StringComparer.OrdinalIgnoreCase.Equals(agent.Id,item.Name)){id=agent.Id;break;}
        }
        return id switch
        {
            "codex"=>"#E5C07B","claude"=>"#C678DD","omp"=>"#D19A66","agy"=>"#56B6C2",
            "cursor"=>"#61AFEF","kimi"=>"#98C379","qoder" or "qodercli"=>"#E06C75",_=>"#ABB2BF"
        };
    }

    public static void WritePaneHeading(LaunchItem item)
    {
        Console.OutputEncoding=new UTF8Encoding(false);
        var color=!Console.IsOutputRedirected&&!UseSystemColors;
        Console.WriteLine();
        if(color)Console.ForegroundColor=ConsoleColor.Cyan;
        Console.WriteLine($"  {item.Position:00}  {DisplayText(item.Name,80)}");
        if(color)Console.ResetColor();
        Console.WriteLine($"  {DisplayText(item.Cwd,180)}");
        Console.WriteLine(item.ResourceMode==ResourcePolicy.UnlimitedMode
            ? "  正在加载 Agent · 内存不限额"
            : "  正在加载 Agent · 保留原资源设置");
        Console.WriteLine("  ────────────────────────────────────────");
        Console.WriteLine();
        // Never redraw a dashboard over the Agent's terminal UI or consume its input.
    }

    private static string DisplayText(string value,int maximum)
    {
        var text=new StringBuilder(Math.Min(value.Length,maximum));
        foreach(var ch in value)
        {
            if(char.IsControl(ch))continue;
            if(text.Length==maximum){text.Append('…');break;}
            text.Append(ch);
        }
        return text.ToString();
    }
}
