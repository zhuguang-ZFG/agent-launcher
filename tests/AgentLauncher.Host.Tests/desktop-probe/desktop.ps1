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

    $modelSecret='probe-'+[Guid]::NewGuid().ToString('N')
    $modelState=[ordered]@{dialog=$false;saved=$false;closed=$false;secretInFiles=$false}
    $modelButton=$null
    foreach($el in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)){
        if($el.Current.Name -eq '模型配置' -and $el.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and $el.Current.IsEnabled -and !$el.Current.IsOffscreen){ $modelButton=$el; break }
    }
    if(!$modelButton){throw 'Model config action was not reachable'}
    $modelButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $modelClock=[System.Diagnostics.Stopwatch]::StartNew()
    $filled=$false
    while($modelClock.Elapsed.TotalSeconds -lt 25){
        Start-Sleep -Milliseconds 250
        $provider=$null;$base=$null;$model=$null;$key=$null;$save=$null;$close=$null;$savedMsg=$null;$cred=$null
        foreach($el in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)){
            $id=$el.Current.AutomationId
            $name=$el.Current.Name
            $type=$el.Current.ControlType
            if($id -eq 'model-provider'){ $provider=$el }
            elseif($id -eq 'model-base-url'){ $base=$el }
            elseif($id -eq 'model-model'){ $model=$el }
            elseif($id -eq 'model-api-key'){ $key=$el }
            if($name -eq '保存配置' -and $type -eq [System.Windows.Automation.ControlType]::Button -and $el.Current.IsEnabled){ $save=$el }
            if($name -eq '关闭' -and $type -eq [System.Windows.Automation.ControlType]::Button -and $el.Current.IsEnabled){ $close=$el }
            if($name -like '*配置已保存*'){ $savedMsg=$name }
            if($name -like '*已保存到本机凭据库*'){ $cred=$name }
        }
        if($provider -and $base -and $model -and $key -and $save){
            $modelState.dialog=$true
            if(!$filled){
                foreach($pair in @(@($provider,'embit'),@($base,'https://api.example.com/v1'),@($model,'probe-model'),@($key,$modelSecret))){
                    $valuePattern=$null
                    if(!$pair[0].TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern,[ref]$valuePattern)){throw 'Model config field has no value pattern'}
                    $valuePattern.SetValue($pair[1])
                }
                $filled=$true
                $save.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                continue
            }
        }
        if($filled -and $savedMsg -and $cred -and $close){
            $modelState.saved=$true
            $close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            Start-Sleep -Milliseconds 300
            $modelState.closed=$true
            break
        }
    }
    if(!$modelState.saved){throw "Model configuration did not save (dialog=$($modelState.dialog))"}
    $agentDir=Join-Path $env:USERPROFILE '.embit\agent'
    $modelsPath=Join-Path $agentDir 'models.json'
    $settingsPath=Join-Path $agentDir 'settings.json'
    $credentialPath=Join-Path $agentDir 'credentials\model-embit.dpapi'
    if(!(Test-Path -LiteralPath $modelsPath) -or !(Test-Path -LiteralPath $settingsPath) -or !(Test-Path -LiteralPath $credentialPath)){throw 'Model configuration files were not written to the isolated agent directory'}
    $models=Get-Content -Raw -Encoding UTF8 -LiteralPath $modelsPath | ConvertFrom-Json
    $settings=Get-Content -Raw -Encoding UTF8 -LiteralPath $settingsPath | ConvertFrom-Json
    $modelState.provider=$settings.defaultProvider
    $modelState.model=$settings.defaultModel
    $modelState.baseUrl=$models.providers.embit.baseUrl
    $modelState.placeholder=$models.providers.embit.apiKey
    $modelState.credentialFilePresent=$true
    $needle=[System.Text.Encoding]::UTF8.GetBytes($modelSecret)
    $secretFound=$false
    foreach($file in Get-ChildItem -LiteralPath $agentDir -Recurse -File){
        $bytes=[System.IO.File]::ReadAllBytes($file.FullName)
        if($bytes.Length -lt $needle.Length){continue}
        for($i=0;$i -le $bytes.Length-$needle.Length -and !$secretFound;$i++){
            $same=$true
            for($j=0;$j -lt $needle.Length;$j++){ if($bytes[$i+$j] -ne $needle[$j]){ $same=$false; break } }
            if($same){ $secretFound=$true }
        }
        if($secretFound){break}
    }
    $modelState.secretInFiles=$secretFound
    $timing.model=$modelState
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

