param(
    [string]$Python = (Join-Path $env:LOCALAPPDATA 'Programs\Python\Python314\python.exe'),
    [string]$Desktop = (Join-Path $PSScriptRoot '..\desktop\HomeworkReminder.Desktop\bin\Debug\net10.0-windows\HomeworkReminder.Desktop.exe')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Net.Http
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class FirstUseWindows {
    private delegate bool WindowCallback(IntPtr window, IntPtr context);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr context);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder title, int size);
    public static IntPtr Find(int process, string prefix) {
        var result = IntPtr.Zero;
        EnumWindows((window, context) => {
            int owner;
            GetWindowThreadProcessId(window, out owner);
            if (owner != process) return true;
            var title = new StringBuilder(256);
            GetWindowText(window, title, title.Capacity);
            if (!title.ToString().StartsWith(prefix, StringComparison.Ordinal)) return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }
}
'@
$root = Split-Path -Parent $PSScriptRoot
$desktop = (Get-Item -LiteralPath $Desktop).FullName
$scratch = Join-Path $root ('tests\artifacts\first-use-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
$control = Join-Path $scratch 'scenario.json'
$out = Join-Path $scratch 'server.out'
$log = Join-Path $scratch 'server.err'
$httpHandler = [Net.Http.HttpClientHandler]::new()
$httpHandler.UseProxy = $false
$http = [Net.Http.HttpClient]::new($httpHandler)
$http.Timeout = [TimeSpan]::FromSeconds(4)
$processes = @()

function Scenario([bool]$Edge, [string]$Login, [string]$Scan) {
    [IO.File]::WriteAllText($control, (@{ edge = $Edge; login = $Login; scan = $Scan } | ConvertTo-Json -Compress))
}
function Wait-Test([string]$Label, [scriptblock]$Check, [int]$Seconds = 18) {
    $time = [Diagnostics.Stopwatch]::StartNew()
    do {
        $candidate = & $Check
        if ($candidate) { return $candidate }
        Start-Sleep -Milliseconds 100
    } while ($time.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timed out waiting for $Label."
}
function Get-TestApi([string]$Path, $Request = $null) {
    $address = $base + $Path
    $content = $null
    try {
        if ($null -eq $Request) { $response = $http.GetAsync($address).GetAwaiter().GetResult() }
        else {
            $content = [Net.Http.StringContent]::new(($Request | ConvertTo-Json -Depth 8 -Compress),[Text.Encoding]::UTF8,'application/json')
            $response = $http.PostAsync($address,$content).GetAwaiter().GetResult()
        }
        try {
            [void]$response.EnsureSuccessStatusCode()
            $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        } finally { $response.Dispose() }
    } finally { if ($content) { $content.Dispose() } }
}
function Find-Control($Parent, [string]$Id) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$Id)
    $Parent.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
}
function Find-Wizard($Process) {
    if ($Process.HasExited) { throw "Desktop exited before the wizard opened ($($Process.ExitCode))." }
    $handle = [FirstUseWindows]::Find($Process.Id, '首次使用')
    if ($handle -ne [IntPtr]::Zero) { [Windows.Automation.AutomationElement]::FromHandle($handle) }
}
function Open-Desktop {
    $arguments = '--project "' + $root + '" --backend-port ' + $port + ' --attach-only'
    $start = [Diagnostics.ProcessStartInfo]::new($desktop, $arguments)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $root
    $app = [Diagnostics.Process]::Start($start)
    Write-Host "Desktop process $($app.Id) started."
    $script:processes += $app
    $app
}
function Invoke-Control($Parent, [string]$Id) {
    $button = Wait-Test $Id {
        $item = Find-Control $Parent $Id
        if ($item -and $item.Current.IsEnabled -and -not $item.Current.IsOffscreen) { $item }
    }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Close-WizardAndDesktop($App, $Wizard) {
    Invoke-Control $Wizard 'FirstUseLater'
    [void](Wait-Test 'closed wizard' { if (-not (Find-Wizard $App)) { $true } })
    $App.Refresh()
    [void]$App.CloseMainWindow()
    if (-not $App.WaitForExit(6000)) { throw 'Desktop did not close after choosing Later.' }
}

Scenario $false 'cancel' 'partial'
try {
    $fixture = Start-Process -FilePath $Python -ArgumentList ('-X utf8 -B "' + (Join-Path $PSScriptRoot 'first_use_fixture.py') + '" "' + $scratch + '"') -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $log -PassThru
    $processes += $fixture
    $port = (Wait-Test 'isolated backend' {
        if ($fixture.HasExited) { throw (Get-Content -LiteralPath $log -Raw -Encoding UTF8) }
        if (Test-Path -LiteralPath $out) {
            $line = Get-Content -LiteralPath $out -TotalCount 1
            if ($line) { $line | ConvertFrom-Json }
        }
    }).port
    $base = 'http://127.0.0.1:' + $port
    $initial = Get-TestApi '/api/first-use'
    [void](Get-TestApi '/api/settings/account' @{
        expected_revision = $initial.account.revision; action = 'save'; username = '试用验收账号'; password = 'fixture-only'
    })
    Write-Output 'Fixture ready. Opening the desktop.'
    $app = Open-Desktop
    try { $wizard = Wait-Test 'automatic first-use window' { Find-Wizard $app } }
    catch {
        $app.Refresh()
        Write-Output "Desktop window title at timeout $($app.MainWindowTitle)"
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            $main = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            $status = Find-Control $main 'ConsoleStatus'
            if ($status) { Write-Output $status.Current.Name }
        }
        throw
    }
    Write-Output 'The wizard opened automatically.'
    [void](Wait-Test 'missing Edge message' {
        $node = Find-Control $wizard 'FirstUseDetail'
        if ($node -and $node.Current.Name -like '*未找到 Microsoft Edge*') { $node }
    })
    if ((Find-Control $wizard 'FirstUsePrimary').Current.IsEnabled) { throw 'Missing Edge must prevent login.' }
    Write-Output 'Verified the missing-Edge prompt.'

    Scenario $true 'cancel' 'partial'
    Invoke-Control $wizard 'FirstUseRefresh'
    Invoke-Control $wizard 'FirstUsePrimary'
    [void](Wait-Test 'canceled login awaiting retry' {
        $state = Get-TestApi '/api/first-use'
        if (-not $state.active -and $state.error_code -eq 'login_failed') { $state }
    })
    Scenario $true 'ok' 'partial'
    Invoke-Control $wizard 'FirstUsePrimary'
    $pending = Wait-Test 'login in progress' {
        $state = Get-TestApi '/api/first-use'
        if ($state.active -and $state.stage -eq 'login') { $state }
    }
    Write-Output 'Closing the desktop during login.'
    Close-WizardAndDesktop $app $wizard
    $app = Open-Desktop
    $wizard = Wait-Test 'wizard reopened automatically' { Find-Wizard $app }
    $partial = Wait-Test 'incomplete scan kept in the wizard' {
        $state = Get-TestApi '/api/first-use'
        if (-not $state.active -and $state.error_code -eq 'incomplete_scan') { $state }
    }
    if ($partial.task_id -ne $pending.task_id -or $partial.completed -or $partial.preview) { throw 'Reopen must retain that task and withhold completion.' }
    [void](Wait-Test 'name of the missed course' {
        $node = Find-Control $wizard 'FirstUseOutcome'
        if ($node -and $node.Current.Name -like '*隔离课程乙*' -and -not $node.Current.IsOffscreen) { $node }
    })
    Write-Output 'Verified the resumed task and partial scan.'

    Scenario $true 'ok' 'complete'
    Invoke-Control $wizard 'FirstUsePrimary'
    $ready = Wait-Test 'both local previews' {
        $state = Get-TestApi '/api/first-use'
        if (-not $state.active -and $state.stage -eq 'ready') { $state }
    }
    if ($ready.preview.sent -or $ready.preview.count_personal -ne 1 -or -not $ready.preview.message -or -not $ready.preview.message_personal) {
        throw 'Both unsent preview variants are required.'
    }
    foreach ($pair in @(@('FirstUseClass','FirstUseClassText'), @('FirstUsePersonal','FirstUsePersonalText'))) {
        $tab = Wait-Test $pair[0] {
            $item = Find-Control $wizard $pair[0]
            if ($item -and $item.Current.IsEnabled) { $item }
        }
        $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $visible = Wait-Test $pair[1] {
            $item = Find-Control $wizard $pair[1]
            if ($item -and -not $item.Current.IsOffscreen) { $item }
        }
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text)
        $textParts = @($visible.FindAll([Windows.Automation.TreeScope]::Descendants,$condition))
        if (-not ($textParts | Where-Object {$_.Current.Name -like '*首次使用验收作业*' -and -not $_.Current.IsOffscreen})) {
            throw 'The native preview does not show the fixture assignment.'
        }
    }
    Invoke-Control $wizard 'FirstUsePrimary'
    [void](Wait-Test 'explicitly completed first use' {
        if ((Get-TestApi '/api/first-use').completed -and -not (Find-Wizard $app)) { $true }
    })
    $actual = (Get-Content -LiteralPath (Join-Path $scratch 'workflow.log') -Encoding UTF8) -join ','
    if ($actual -ne 'login,login,refresh-courses,fetch,fetch,preview') { throw "Unexpected steps $actual" }
    Write-Output 'Native first use passed: missing Edge, canceled login, reopen, partial scan, resume, two previews and explicit completion.'
} finally {
    $http.Dispose()
    foreach ($process in $processes) {
        if (-not $process.HasExited) {
            [void]$process.CloseMainWindow()
            if (-not $process.WaitForExit(1500)) { $process.Kill() }
        }
    }
}
