param(
    [Parameter(Mandatory)][string]$Portable,
    [Parameter(Mandatory)][string]$Full,
    [Parameter(Mandatory)][string]$Desktop,
    [Parameter(Mandatory)][string]$Verifier,
    [string]$AppUpdatePackage,
    [switch]$SharedBaseline,
    [switch]$RequireCleanup,
    [ValidateSet('success', 'rollback', 'desktop-failure', 'interrupted', 'backend-busy', 'file-in-use')][string]$Mode = 'success'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$scratch = Join-Path (Join-Path $PSScriptRoot 'artifacts') ('switch-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
$profile = Join-Path $scratch 'Profile'
$state = Join-Path $profile 'BUCTHomeworkReminder/UserData'
$updates = Join-Path $state 'updates'
$program = Join-Path $scratch 'Program/current'
$marker = Join-Path $program 'installed-runtime.json'
$entry = Join-Path $program 'HomeworkReminder.Desktop.exe'
$keyFile = Join-Path $scratch 'publisher.pem'
$version = if ($Mode -eq 'rollback') { '0.1.0-trial.9' } else { '0.1.0-trial.8' }
if ($AppUpdatePackage) {
    if ((Split-Path $AppUpdatePackage -Leaf) -cnotmatch '^BUCTHomeworkReminder\.Desktop-(.+)-full\.nupkg$') {
        throw 'The smoke test requires a canonical Windows app update package.'
    }
    $version = $Matches[1]
}
$lock = $null
New-Item -ItemType Directory -Path $updates | Out-Null
$signer = [Security.Cryptography.RSA]::Create(2048)
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(2)

function Wait-Until([string]$Message, [scriptblock]$Check, [int]$Seconds = 25) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Check
        if ($result) { return $result }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "$Message Examine $scratch."
}

function Request-Backend([int]$Port, [string]$Route, $Body = $null) {
    $url = "http://127.0.0.1:$Port$Route"
    if ($null -eq $Body) {
        return $http.GetStringAsync($url).GetAwaiter().GetResult() | ConvertFrom-Json
    }
    $payload = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
    try {
        $response = $http.PostAsync($url, $payload).GetAwaiter().GetResult()
        try {
            [void]$response.EnsureSuccessStatusCode()
            return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        }
        finally { $response.Dispose() }
    }
    finally { $payload.Dispose() }
}

function Get-TrialDesktop {
    Get-Process -Name HomeworkReminder.Desktop -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $entry } | Select-Object -First 1
}

function Get-ProgramFileId([string]$File) {
    $id = & python -B -c 'import pathlib, sys; print(pathlib.Path(sys.argv[1]).stat().st_ino)' $File
    if ($LASTEXITCODE -ne 0 -or !$id) { throw "Could not identify $File." }
    return [string]$id
}

function Test-InterruptedSwitch([string]$OldVersion) {
    $name = [Guid]::NewGuid().ToString('N')
    $work = Join-Path $updates $name
    New-Item -ItemType Directory -Path $work | Out-Null
    $worker = Join-Path $work 'HomeworkReminder.UpdateWorker.exe'
    Copy-Item -LiteralPath (Join-Path $program 'HomeworkReminder.UpdateWorker.exe') -Destination $worker
    @{
        program = $program; userData = $state; version = $version; sha256 = ('0' * 64)
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $work 'request.json') -Encoding utf8NoBOM
    @{
        worker = $name; version = $version; oldVersion = $OldVersion; phase = 'checking'
        migratePython = $true
        steps = @('staging', 'staged', 'quiescing', 'switching', 'old-preserved', 'runtime-shared', 'checking')
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $work 'transaction.json') -Encoding utf8NoBOM
    @{ worker = $name } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $updates 'active.json') -Encoding utf8NoBOM
    $installation = (Get-Item -LiteralPath (Join-Path $scratch 'Program')).FullName
    $live = (Get-Item -LiteralPath $program).FullName
    $previous = Join-Path $installation ('rollback-' + $name)
    $shared = Join-Path $installation $runtimeDirectoryName
    if ($live -ne (Join-Path $installation 'current') -or (Split-Path $previous -Parent) -ne $installation -or
        (Split-Path $shared -Parent) -ne $installation) {
        throw 'The interrupted-switch fixture escaped its installation directory.'
    }
    [IO.Directory]::Move($live, $previous)
    [IO.Directory]::Move((Join-Path $previous 'python'), $shared)
    New-Item -ItemType Directory -Path $live | Out-Null
    @{ version = $version } | ConvertTo-Json | Set-Content -LiteralPath $marker -Encoding utf8NoBOM
    New-Item -ItemType Directory -Path (Join-Path $work 'probe-profile'),(Join-Path $installation "stage-$name") | Out-Null
    Set-Content -LiteralPath (Join-Path $work 'candidate.nupkg') -Value 'interrupted fixture' -Encoding ascii
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $work 'runtime'
    $start = [Diagnostics.ProcessStartInfo]::new($worker)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($item in 'recover', $work) { $start.ArgumentList.Add($item) }
    $recover = [Diagnostics.Process]::Start($start)
    try {
        if (!$recover.WaitForExit(40000) -or $recover.ExitCode -ne 0) {
            throw "The independent recovery entry failed. Examine $scratch."
        }
    } finally { $recover.Dispose() }
}

$port = 0
$identity = ''
$backend = $null
try {
    [IO.File]::WriteAllText($keyFile, $signer.ExportSubjectPublicKeyInfoPem())
    if ($AppUpdatePackage -and $Mode -ne 'success') { throw 'Use the packaged update only for the success case.' }
    if ($SharedBaseline -and $Mode -ne 'success') { throw 'Use the shared baseline in the success case.' }
    $fixtureMode = if ($AppUpdatePackage) { 'baseline' } else { $Mode }
    & python -B (Join-Path $PSScriptRoot 'windows_updates/build_switch_fixture.py') $Portable $Full $Desktop $scratch $keyFile $version $fixtureMode
    if ($LASTEXITCODE -ne 0) { throw 'Fixture packaging failed.' }
    $manifest = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json -AsHashtable
    $expected = if ($Mode -eq 'success') { $version } else { $manifest.version }
    $runtimeDirectoryName = 'python-runtime-' + $manifest.python_runtime_id.Substring(0, 16)
    $installedPython = Join-Path $program 'python'
    if ($SharedBaseline) {
        $installation = (Get-Item -LiteralPath (Join-Path $scratch 'Program')).FullName
        $shared = Join-Path $installation $runtimeDirectoryName
        if ((Get-Item -LiteralPath $installedPython).FullName -ne (Join-Path $installation 'current/python') -or
            (Split-Path $shared -Parent) -ne $installation) {
            throw 'The shared runtime fixture escaped its installation directory.'
        }
        [IO.Directory]::Move($installedPython, $shared)
        $manifest.python_layout = 'shared'
        $manifest | ConvertTo-Json | Set-Content -LiteralPath $marker -Encoding utf8NoBOM
        $installedPython = $shared
    }
    if ($Mode -ne 'interrupted') {
        $package = if ($AppUpdatePackage) { (Get-Item -LiteralPath $AppUpdatePackage).FullName } else {
            Join-Path $scratch "BUCTHomeworkReminder.Desktop-$version-full.nupkg"
        }
        $feed = Join-Path $scratch 'feed'
        & (Join-Path $repo 'packaging/New-WindowsUpdateFeed.ps1') -Package $package -Version $version -Destination $feed -SigningKey $signer | Out-Null
        Copy-Item -LiteralPath (Join-Path $feed (Split-Path $package -Leaf)) -Destination $updates
        @{
            Index = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $feed 'update.json')))
            Signature = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $feed 'update.sig')))
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $updates 'pending.json') -Encoding utf8NoBOM
    }

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    Set-Content -LiteralPath (Join-Path $state 'backend-port.txt') -Value $port -Encoding ascii
    $env:LOCALAPPDATA = $profile
    $env:TEMP = $scratch
    $env:TMP = $scratch
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $installedPython 'python.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = Join-Path $program 'data'
    foreach ($item in @('-B', (Join-Path $program 'data/server.py'), '--background')) { $start.ArgumentList.Add($item) }
    $start.Environment['HOMEWORK_USER_DATA'] = $state
    $start.Environment['HOMEWORK_CONSOLE_PORT'] = "$port"
    if ($Mode -eq 'backend-busy') { $start.Environment['HOMEWORK_BETA_BUSY'] = '1' }
    $backend = [Diagnostics.Process]::Start($start)
    $before = Wait-Until 'The trial backend did not start.' {
        try { Request-Backend $port '/api/runtime' } catch { $null }
    } 55
    $identity = $before.instance_id
    $due = (Get-Date).AddDays(2).ToString('yyyy-MM-dd HH:mm')
    $null = Request-Backend $port '/api/manual' @{ action = 'add'; course = '更新验收'; title = '本机更新验收作业'; deadline = $due }
    New-Item -ItemType Directory -Path (Join-Path $state 'retained-images') | Out-Null
    $files = @('manual.json', 'push_log.jsonl', 'retained-images/fixture.png')
    Set-Content -LiteralPath (Join-Path $state $files[1]) -Value '{"fixture":"no actual sending"}' -Encoding utf8NoBOM
    [IO.File]::WriteAllBytes((Join-Path $state $files[2]), [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Zb1sAAAAASUVORK5CYII='))
    $hashes = foreach ($file in $files) { (Get-FileHash -LiteralPath (Join-Path $state $file)).Hash }
    $originalRuntimeFile = Join-Path $installedPython 'vcruntime140.dll'
    $originalRuntime = Get-ProgramFileId $originalRuntimeFile
    $originalDesktop = Get-ProgramFileId $entry

    if ($Mode -eq 'interrupted') {
        $null = Request-Backend $port '/api/shutdown' @{ expected_pid = $before.pid }
        if (!$backend.WaitForExit(10000)) { throw 'The fixture backend did not exit before simulated interruption.' }
        Test-InterruptedSwitch ((Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json).version)
    }
    else {
        if ($Mode -eq 'file-in-use') {
            $lock = [IO.File]::Open((Join-Path $program 'HomeworkReminder.Desktop.dll'), 'Open', 'Read', 'Read')
        }
        $prepare = [Diagnostics.ProcessStartInfo]::new((Get-Item -LiteralPath $Verifier).FullName)
        $prepare.UseShellExecute = $false
        $prepare.CreateNoWindow = $true
        foreach ($item in 'prepare', $program, $state, "$port", $identity) { $prepare.ArgumentList.Add($item) }
        $handoff = [Diagnostics.Process]::Start($prepare)
        try {
            if (!$handoff.WaitForExit(240000)) { throw "Update handoff timed out. Examine $scratch." }
            $prepared = $handoff.ExitCode -eq 0
        } finally { $handoff.Dispose() }
        if (!$prepared -and $Mode -ne 'backend-busy') {
            $attempt = Get-ChildItem -LiteralPath $updates -Directory | Where-Object {
                Test-Path -LiteralPath (Join-Path $_.FullName 'transaction.json')
            } | Select-Object -First 1
            if ($attempt) {
                $result = Get-Content -LiteralPath (Join-Path $attempt.FullName 'transaction.json') -Raw | ConvertFrom-Json
                if ($result.phase -eq 'rejected') {
                    $live = Request-Backend $port '/api/runtime'
                    if ((Test-Path -LiteralPath (Join-Path $updates 'active.json')) -or
                        $live.pid -ne $before.pid -or
                        (Get-ProgramFileId $originalRuntimeFile) -ne $originalRuntime) {
                        throw 'Rejected staging did not preserve the live backend and original program.'
                    }
                    Write-Output 'Rejected staging preserved the live backend PID and original runtime file identity.'
                }
            }
            throw "Authenticated update handoff failed. Examine $scratch."
        }
    }
    $earlyAbort = $Mode -in 'backend-busy','file-in-use'
    $transaction = Wait-Until 'No transaction journal was written.' {
        Get-ChildItem -LiteralPath $updates -Directory | Where-Object {
            Test-Path -LiteralPath (Join-Path $_.FullName 'transaction.json')
        } | Select-Object -First 1
    }
    if ($earlyAbort) {
        $null = Wait-Until 'The update did not abort with the original version intact.' {
            if (!(Test-Path -LiteralPath (Join-Path $updates 'active.json')) -and
                (Get-Content -LiteralPath (Join-Path $transaction.FullName 'transaction.json') -Raw | ConvertFrom-Json).phase -eq 'aborted') { $true }
        } 50
        if ($lock) { $lock.Dispose(); $lock = $null }
        if ($Mode -eq 'backend-busy' -and ($prepared -or (Request-Backend $port '/api/runtime').pid -ne $before.pid)) {
            throw 'The busy backend did not remain running after rejecting the update.'
        }
    }
    $new = Wait-Until 'The supervised update did not finish.' {
        if (Test-Path -LiteralPath (Join-Path $updates 'active.json')) { return }
        if (!(Test-Path -LiteralPath $marker)) { return }
        if ((Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json).version -ne $expected) { return }
        if (!$earlyAbort -and $Mode -ne 'success' -and !(Test-Path -LiteralPath (Join-Path $updates 'failed-version.json'))) { return }
        if ($Mode -eq 'backend-busy') { $true } else { Get-TrialDesktop }
    } 200
    $verified = Wait-Until 'The restarted desktop did not reconnect to the retained assignment.' {
        $script:port = [int](Get-Content -LiteralPath (Join-Path $state 'backend-port.txt') -Raw)
        try {
            $runtime = Request-Backend $port '/api/runtime'
            $list = Request-Backend $port '/api/list'
            if ($runtime.instance_id -eq $identity -and ($runtime.pid -ne $before.pid -or $Mode -eq 'backend-busy') -and
                ($list.rows | Where-Object title -eq '本机更新验收作业')) { $true }
        } catch { }
    }
    for ($index = 0; $index -lt $files.Length; $index++) {
        if ((Get-FileHash -LiteralPath (Join-Path $state $files[$index])).Hash -ne $hashes[$index]) {
            throw "Retained data changed: $($files[$index])"
        }
    }
    if (Test-Path -LiteralPath (Join-Path $transaction.FullName 'python')) {
        throw 'The updater created an extra copy of the installed Python runtime.'
    }
    $journal = Get-Content -LiteralPath (Join-Path $transaction.FullName 'transaction.json') -Raw | ConvertFrom-Json
    $completed = if ($Mode -eq 'success') { 'committed' } elseif ($earlyAbort) { 'aborted' } else { 'rolled-back' }
    $migrated = 'runtime-shared' -in $journal.steps
    if ($journal.phase -ne $completed -or ('old-preserved' -in $journal.steps) -eq $earlyAbort -or
        $migrated -ne (!$SharedBaseline -and !$earlyAbort) -or ('checking' -in $journal.steps) -eq $earlyAbort) {
        throw 'The transaction did not record preservation, activation and the final outcome.'
    }
    $preserved = if ($Mode -ne 'success') { $program } else {
        Join-Path (Split-Path $program -Parent) ('rollback-' + $transaction.Name)
    }
    $runtimeLocation = if ($Mode -eq 'success') {
        Join-Path (Join-Path (Split-Path $program -Parent) $runtimeDirectoryName) 'vcruntime140.dll'
    } else {
        Join-Path $program 'python/vcruntime140.dll'
    }
    if ((Get-ProgramFileId $runtimeLocation) -ne $originalRuntime -or
        (Get-ProgramFileId (Join-Path $preserved 'HomeworkReminder.Desktop.exe')) -ne $originalDesktop) {
        throw 'Switching changed the identity of the preserved program or runtime.'
    }
    if ($Mode -eq 'success' -and (Test-Path -LiteralPath (Join-Path $program 'python'))) {
        throw 'The updated app contains another private Python runtime.'
    }
    if ($RequireCleanup) {
        & (Join-Path $PSScriptRoot 'windows_updates/assert_cleanup.ps1') -Transaction $transaction.FullName -InstallRoot (Split-Path $program -Parent)
    }
    "Update smoke $Mode passed. Installed version $expected. Local assignment, image and push log preserved. $scratch"
}
finally {
    if ($lock) { $lock.Dispose() }
    $desktopProcess = Get-TrialDesktop
    if ($desktopProcess -and !$desktopProcess.CloseMainWindow()) { $desktopProcess.Kill() }
    if ($identity -and $port) {
        try {
            $identityCheck = Request-Backend $port '/api/runtime'
            if ($identityCheck.instance_id -eq $identity) {
                $null = Request-Backend $port '/api/shutdown' @{ expected_pid = $identityCheck.pid }
            }
        } catch { }
    }
    if ($backend -and !$backend.HasExited -and !$backend.WaitForExit(4000)) { $backend.Kill() }
    $http.Dispose()
    $signer.Dispose()
}
