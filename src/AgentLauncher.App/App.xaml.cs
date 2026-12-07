using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using AgentLauncher.Windows;
namespace AgentLauncher.App;
public partial class App : Application
{
    private Mutex? singleton;
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window,int command);
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] arguments;
        try { arguments = ApplicationDataDirectory.ConfigureFromArguments(e.Args); }
        catch(Exception error) when(error is ArgumentException or System.IO.IOException or NotSupportedException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { MessageBox.Show(error.Message,"数据目录无效"); Shutdown(2); return; }
        if (arguments is ["--security-center", ..])
        {
            Console.Error.WriteLine("--security-center 已停用。");
            Shutdown(2);
            return;
        }
        singleton=new Mutex(false,@"Local\"+Store.Pipe+"-gui");bool own;
        try{own=singleton.WaitOne(0);}catch(AbandonedMutexException){own=true;}
        if(!own){try{using var show=EventWaitHandle.OpenExisting(@"Local\"+Store.Pipe+"-show");show.Set();}catch(WaitHandleCannotBeOpenedException){}foreach(var p in Process.GetProcessesByName("AgentLauncher.App")){using(p){if(p.Id!=Environment.ProcessId&&p.MainWindowHandle!=IntPtr.Zero){ShowWindow(p.MainWindowHandle,9);SetForegroundWindow(p.MainWindowHandle);}}}singleton.Dispose();singleton=null;Shutdown();return;}
        DispatcherUnhandledException+=(_,args)=>{try{Store.Save(System.IO.Path.Combine(Store.Root,"ui-dispatcher-exception.json"),new{Error=args.Exception.ToString(),At=DateTimeOffset.UtcNow});}catch(Exception saved)when(saved is not OutOfMemoryException){}MessageBox.Show("发生未预期错误，已停止新提交。现有终端不会由配置窗口结束。\n"+args.Exception.Message,"启动器错误");args.Handled=true;Shutdown(1);};
        var main = new MainWindow(arguments);
        if(Environment.GetEnvironmentVariable(ApplicationDataDirectory.EnvironmentName) is { Length: > 0 }) main.Title += " · " + Store.Root;
        main.Show();
    }
    protected override void OnExit(ExitEventArgs e){if(singleton!=null){singleton.ReleaseMutex();singleton.Dispose();}base.OnExit(e);}
}
