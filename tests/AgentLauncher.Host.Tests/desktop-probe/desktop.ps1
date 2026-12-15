param([string]$Package,[string]$Root)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase,System.Drawing
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class WindowCapture { [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr w, IntPtr h, uint flags); [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }'
[void][WindowCapture]::SetProcessDPIAware()
if ($env:DESKTOP_COPY) { $Package=$env:DESKTOP_COPY }
$exe=Join-Path $Package 'embit-desktop.exe'
$info=[System.Diagnostics.ProcessStartInfo]::new($exe,('--root "'+$Root+'"'))
$info.UseShellExecute=$false
$info.WorkingDirectory=$env:TEMP
$process=[System.Diagnostics.Process]::Start($info)
$clock=[System.Diagnostics.Stopwatch]::StartNew()
$ready=$false
$opened=$false
$timing=[ordered]@{ processId=$process.Id; executable=$exe; dataFolder=$env:WEBVIEW2_USER_DATA_FOLDER }
try {
    while($clock.Elapsed.TotalSeconds -lt 25) {
        Start-Sleep -Milliseconds 400
        $process.Refresh()
        if($process.HasExited){ throw "Desktop exited prematurely $($process.ExitCode)" }
        if($process.MainWindowHandle -eq [IntPtr]::Zero) {continue}
        $win=[System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        if($win.Current.ProcessId -ne $process.Id){throw 'Window PID mismatch'}
        $timing.title=$win.Current.Name
        $elements=$win.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
        $timing.elementCount=$elements.Count
        $status=$null
        $refresh=$null
        foreach($el in $elements){
            $name=$el.Current.Name
            if(!$opened -and $name -eq '连接状态' -and $el.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and !$el.Current.IsOffscreen -and $el.Current.IsEnabled){
                $action=$null
                if($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$action)){
                    $action.Invoke()
                } else {
                    $el.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
                }
                $opened=$true
                break
            }
            if($name -like 'Host *'){ $timing.statusSeen=$name }
            if($name -eq 'Host 已认证 · 1 个会话' -and !$el.Current.IsOffscreen -and $el.Current.BoundingRectangle.Width -gt 0){ $status=$el }
            if($name -eq '刷新 Host 状态' -and !$el.Current.IsOffscreen -and $el.Current.IsEnabled){ $refresh=$el }
        }
        if($status -and $refresh){
            $timing.status=$status.Current.Name
            $timing.statusRect=$status.Current.BoundingRectangle.ToString()
            $timing.button=$refresh.Current.Name
            $timing.visibleAfterMs=$clock.ElapsedMilliseconds
            $ready=$true
            break
        }
    }
    if($win){
        $rect=$win.Current.BoundingRectangle
        $image=[System.Drawing.Bitmap]::new([int]$rect.Width,[int]$rect.Height)
        $canvas=[System.Drawing.Graphics]::FromImage($image)
        $dc=$canvas.GetHdc()
        try { $timing.printWindow=[WindowCapture]::PrintWindow($process.MainWindowHandle,$dc,2) }
        finally { $canvas.ReleaseHdc($dc); $canvas.Dispose() }
        $image.Save((Join-Path $env:TEMP 'desktop.png'),[System.Drawing.Imaging.ImageFormat]::Png)
        $image.Dispose()
    }
    if(!$ready){throw 'Did not see visible authentication status and refresh action'}
    if(!(Test-Path -LiteralPath (Join-Path $env:WEBVIEW2_USER_DATA_FOLDER 'EBWebView'))){throw 'WebView user data directory was not initialized'}
    $timing.isolatedWebview=$true
}
finally {
    if(!$process.HasExited){
        $timing.closeRequested=$process.CloseMainWindow()
        if(!$process.WaitForExit(8000)){ $process.Kill(); $timing.forced=$true; $process.WaitForExit() }
    }
    $timing.exitCode=$process.ExitCode
    $timing.exited=$process.HasExited
    $timing | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $env:TEMP 'desktop.json') -Encoding UTF8
}
if($timing.forced -or !$timing.closeRequested -or $timing.exitCode -ne 0){throw 'Desktop did not exit cleanly'}
$timing | ConvertTo-Json -Compress

