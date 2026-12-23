param(
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][string]$TrialDirectory,
    [ValidateSet('Install', 'Uninstall', 'Reinstall')][string]$Action = 'Install',
    [switch]$CanonicalOnCleanAccount
)

$ErrorActionPreference = 'Stop'
$title = if ($CanonicalOnCleanAccount) { '每周作业提醒' } else { '每周作业提醒 Beta 验收' }
$id = if ($CanonicalOnCleanAccount) { 'BUCTHomeworkReminder.Desktop' } else { 'BUCTHomeworkReminder.Desktop.BetaAcceptance' }
$trial = [IO.Path]::GetFullPath($TrialDirectory)
$testRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts/windows-beta'))
if (!$trial.StartsWith($testRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose a trial inside tests/artifacts/windows-beta.'
}
$installer = (Get-Item -LiteralPath $Msi).FullName
$install = Join-Path $trial '中文 本地安装'
$logs = Join-Path $trial 'install-logs'
$state = Join-Path $trial 'Profile/Local/BUCTHomeworkReminder/UserData'
$uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$key = Join-Path $uninstallRoot "MSI:$id"
$setupKey = Join-Path $uninstallRoot $id
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$title.lnk"
$security = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($security.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The acceptance process must use a non-elevated Windows token.'
}

function Invoke-MsiCom($Object, [string]$Method, [object[]]$Arguments = @()) {
    $Object.GetType().InvokeMember($Method, [Reflection.BindingFlags]::InvokeMethod, $null, $Object, $Arguments)
}

function Read-MsiProperty($Database, [string]$Property) {
    $query = ("SELECT {0}Value{0} FROM {0}Property{0} WHERE {0}Property{0} = '{1}'" -f [char]96, $Property)
    $view = Invoke-MsiCom $Database 'OpenView' @($query)
    try {
        $null = Invoke-MsiCom $view 'Execute'
        $record = Invoke-MsiCom $view 'Fetch'
        if ($record) {
            return $record.GetType().InvokeMember('StringData', [Reflection.BindingFlags]::GetProperty, $null, $record, @(1))
        }
    }
    finally { $null = Invoke-MsiCom $view 'Close' }
}

$engine = New-Object -ComObject WindowsInstaller.Installer
$database = Invoke-MsiCom $engine 'OpenDatabase' @($installer, 0)
$productCode = Read-MsiProperty $database 'ProductCode'
if ((Read-MsiProperty $database 'ProductName') -cne $title -or (Read-MsiProperty $database 'RustAppId') -cne $id -or
    $productCode -notmatch '^\{[0-9A-Fa-f-]{36}\}$') {
    throw 'The MSI does not match the requested test product.'
}

function Assert-InstalledTrial {
    $entry = Get-ItemProperty -LiteralPath $key
    if ($entry.DisplayName -cne $title -or ([string]$entry.InstallLocation).TrimEnd('\') -ne $install -or
        $entry.UninstallString -notmatch [regex]::Escape($productCode)) {
        throw 'The registered MSI does not match the test directory and ProductCode.'
    }
}

New-Item -ItemType Directory -Path $logs -Force | Out-Null
$report = [ordered]@{
    action = $Action
    elevated = $false
    product_code = $productCode
    installer_sha256 = (Get-FileHash -LiteralPath $installer).Hash.ToLowerInvariant()
    signature = (Get-AuthenticodeSignature -LiteralPath $installer).Status.ToString()
    security_processes = @(Get-Process -Name 360tray,ZhuDongFangYu -ErrorAction SilentlyContinue | Select-Object ProcessName,Id)
}
try {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:WINDIR 'System32/msiexec.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Environment['LOCALAPPDATA'] = Join-Path $trial 'Profile/Local'
    $start.Environment['APPDATA'] = Join-Path $trial 'Profile/Roaming'
    $arguments = if ($Action -eq 'Uninstall') {
        Assert-InstalledTrial
        @('/x', $productCode)
    }
    else {
        if ((Test-Path -LiteralPath $key) -or (Test-Path -LiteralPath $setupKey) -or (Test-Path -LiteralPath $shortcut) -or
            (Test-Path -LiteralPath (Join-Path $install 'current'))) {
            throw 'An acceptance installation or shortcut already exists.'
        }
        @('/i', $installer, "VELOPACK_INSTALLDIR=$install")
    }
    foreach ($argument in ($arguments + @('/qn', '/norestart', '/l*v', (Join-Path $logs "$Action.msi.log")))) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    if (!$process.WaitForExit(120000)) { throw 'Windows Installer exceeded the acceptance time limit.' }
    $report.exit_code = $process.ExitCode
    if ($process.ExitCode -ne 0) { throw "Windows Installer exited with $($process.ExitCode)." }
    $report.registered = Test-Path -LiteralPath $key
    $report.shortcut = Test-Path -LiteralPath $shortcut -PathType Leaf
    $report.program_files = Test-Path -LiteralPath (Join-Path $install 'current/HomeworkReminder.Desktop.exe')
    $report.user_data = Test-Path -LiteralPath $state -PathType Container
    if ($Action -eq 'Uninstall') {
        $report.remaining_top_level = @(Get-ChildItem -LiteralPath $install -Force -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
        if ($report.registered -or $report.shortcut -or $report.program_files -or !$report.user_data) {
            throw 'Uninstall did not satisfy the preservation and removal assertions.'
        }
    }
    else {
        Assert-InstalledTrial
        $report.program_version = (Get-Content -LiteralPath (Join-Path $install 'current/installed-runtime.json') -Raw | ConvertFrom-Json).version
        if (!$report.shortcut -or !$report.program_files) { throw 'Windows Installer did not install the launcher and desktop files.' }
    }
    $report.passed = $true
}
finally {
    $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $logs "$Action.json") -Encoding utf8NoBOM
}
