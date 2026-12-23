param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$TrialDirectory,
    [switch]$PortableArchive,
    [switch]$StandaloneArchive,
    [switch]$ReuseExtraction,
    [switch]$ExpectFirstUse,
    [switch]$ExpectUpdatePanel,
    [ValidatePattern('^[A-Za-z0-9.]+$')][string]$ProductId = 'BUCTHomeworkReminder.Desktop',
    [string]$ProductTitle = '每周作业提醒'
)
$ErrorActionPreference = 'Stop'
$installerPath = (Get-Item -LiteralPath $Installer).FullName
$trial = [IO.Path]::GetFullPath($TrialDirectory)
$install = Join-Path $trial '中文 本地安装'
if ($ReuseExtraction) {
    if ($PortableArchive -or $StandaloneArchive -or
        -not (Test-Path -LiteralPath (Join-Path $install 'current\installed-runtime.json') -PathType Leaf)) {
        throw 'Choose an extracted Setup trial directory when using -ReuseExtraction.'
    }
} elseif (Test-Path -LiteralPath $trial) { throw 'Choose a new trial directory.' }

$local = Join-Path $trial 'Profile\Local'
$roaming = Join-Path $trial 'Profile\Roaming'
$temp = Join-Path $trial 'Temp'
$userData = Join-Path $local 'BUCTHomeworkReminder\UserData'
New-Item -ItemType Directory -Path $userData,$roaming,$temp -Force | Out-Null

Add-Type -AssemblyName System.Net.Http
if ($ExpectFirstUse -or $ExpectUpdatePanel) {
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class InstallerSmokeWindow {
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint command);
}
'@
}
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(3)

function Start-Isolated([string]$File, [string]$Arguments = '', [switch]$Visible, [switch]$PythonProbe) {
    $start = [Diagnostics.ProcessStartInfo]::new($File, $Arguments)
    $start.WorkingDirectory = $trial
    $start.UseShellExecute = $false
    $start.CreateNoWindow = -not $Visible
    foreach ($name in @($start.EnvironmentVariables.Keys)) {
        if ($name -match '^(DOTNET|PYTHON|HOMEWORK_|BUCT_)') { $start.EnvironmentVariables.Remove($name) }
    }
    $start.EnvironmentVariables['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
    $start.EnvironmentVariables['LOCALAPPDATA'] = $local
    $start.EnvironmentVariables['APPDATA'] = $roaming
    $start.EnvironmentVariables['TEMP'] = $temp
    $start.EnvironmentVariables['TMP'] = $temp
    if ($PythonProbe) { $start.EnvironmentVariables['HOMEWORK_USER_DATA'] = $userData }
    [Diagnostics.Process]::Start($start)
}

function Wait-Exit($Process, [int]$Seconds, [string]$Action) {
    if (-not $Process.WaitForExit($Seconds * 1000)) { throw "$Action timed out." }
    if ($Process.ExitCode -ne 0) { throw "$Action failed with exit code $($Process.ExitCode)." }
}

function Get-SetupDiagnostics($Process, [string]$Log) {
    $content = if (Test-Path -LiteralPath $Log) { Get-Content -LiteralPath $Log -Raw -Encoding UTF8 } else { '' }
    $portableLauncher = Join-Path $install ($ProductTitle + '.exe')
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    $shortcutState = 'missing'
    try {
        $shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) ($ProductTitle + '.lnk')
        if (Test-Path -LiteralPath $shortcut -ErrorAction Stop) {
            $shell = New-Object -ComObject WScript.Shell
            $target = $shell.CreateShortcut($shortcut).TargetPath
            $shortcutState = if ($target -eq $portableLauncher) { 'trial' } else { 'other' }
        }
    } catch { $shortcutState = 'unreadable' }

    $uninstallState = 'missing'
    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("Software\Microsoft\Windows\CurrentVersion\Uninstall\$ProductId")
        if ($key) {
            try {
                $location = ([string]$key.GetValue('InstallLocation')).TrimEnd('\')
                $uninstallState = if (-not $location) { 'incomplete' } elseif ($location -eq $install) { 'trial' } else { 'other' }
            } finally { $key.Dispose() }
        }
    } catch { $uninstallState = 'unreadable' }

    [ordered]@{
        caller_elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        installer_started = $null -ne $Process
        exit_code = if ($Process -and $Process.HasExited) { $Process.ExitCode } else { $null }
        payload_extracted = Test-Path -LiteralPath (Join-Path $install 'current\installed-runtime.json') -PathType Leaf
        install_hook_completed = $content -match 'Hook executed successfully'
        shortcut_save_failed = $content -match 'Failed to save shortcut'
        uninstall_write_attempted = $content -match 'Writing uninstall registry key'
        access_denied_reported = $content -match '0x80070005|os error 5\)|ERROR_ACCESS_DENIED|Access is denied|拒绝访问'
        setup_reported_success = $content -match 'Installation completed successfully!'
        start_menu = $shortcutState
        uninstall = $uninstallState
    }
}

function Read-Loopback([int]$Port, [string]$Route, [string]$Body = '') {
    $content = $null
    try {
        $url = "http://127.0.0.1:$Port$Route"
        if ($Body) {
            $content = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json')
            $response = $http.PostAsync($url, $content).GetAwaiter().GetResult()
        } else { $response = $http.GetAsync($url).GetAwaiter().GetResult() }
        try {
            [void]$response.EnsureSuccessStatusCode()
            $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        } finally { $response.Dispose() }
    } finally { if ($content) { $content.Dispose() } }
}

function Wait-Local([string]$Action, [scriptblock]$Until, [int]$Seconds = 25) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Until
        if ($result) { return $result }
        Start-Sleep -Milliseconds 250
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "$Action timed out."
}

function Dismiss-FirstUse($Process, [switch]$KeepOpen) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, 'FirstUseLater')
    $button = Wait-Local 'Automatic first-use wizard' {
        $Process.Refresh()
        if ($Process.HasExited) { throw 'Installed WPF exited before opening first use.' }
        $window = $Process.MainWindowHandle
        if ($window -eq [IntPtr]::Zero) { return }
        $dialog = [InstallerSmokeWindow]::GetWindow($window, 6)  # GW_ENABLEDPOPUP
        if ($dialog -eq [IntPtr]::Zero) { $dialog = $window }
        $root = [Windows.Automation.AutomationElement]::FromHandle($dialog)
        $later = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if ($later -and $later.Current.IsEnabled -and -not $later.Current.IsOffscreen) { $later }
    }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    if ($KeepOpen) { return }
    [void](Wait-Local 'Dismissed first-use window' {
        $Process.Refresh()
        if ($Process.CloseMainWindow()) { $true }
    })
}

function Find-InstallerControl($Root, [string]$Id) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $Root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}

function Assert-UpdatePanel($Process) {
    $open = Wait-Local 'Enabled management button' {
        $Process.Refresh()
        if ($Process.HasExited -or $Process.MainWindowHandle -eq [IntPtr]::Zero) { return }
        $main = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
        $button = Find-InstallerControl $main 'OpenManagement'
        if ($button -and $button.Current.IsEnabled) { $button }
    }
    $open.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $manager = Wait-Local 'Management dialog' {
        $popup = [InstallerSmokeWindow]::GetWindow($Process.MainWindowHandle, 6)
        if ($popup -eq [IntPtr]::Zero) { return }
        $root = [Windows.Automation.AutomationElement]::FromHandle($popup)
        if ($root.Current.AutomationId -eq 'ManagementWindow') { $root }
    }
    $tab = Find-InstallerControl $manager 'RuntimeTab'
    $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    [void](Wait-Local 'Visible installed application update status' {
        $summary = Find-InstallerControl $manager 'ApplicationUpdateSummary'
        if ($summary -and -not $summary.Current.IsOffscreen -and
            $summary.Current.Name -match '当前安装版本' -and $summary.Current.Name -match '未配置应用更新') { $true }
    })
    if (Find-InstallerControl $manager 'UpdateBackend') { throw 'The installed pane exposed the source reload action.' }
    $close = Find-InstallerControl $manager 'CloseManagement'
    $close.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Output 'The visible installed application update panel reports the current version and missing publisher configuration.'
}

$sourceBefore = try { Read-Loopback 8277 '/api/runtime' } catch { $null }
$collision = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$collision.Start()
$foreignPort = $collision.LocalEndpoint.Port
Set-Content -LiteralPath (Join-Path $userData 'backend-port.txt') -Value $foreignPort -Encoding ascii
$started = @()
$runtime = $null
$port = $null
try {
    if ($PortableArchive -or $StandaloneArchive) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($installerPath, $install)
    } elseif (-not $ReuseExtraction) {
        $setupLog = Join-Path $trial 'setup.log'
        $setupArgs = '--silent --verbose --installto "' + $install + '" --log "' + $setupLog + '"'
        $setup = $null
        try {
            $setup = Start-Isolated $installerPath $setupArgs
            $started += $setup
            Wait-Exit $setup 70 'Silent offline install'
        } finally {
            $diagnostics = Get-SetupDiagnostics $setup $setupLog
            $diagnostics | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $trial 'setup-diagnostics.json') -Encoding UTF8
        }
        if ($diagnostics.start_menu -ne 'trial' -or $diagnostics.uninstall -ne 'trial') {
            throw 'Setup did not register both the Start menu shortcut and the uninstall entry for this trial.'
        }
    }
    $payload = if ($StandaloneArchive) { $install } else { Join-Path $install 'current' }
    $codeFilesBefore = @(Get-ChildItem -LiteralPath (Join-Path $payload 'data') -File -Recurse | Select-Object -ExpandProperty FullName)
    $exe = (Get-Item -LiteralPath (Join-Path $payload 'HomeworkReminder.Desktop.exe')).FullName
    $window = Start-Isolated $exe -Visible
    $started += $window
    $runtime = Wait-Local 'Installed backend and window' {
        if ($window.HasExited) { throw 'Installed WPF exited before it was ready.' }
        $window.Refresh()
        $candidate = [int](Get-Content -LiteralPath (Join-Path $userData 'backend-port.txt') -Raw)
        if ($candidate -eq $foreignPort -or $candidate -eq 8277 -or $window.MainWindowHandle -eq [IntPtr]::Zero) { return }
        try {
            $response = Read-Loopback $candidate '/api/runtime'
            if ($response.ok -and $response.installed) { @{ State = $response; Port = $candidate } }
        } catch { }
    }
    $port = $runtime.Port
    $state = $runtime.State
    $initial = Read-Loopback $port '/api/list'
    if (-not $initial.ok -or @($initial.rows).Count) { throw 'New install must load its own empty data.' }
    $envInfo = Read-Loopback $port '/api/setup'
    $privateExe = Join-Path $payload 'python\python.exe'
    if (-not $envInfo.installed -or $envInfo.python_path -ne $privateExe -or -not $envInfo.pillow -or -not $envInfo.playwright) {
        throw 'The backend was not running with its bundled Python and dependencies.'
    }
    if ((Read-Loopback $port '/api/schedule?refresh=1').available) {
        throw 'Trial package must not operate on the source project scheduled tasks.'
    }
    if ($ExpectFirstUse) {
        $firstUse = Read-Loopback $port '/api/first-use'
        if ($firstUse.stage -ne 'login' -or $firstUse.completed -or $firstUse.account.password_saved) {
            throw 'Packaged first use must begin with a clean school account.'
        }
        try {
            [void](Read-Loopback $port '/api/first-use' '{"action":"complete"}')
            throw 'Packaged first use must reject completion before preview.'
        } catch [System.Net.Http.HttpRequestException] {
            if ($_.Exception.Message -notmatch '\b400\b') { throw }
        }
    }
    $due = (Get-Date).AddDays(2).ToString('yyyy-MM-dd') + ' 23:59'
    $draft = @{ action = 'add'; course = '打包验收'; title = '仅本机测试的作业'; deadline = $due; note = '' } | ConvertTo-Json -Compress
    if (-not (Read-Loopback $port '/api/manual' $draft).ok) { throw 'Could not add a local trial assignment.' }
    if ($ExpectFirstUse) { Dismiss-FirstUse $window -KeepOpen:$ExpectUpdatePanel }
    if ($ExpectUpdatePanel) {
        Assert-UpdatePanel $window
        [void](Wait-Local 'Close after update panel' { if ($window.CloseMainWindow()) { $true } })
    } elseif (-not $ExpectFirstUse) { [void]$window.CloseMainWindow() }
    Wait-Exit $window 6 'Close installed WPF'
    $entry = if ($StandaloneArchive) { Get-Item -LiteralPath $exe } else {
        Get-ChildItem -LiteralPath $install -File -Filter '*.exe' |
            Where-Object Name -ne 'Update.exe' | Select-Object -First 1
    }
    if (-not $entry) { throw 'Windows public package launcher is missing.' }
    $launcher = Start-Isolated $entry.FullName -Visible
    $started += $launcher
    $window = Wait-Local 'Reopen from the public package launcher' {
        Get-Process -Name 'HomeworkReminder.Desktop' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq $exe -and $_.MainWindowHandle -ne [IntPtr]::Zero } | Select-Object -First 1
    }
    $started += $window
    if ((Read-Loopback $port '/api/runtime').pid -ne $state.pid) { throw 'Reopening must reuse its own active backend.' }
    if (-not ((Read-Loopback $port '/api/list').rows | Where-Object title -eq '仅本机测试的作业')) { throw 'Reopen lost the local assignment.' }
    $duplicate = Start-Isolated $exe -Visible
    $started += $duplicate
    Wait-Exit $duplicate 12 'Repeated desktop launch'
    if ($window.HasExited -or (Read-Loopback $port '/api/runtime').pid -ne $state.pid) {
        throw 'The repeated launch replaced the isolated desktop or its backend.'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $userData 'manual.json')) -or
        -not (Test-Path -LiteralPath (Join-Path $userData 'cache\homework.sqlite3')) -or
        (Test-Path -LiteralPath (Join-Path $payload 'data\manual.json'))) {
        throw 'Application code and user data were not isolated.'
    }

    $probe = Join-Path $trial 'probe.py'
    @'
import io, os, pathlib, subprocess, sys
from PIL import Image
from playwright.sync_api import sync_playwright
from runtime_paths import USER_DATA
assert sys.flags.isolated and pathlib.Path(sys.executable).parent.name == 'python'
assert USER_DATA == pathlib.Path(os.environ['HOMEWORK_USER_DATA']).resolve()
output = io.BytesIO()
Image.new('RGB', (3, 2)).save(output, 'PNG')
assert Image.open(io.BytesIO(output.getvalue())).size == (3, 2)
with sync_playwright() as playwright:
    browser = playwright.chromium.launch(channel='msedge', headless=True, timeout=15000,
                                         args=['--disable-background-networking'])
    page = browser.new_page()
    page.route('**/*', lambda route: route.abort())
    page.set_content('<main>offline smoke</main>')
    assert page.locator('main').inner_text() == 'offline smoke'
    browser.close()
child = r"from runtime_paths import USER_DATA; (USER_DATA / 'windowless-child.txt').write_text('ok')"
subprocess.run([str(pathlib.Path(sys.executable).with_name('pythonw.exe')), '-B', '-c', child],
               check=True, timeout=10)
assert (USER_DATA / 'windowless-child.txt').read_text() == 'ok'
'@ | Set-Content -LiteralPath $probe -Encoding UTF8
    $probeProcess = Start-Isolated $privateExe ('-B "' + $probe + '"') -PythonProbe
    $started += $probeProcess
    Wait-Exit $probeProcess 32 'Private Python, Pythonw, Pillow and offline Edge smoke'
    $restartBody = @{ expected_pid = $state.pid; expected_version = $state.disk_version } | ConvertTo-Json -Compress
    if (-not (Read-Loopback $port '/api/runtime/update' $restartBody).ok) { throw 'Installed backend could not restart.' }
    $runtime.State = Wait-Local 'Restart with the same installed identity' {
        try {
            $reply = Read-Loopback $port '/api/runtime'
            if ($reply.ok -and $reply.pid -ne $state.pid -and $reply.instance_id -eq $state.instance_id) { $reply }
        } catch { }
    }
    if (-not ((Read-Loopback $port '/api/list').rows | Where-Object title -eq '仅本机测试的作业')) {
        throw 'Installed backend restart lost the local assignment.'
    }
    if ($sourceBefore) {
        $after = Read-Loopback 8277 '/api/runtime'
        if ($sourceBefore.pid -ne $after.pid -or $sourceBefore.instance_id -ne $after.instance_id) {
            throw 'Installed trial changed the source backend.'
        }
        Write-Output 'The source listener on port 8277 kept its original process and identity.'
    }
    $codeFilesAfter = @(Get-ChildItem -LiteralPath (Join-Path $payload 'data') -File -Recurse | Select-Object -ExpandProperty FullName)
    if (Compare-Object $codeFilesBefore $codeFilesAfter) { throw 'The application wrote new files in the packaged backend directory.' }
    $installedSize = (Get-ChildItem -LiteralPath $install -Recurse -File | Measure-Object Length -Sum).Sum
    $mode = if ($StandaloneArchive) { 'Standalone archive' } elseif ($PortableArchive) { 'Portable package' }
            elseif ($ReuseExtraction) { 'Extracted installer payload' } else { 'Installer' }
    Write-Output "$mode smoke passed. Windows $([Environment]::OSVersion.Version). Archive bytes $((Get-Item -LiteralPath $installerPath).Length). Expanded bytes $installedSize."
} finally {
    if ($runtime -and $port) {
        try { [void](Read-Loopback $port '/api/shutdown' ('{"expected_pid":' + $runtime.State.pid + '}')) } catch { }
    }
    foreach ($process in $started) {
        if ($process -and -not $process.HasExited) {
            [void]$process.CloseMainWindow()
            if (-not $process.WaitForExit(3000)) { $process.Kill() }
        }
    }
    $collision.Stop()
    $http.Dispose()
}
