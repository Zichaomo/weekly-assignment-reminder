param(
    [string]$DotNet = 'dotnet.exe',
    [string]$Python = (Join-Path $env:LOCALAPPDATA 'Programs\Python\Python314\python.exe'),
    [string]$CaptureDirectory,
    [switch]$Published,
    [switch]$ExerciseDaily,
    [switch]$ExerciseManagement,
    [switch]$ExerciseParallel,
    [string]$PublishedExecutable
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'desktop\HomeworkReminder.Desktop\HomeworkReminder.Desktop.csproj'
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'The native desktop project is missing' }

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,PresentationCore,System.Net.Http
$projectFolder = Split-Path -Parent $project
if ($Published -or $PublishedExecutable) {
    $env:DOTNET_ROOT = $null
    $env:DOTNET_ROOT_X64 = $null
    $exe = if ($PublishedExecutable) { (Get-Item -LiteralPath $PublishedExecutable).FullName }
           else { Join-Path $projectFolder 'bin\Release\net10.0-windows\win-x64\publish\HomeworkReminder.Desktop.exe' }
} else {
    $dotnetApplication = Get-Command $DotNet -CommandType Application
    $dotnetRoot = Split-Path -Parent $dotnetApplication.Source
    $env:DOTNET_ROOT = $dotnetRoot
    $env:DOTNET_ROOT_X64 = $dotnetRoot
    & $DotNet build $project --nologo
    if ($LASTEXITCODE) { throw 'The native desktop build failed' }
    $exe = Join-Path $projectFolder 'bin\Debug\net10.0-windows\HomeworkReminder.Desktop.exe'
}
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'The native desktop executable is missing' }

function Wait-For([string]$Description, [scriptblock]$Condition, [int]$Seconds = 10) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = & $Condition
        if ($value) { return $value }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timed out waiting for $Description"
}

function Find-Element($Parent, [string]$Id) {
    $match = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $Parent.FindFirst([Windows.Automation.TreeScope]::Descendants, $match)
}

function Invoke-Button($Parent, [string]$Id) {
    $button = Wait-For "enabled $Id" {
        $match = Find-Element $Parent $Id
        if ($match -and $match.Current.IsEnabled -and -not $match.Current.IsOffscreen) { $match }
    }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Open-Window($Process) {
    Wait-For 'native WPF window' {
        $Process.Refresh()
        if ($Process.HasExited) { throw "The native desktop process exited with $($Process.ExitCode)" }
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero) {
            $candidate = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
            if ($candidate.Current.Name -eq '作业提醒控制台 · 桌面试用' -and
                (Find-Element $candidate 'SearchBox')) { $candidate }
        }
    }
}

function Start-Desktop([int]$Port, [string]$ProjectRoot = $root, [switch]$StartBackend, [switch]$CleanEnvironment) {
    $command = '--project "' + $ProjectRoot + '" --backend-port ' + $Port
    if (-not $StartBackend) { $command += ' --attach-only' }
    $start = [Diagnostics.ProcessStartInfo]::new($exe, $command)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $ProjectRoot
    if ($CleanEnvironment) {
        $local = Join-Path $ProjectRoot 'profile\Local'
        $roaming = Join-Path $ProjectRoot 'profile\Roaming'
        New-Item -ItemType Directory -Path $local,$roaming -Force | Out-Null
        $start.EnvironmentVariables['LOCALAPPDATA'] = $local
        $start.EnvironmentVariables['APPDATA'] = $roaming
        $start.EnvironmentVariables['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot\System32\WindowsPowerShell\v1.0"
        foreach ($key in @($start.EnvironmentVariables.Keys)) {
            if ($key -like 'DOTNET*' -or $key -like 'PYTHON*' -or $key -like 'HOMEWORK_*') {
                $start.EnvironmentVariables.Remove($key)
            }
        }
    }
    [Diagnostics.Process]::Start($start)
}

function Close-Desktop($Process) {
    if (-not $Process.HasExited) {
        [void]$Process.CloseMainWindow()
        if (-not $Process.WaitForExit(5000)) { throw 'The desktop window did not close normally' }
    }
}

function Read-Clipboard([string]$Label) {
    Wait-For $Label {
        try { $message = [Windows.Clipboard]::GetText() }
        catch {
            if ($_.Exception.InnerException.HResult -eq -2147221040) { return }
            throw
        }
        if ($message -like "*$Label*") { $message }
    }
}

function Read-Backend([string]$Uri, [string]$Body) {
    $post = $null
    try {
        if ($Body) {
            $post = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json')
            $reply = $client.PostAsync($Uri, $post).GetAwaiter().GetResult()
        } else {
            $reply = $client.GetAsync($Uri).GetAwaiter().GetResult()
        }
        try {
            [void]$reply.EnsureSuccessStatusCode()
            $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        } finally { $reply.Dispose() }
    } finally { if ($post) { $post.Dispose() } }
}

if ($CaptureDirectory) {
    Add-Type -AssemblyName System.Drawing
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class DesktopCapture {
    [StructLayout(LayoutKind.Sequential)]
    public struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Bounds bounds);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);
}
'@
    New-Item -ItemType Directory -Path $CaptureDirectory -Force | Out-Null
}

function Save-Window($Process, $Window, [string]$Name) {
    if (-not $CaptureDirectory) { return }
    $windowHandle = $Window.Current.NativeWindowHandle
    $handle = if ($windowHandle) { [IntPtr]$windowHandle } else { $Process.MainWindowHandle }
    $oldContext = [DesktopCapture]::SetThreadDpiAwarenessContext([IntPtr](-4))
    try {
        $rect = [DesktopCapture+Bounds]::new()
        if (-not [DesktopCapture]::GetWindowRect($handle, [ref]$rect)) { throw 'Could not read the physical window bounds' }
        $bitmap = [Drawing.Bitmap]::new($rect.Right - $rect.Left, $rect.Bottom - $rect.Top)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $device = $graphics.GetHdc()
            try {
                if (-not [DesktopCapture]::PrintWindow($handle, $device, 2)) { throw 'Window capture was unsuccessful' }
            } finally { $graphics.ReleaseHdc($device) }
            $bitmap.Save((Join-Path $CaptureDirectory ($Name + '.png')), [Drawing.Imaging.ImageFormat]::Png)
        } finally { $graphics.Dispose(); $bitmap.Dispose() }
    } finally {
        if ($oldContext -ne [IntPtr]::Zero) { [void][DesktopCapture]::SetThreadDpiAwarenessContext($oldContext) }
    }
}

$artifacts = Join-Path $root 'tests\artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$artifactEntry = Get-Item -LiteralPath $artifacts -Force
if (($artifactEntry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ($artifactEntry.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected test output directory' }
$tempRoot = $artifactEntry.FullName
$scratch = Join-Path $tempRoot ('homework-desktop-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$stdout = Join-Path $scratch 'fixture.out'
$stderr = Join-Path $scratch 'fixture.err'
$fixtureScript = Join-Path $root 'tests\browser_fixture_server.py'
$previous = @{ TEMP = $env:TEMP; TMP = $env:TMP; PYTHONIOENCODING = $env:PYTHONIOENCODING;
               HOMEWORK_DESKTOP_FIXTURE = $env:HOMEWORK_DESKTOP_FIXTURE;
               HOMEWORK_DESKTOP_DAILY_FIXTURE = $env:HOMEWORK_DESKTOP_DAILY_FIXTURE;
               HOMEWORK_DESKTOP_MANAGEMENT_FIXTURE = $env:HOMEWORK_DESKTOP_MANAGEMENT_FIXTURE }
$processes = @()
$fixture = $null
$ownedBackend = $null
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(4)
$oldClipboard = $null
$usingClipboard = $false
try {
    $env:TEMP = $scratch
    $env:TMP = $scratch
    $env:PYTHONIOENCODING = 'utf-8'
    $env:HOMEWORK_DESKTOP_FIXTURE = '1'
    if ($ExerciseDaily) { $env:HOMEWORK_DESKTOP_DAILY_FIXTURE = '1' }
    if ($ExerciseManagement) { $env:HOMEWORK_DESKTOP_MANAGEMENT_FIXTURE = '1' }
    $fixture = Start-Process -FilePath $Python -ArgumentList ('-B "' + $fixtureScript + '"') `
        -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    $fixtureInfo = Wait-For 'isolated fixture port' {
        if ($fixture.HasExited) { throw (Get-Content -LiteralPath $stderr -Raw -Encoding UTF8) }
        $line = Get-Content -LiteralPath $stdout -Encoding UTF8 | Select-Object -First 1
        if ($line -and $line.EndsWith('}')) { $line | ConvertFrom-Json }
    }
    $base = 'http://127.0.0.1:' + $fixtureInfo.port
    Write-Output 'Isolated fixture listening.'
    $runtime = Read-Backend ($base + '/api/runtime')
    if ($runtime.api_version -ne 1 -or $runtime.instance_id -notmatch '^[0-9a-f]{64}$') {
        throw 'Backend handshake must identify the expected project and API generation'
    }
    $submission = Read-Backend ($base + '/api/tasks') '{"op":"preview","days":7}'
    $expected = Wait-For 'comparison preview from the real isolated API' {
        $task = Read-Backend ($base + '/api/tasks/' + $submission.task_id)
        if ($task.status -in @('done','partial') -and $task.result.ok) { $task.result }
    }
    if ($expected.message -like '*个人提醒选修作业*' -or $expected.message_personal -notlike '*个人提醒选修作业*' -or
        $expected.images.Count -lt 1) {
        throw 'The fixture must expose distinct audiences and an inline image'
    }

    Write-Output 'Comparison preview generated; opening the native window.'
    $desktop = Start-Desktop $fixtureInfo.port
    $processes += $desktop
    $window = Open-Window $desktop
    [void](Wait-For 'assignment contents' {
        $content = Find-Element $window 'DetailHeading'
        if ($content -and $content.Current.Name -like '*fixture作业*') { $content }
    })
    $list = Find-Element $window 'AssignmentList'
    if (-not $list -or $list.Current.BoundingRectangle.Width -lt 200) { throw 'The assignment list is missing' }
    Write-Output 'Native window and local assignments are visible.'
    Save-Window $desktop $window 'desktop-list'
    $search = Find-Element $window 'SearchBox'
    $value = $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue('示例手动作业')
    [void](Wait-For 'locally entered assignment details' {
        $content = Find-Element $window 'DetailHeading'
        if ($content -and $content.Current.Name -like '*示例手动作业*') { $content }
    })
    $value.SetValue('没有这条作业')
    [void](Wait-For 'empty search results' {
        $empty = Find-Element $window 'EmptyList'
        if ($empty -and -not $empty.Current.IsOffscreen) { $empty }
    })
    $value.SetValue('')
    [void](Wait-For 'assignment list restored' {
        $content = Find-Element $window 'DetailHeading'
        if ($content -and $content.Current.Name -like '*fixture作业*') { $content }
    })

    $second = Start-Desktop $fixtureInfo.port
    $processes += $second
    if (-not $second.WaitForExit(5000) -or $second.ExitCode -ne 0 -or $desktop.HasExited) {
        throw 'A second launch must activate the existing instance and exit'
    }

    Invoke-Button $window 'PreviewButton'
    try {
        [void](Wait-For 'class preview generated' {
            $copy = Find-Element $window 'CopyClass'
            if ($copy -and $copy.Current.IsEnabled) { $copy }
        })
    } catch {
        $status = Find-Element $window 'PreviewStatus'
        throw "Class preview unavailable: $($status.Current.Name)"
    }
    $clipboardSnapshot = Wait-For 'clipboard available' {
        try { @{ Data = [Windows.Clipboard]::GetDataObject() } }
        catch {
            if ($_.Exception.InnerException.HResult -ne -2147221040) { throw }
        }
    }
    $oldClipboard = $clipboardSnapshot.Data
    $usingClipboard = $true
    Invoke-Button $window 'CopyClass'
    $classPreview = Read-Clipboard '作业提醒'
    if ($classPreview.Replace("`r`n", "`n") -cne $expected.message.Replace("`r`n", "`n")) {
        throw 'The class tab must copy the unmodified class API response'
    }
    $personal = Find-Element $window 'PersonalTab'
    $personal.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Button $window 'CopyPersonal'
    $personalPreview = Read-Clipboard '我的作业提醒'
    if ($personalPreview.Replace("`r`n", "`n") -cne $expected.message_personal.Replace("`r`n", "`n")) {
        throw 'The personal tab must copy the unmodified personal API response'
    }
    Save-Window $desktop $window 'desktop-preview'

    $transform = $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $transform.Resize(760, 520)
    [void](Wait-For 'narrow preview remains reachable' {
        $button = Find-Element $window 'CopyPersonal'
        if ($button -and -not $button.Current.IsOffscreen -and
            $window.Current.BoundingRectangle.Contains($button.Current.BoundingRectangle)) { $button }
    })

    Close-Desktop $desktop
    $alive = Invoke-RestMethod -Uri ($base + '/api/runtime') -TimeoutSec 3
    if ($alive.pid -ne $runtime.pid) { throw 'Closing the desktop window must keep the backend running' }
    $reopened = Start-Desktop $fixtureInfo.port
    $processes += $reopened
    $window = Open-Window $reopened
    try {
        [void](Wait-For 'cached list after reopening' {
            $content = Find-Element $window 'DetailHeading'
            if ($content -and $content.Current.Name -like '*fixture作业*') { $content }
        } 18)
    } catch {
        $status = Find-Element $window 'ConsoleStatus'
        $detail = Find-Element $window 'DetailHeading'
        throw "Reopened window did not load the expected assignment. Status: $($status.Current.Name). Selection: $($detail.Current.Name)"
    }
    if ($ExerciseManagement -or $ExerciseParallel) {
        . (Join-Path $PSScriptRoot 'desktop_phase3_steps.ps1')
    }
    if ($ExerciseManagement) {
        Test-DesktopManagement
    }
    if ($ExerciseDaily) {
        . (Join-Path $PSScriptRoot 'desktop_phase2_steps.ps1')
        Test-DesktopDaily
    }
    if ($ExerciseParallel) {
        . (Join-Path $PSScriptRoot 'desktop_phase4_steps.ps1')
        Test-DesktopParallel
    }
    Close-Desktop $reopened

    $coldRoot = Join-Path $scratch '中文 试用项目'
    $coldData = Join-Path $coldRoot 'data'
    New-Item -ItemType Directory -Path $coldData | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $root 'data') -File | Where-Object { $_.Extension -eq '.py' } |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $coldData }
    Copy-Item -LiteralPath (Join-Path $root 'data\launch_with_python.ps1') -Destination $coldData
    if ($ExerciseParallel) {
        if (-not ($Published -or $PublishedExecutable)) { throw 'The phase 4 trial requires a self-contained package' }
        $copy = Join-Path $coldRoot 'desktop\HomeworkReminder.Desktop\bin\Release\net10.0-windows\win-x64\publish'
        New-Item -ItemType Directory -Path (Split-Path -Parent $copy) -Force | Out-Null
        Copy-Item -LiteralPath (Split-Path -Parent $exe) -Destination $copy -Recurse
        $exe = Join-Path $copy (Split-Path -Leaf $exe)
        Copy-Item -LiteralPath (Join-Path $root 'data\ui') -Destination $coldData -Recurse
        foreach ($name in @('system_panel.js','course_rules.js')) {
            Copy-Item -LiteralPath (Join-Path $root ('data\' + $name)) -Destination $coldData
        }
    }
    @{ python_path = $Python } | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $coldData 'config.json') -Encoding UTF8

    $foreign = Start-Desktop $fixtureInfo.port $coldRoot
    $processes += $foreign
    $window = Open-Window $foreign
    [void](Wait-For 'rejection of a different project on the same port' {
        $status = Find-Element $window 'ConsoleStatus'
        if ($status -and $status.Current.Name -like '*属于其他项目*') { $status }
    })
    Close-Desktop $foreign

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $coldTimer = [Diagnostics.Stopwatch]::StartNew()
    $fresh = Start-Desktop $port $coldRoot -StartBackend -CleanEnvironment:$ExerciseParallel
    $processes += $fresh
    $window = Open-Window $fresh
    try {
        $coldRuntime = Wait-For 'startup of the owned backend in a Chinese path' {
            try { Read-Backend ('http://127.0.0.1:' + $port + '/api/runtime') }
            catch {
                $state = Find-Element $window 'ConsoleStatus'
                if ($state -and $state.Current.Name -like '后台启动失败*') { throw $state.Current.Name }
            }
        } 22
    } catch {
        $status = Find-Element $window 'ConsoleStatus'
        $log = Join-Path $coldData 'server_console.log'
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding UTF8 -Tail 12 | Write-Output }
        throw "Cold startup unsuccessful: $($status.Current.Name)"
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $pathBytes = [Text.Encoding]::UTF8.GetBytes($coldData.Replace('\','/').ToLowerInvariant())
        $expectedInstance = [BitConverter]::ToString($sha.ComputeHash($pathBytes)).Replace('-','').ToLowerInvariant()
    } finally { $sha.Dispose() }
    if ($coldRuntime.instance_id -ne $expectedInstance) { throw 'The cold launch connected to the wrong project' }
    $ownedBackend = Get-Process -Id $coldRuntime.pid
    try {
        $coldList = Read-Backend ('http://127.0.0.1:' + $port + '/api/list')
        if (-not $coldList.ok -or @($coldList.rows).Count -ne 0) { throw 'Expected a successful empty list' }
        [void](Wait-For 'legitimate empty-cache state' {
            $cache = Find-Element $window 'CacheStatus'
            if ($cache -and $cache.Current.Name -eq '尚无扫描缓存') { $cache }
        })
    } catch {
        $status = Find-Element $window 'ConsoleStatus'
        foreach ($name in @('server_console.log','server_error.log')) {
            $log = Join-Path $coldData $name
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding UTF8 -Tail 12 | Write-Output }
        }
        throw "Empty-cache check failed. Window status: $($status.Current.Name). $($_.Exception.Message)"
    }
    $fresh.Refresh()
    Write-Output ('Cold window loaded in {0:F2}s; working set {1:F0} MiB.' -f
                  $coldTimer.Elapsed.TotalSeconds, ($fresh.WorkingSet64 / 1MB))
    if ($ExerciseManagement) {
        Test-DesktopLifecycle
    }
    Close-Desktop $fresh
    $ownedBackend.Refresh()
    if ($ownedBackend.HasExited) { throw 'Cold-started backend stopped when its desktop window closed' }
    Write-Output 'Desktop phase 1 passed: native layout, local list, search, both previews, clipboard, single instance, reopen, ownership and cold startup.'
} finally {
    $client.Dispose()
    foreach ($process in $processes + @($fixture, $ownedBackend)) {
        if ($process -and -not $process.HasExited) { $process.Kill(); [void]$process.WaitForExit(5000) }
    }
    if ($usingClipboard) {
        try {
            [void](Wait-For 'restore the original clipboard' {
                try {
                    if ($oldClipboard) { [Windows.Clipboard]::SetDataObject($oldClipboard, $true) }
                    else { [Windows.Clipboard]::Clear() }
                    $true
                } catch {
                    if ($_.Exception.InnerException.HResult -ne -2147221040) { throw }
                }
            } 9)
        } catch { Write-Warning "The clipboard could not be restored: $($_.Exception.Message)" }
    }
    foreach ($name in $previous.Keys) { Set-Item -LiteralPath ('Env:' + $name) -Value $previous[$name] }
    $item = Get-Item -LiteralPath $scratch -Force
    if ($item.FullName -eq $scratch -and $item.Parent.FullName -eq $tempRoot -and
        -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        -not @(Get-ChildItem -LiteralPath $scratch -Force -Recurse -Attributes ReparsePoint).Count) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
