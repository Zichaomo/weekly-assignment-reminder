param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$TrialDirectory,
    [Parameter(Mandatory)][string]$Verifier,
    [switch]$PortableValidation,
    [switch]$CanonicalOnCleanAccount
)

$ErrorActionPreference = 'Stop'
$trial = (Get-Item -LiteralPath $TrialDirectory).FullName
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts/windows-beta'))
if (!$trial.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose an installed Beta acceptance directory.'
}
$install = Join-Path $trial '中文 本地安装'
$program = Join-Path $install 'current'
$desktop = Join-Path $program 'HomeworkReminder.Desktop.exe'
$marker = Join-Path $program 'installed-runtime.json'
$local = Join-Path $trial 'Profile/Local'
$state = Join-Path $local 'BUCTHomeworkReminder/UserData'
$updates = Join-Path $state 'updates'
$workspace = Join-Path $trial ('online-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
$feed = Join-Path $workspace 'feed'
$scenario = Join-Path $workspace 'scenario.txt'
$uninstall = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$id = if ($CanonicalOnCleanAccount) { 'BUCTHomeworkReminder.Desktop' } else { 'BUCTHomeworkReminder.Desktop.BetaAcceptance' }
$registration = foreach ($entry in $id,"MSI:$id") {
    Get-ItemProperty -LiteralPath (Join-Path $uninstall $entry) -ErrorAction SilentlyContinue
}
$registration = $registration | Where-Object { ([string]$_.InstallLocation).TrimEnd('\') -eq $install } | Select-Object -First 1
if (!(Test-Path -LiteralPath $desktop -PathType Leaf) -or
    ($PortableValidation -and !(Test-Path -LiteralPath (Join-Path $install '.portable') -PathType Leaf)) -or
    (!$PortableValidation -and ([string]$registration.InstallLocation).TrimEnd('\') -ne $install)) {
    throw 'The test program does not match the selected portable or MSI trial.'
}
New-Item -ItemType Directory -Path $feed,$updates -Force | Out-Null
$report = [ordered]@{ installation = if ($PortableValidation) { 'portable' } else { 'msi' } }
$httpHandler = [Net.Http.HttpClientHandler]::new()
$httpHandler.UseProxy = $false
$http = [Net.Http.HttpClient]::new($httpHandler)
$http.Timeout = [TimeSpan]::FromSeconds(3)
$publisher = [Security.Cryptography.RSA]::Create(2048)
$tlsKey = [Security.Cryptography.RSA]::Create(2048)
$server = $null
$backend = $null
$port = 0
$identity = ''

function Wait-Condition([string]$Message, [scriptblock]$Condition, [int]$Seconds = 50) {
    $time = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($result = & $Condition) { return $result }
        Start-Sleep -Milliseconds 250
    } while ($time.Elapsed.TotalSeconds -lt $Seconds)
    throw $Message
}

function Read-Backend([int]$Port, [string]$Route, $Body = $null) {
    $url = "http://127.0.0.1:$Port$Route"
    if ($null -eq $Body) {
        return $http.GetStringAsync($url).GetAwaiter().GetResult() | ConvertFrom-Json
    }
    $payload = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
    try {
        $response = $http.PostAsync($url, $payload).GetAwaiter().GetResult()
        try {
            $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if (!$response.IsSuccessStatusCode) { throw "Backend HTTP $([int]$response.StatusCode) for $Route" }
            return $text | ConvertFrom-Json
        } finally { $response.Dispose() }
    } finally { $payload.Dispose() }
}

function Start-TrialProcess([string]$File, [string[]]$Arguments, [hashtable]$ExtraEnvironment = @{}) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = ($File -ne $desktop)
    $info.RedirectStandardError = ($File -ne $desktop)
    $info.WorkingDirectory = $workspace
    foreach ($item in $Arguments) { $info.ArgumentList.Add($item) }
    foreach ($item in $ExtraEnvironment.GetEnumerator()) { $info.Environment[$item.Key] = [string]$item.Value }
    [Diagnostics.Process]::Start($info)
}

function Get-FileIdentity([string]$File) {
    $id = & python -B -c 'import pathlib,sys; print(pathlib.Path(sys.argv[1]).stat().st_ino)' $File
    if ($LASTEXITCODE -ne 0 -or !$id) { throw "Could not read the file identity of $File." }
    return [string]$id
}

try {
    $candidate = (Get-Item -LiteralPath $Package).FullName
    $zip = [IO.Compression.ZipFile]::OpenRead($candidate)
    try {
        $entry = $zip.GetEntry('lib/app/installed-runtime.json')
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $version = ($reader.ReadToEnd() | ConvertFrom-Json).version }
        finally { $reader.Dispose() }
        $desktopEntry = $zip.GetEntry('lib/app/HomeworkReminder.Desktop.exe').Open()
        try { $publishedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($desktopEntry)) }
        finally { $desktopEntry.Dispose() }
    } finally { $zip.Dispose() }
    $file = "BUCTHomeworkReminder.Desktop-$version-full.nupkg"
    Copy-Item -LiteralPath $candidate -Destination (Join-Path $feed $file)
    $manifest = [ordered]@{
        product = 'BUCTHomeworkReminder.Desktop'
        channel = 'win'
        architecture = 'win-x64'
        version = $version
        file = $file
        size = (Get-Item -LiteralPath $candidate).Length
        sha256 = (Get-FileHash -LiteralPath $candidate).Hash.ToLowerInvariant()
    }
    $index = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))
    [IO.File]::WriteAllBytes((Join-Path $feed 'update.json'), $index)
    [IO.File]::WriteAllBytes((Join-Path $feed 'update.sig'), $publisher.SignData($index,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pss))

    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost', $tlsKey,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $names.AddIpAddress([Net.IPAddress]::Loopback)
    $request.CertificateExtensions.Add($names.Build())
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddMinutes(25))
    $certFile = Join-Path $workspace 'tls.cer'
    $certPem = Join-Path $workspace 'tls.pem'
    $tlsFile = Join-Path $workspace 'tls-key.pem'
    [IO.File]::WriteAllBytes($certFile, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    [IO.File]::WriteAllText($certPem, $cert.ExportCertificatePem())
    [IO.File]::WriteAllText($tlsFile, $tlsKey.ExportPkcs8PrivateKeyPem())
    $cert.Dispose()
    Set-Content -LiteralPath $scenario -Value 'healthy' -Encoding ascii
    $server = Start-TrialProcess (Get-Command python -CommandType Application | Select-Object -First 1).Source @(
        '-I', (Join-Path $PSScriptRoot 'windows_updates/serve_https.py'), $feed, $certPem, $tlsFile, $scenario)
    $serverPort = $server.StandardOutput.ReadLineAsync()
    if (!$serverPort.Wait(15000) -or !($serverPort.Result -match '^\d+$')) { throw 'The fixture HTTPS server did not start.' }

    $installed = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json -AsHashtable
    $report.old_version = $installed.version
    $report.new_version = $version
    $installed.update_feed = "https://127.0.0.1:$($serverPort.Result)/"
    $installed.update_public_key = $publisher.ExportSubjectPublicKeyInfoPem()
    $installed | ConvertTo-Json | Set-Content -LiteralPath $marker -Encoding utf8NoBOM

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    $env:LOCALAPPDATA = $local
    $env:APPDATA = Join-Path $trial 'Profile/Roaming'
    $env:TEMP = $workspace
    $env:TMP = $workspace
    Set-Content -LiteralPath (Join-Path $state 'backend-port.txt') -Value $port -Encoding ascii
    $backend = Start-TrialProcess (Join-Path $program 'python/python.exe') @('-B', (Join-Path $program 'data/server.py'), '--background') @{
        HOMEWORK_USER_DATA = $state; HOMEWORK_CONSOLE_PORT = $port
    }
    $before = Wait-Condition 'The installed backend did not become ready.' {
        try { Read-Backend $port '/api/runtime' } catch { $null }
    }
    $identity = $before.instance_id
    $account = Read-Backend $port '/api/settings/account'
    $account = Read-Backend $port '/api/settings/account' @{
        action = 'save'; username = 'beta-fixture'; password = [Guid]::NewGuid().ToString('N')
        expected_revision = $account.revision
    }
    if (!$account.password_saved) { throw 'The test account was not saved.' }
    Set-Content -LiteralPath (Join-Path $state 'storage_state.json') -Value '{"cookies":[],"origins":[]}' -Encoding utf8NoBOM
    $null = Read-Backend $port '/api/manual' @{
        action = 'add'; course = 'Beta 隔离验收'; title = '验收手动作业'; deadline = (Get-Date).AddDays(2).ToString('yyyy-MM-dd HH:mm')
    }
    New-Item -ItemType Directory -Path (Join-Path $state 'beta-images') | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $state 'beta-images/fixture.png'), [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Zb1sAAAAASUVORK5CYII='))
    Set-Content -LiteralPath (Join-Path $state 'push_log.jsonl') -Value '{"fixture":"no-send"}' -Encoding utf8NoBOM
    $fileHashes = @{}
    foreach ($fileName in 'config.json','storage_state.json','manual.json','beta-images/fixture.png','push_log.jsonl') {
        $fileHashes[$fileName] = (Get-FileHash -LiteralPath (Join-Path $state $fileName)).Hash
    }
    $runtimeName = 'python-runtime-' + $installed.python_runtime_id.Substring(0, 16)
    $runtimeIdentity = Get-FileIdentity (Join-Path $program 'python/vcruntime140.dll')
    $oldHash = (Get-FileHash -LiteralPath $desktop).Hash
    foreach ($case in 'interrupted','corrupt') {
        Set-Content -LiteralPath $scenario -Value $case -Encoding ascii
        & $Verifier download-https $program $state $port $identity $certFile |
            Set-Content -LiteralPath (Join-Path $workspace "$case.txt") -Encoding utf8NoBOM
        if ($LASTEXITCODE -ne 3 -or (Test-Path -LiteralPath (Join-Path $updates $file)) -or
            (Test-Path -LiteralPath (Join-Path $updates 'active.json')) -or
            @(Get-ChildItem -LiteralPath $updates -Filter '*.partial').Count) {
            throw "The $case network payload was not safely rejected."
        }
        $report[$case] = $true
    }
    Set-Content -LiteralPath $scenario -Value 'healthy' -Encoding ascii
    # The restarted desktop can inherit the verifier's output handles. Wait for the verifier process itself.
    $handoff = Start-TrialProcess (Get-Item -LiteralPath $Verifier).FullName @(
        'prepare-https', $program, $state, "$port", $identity, $certFile)
    try {
        if (!$handoff.WaitForExit(240000) -or $handoff.ExitCode -ne 0) { throw 'The real HTTPS update handoff failed.' }
    } finally { $handoff.Dispose() }
    $null = Wait-Condition 'The installed upgrade did not restart an owned backend.' {
        if (Test-Path -LiteralPath (Join-Path $updates 'active.json')) { return }
        if (!(Test-Path -LiteralPath $marker) -or (Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json).version -ne $version) { return }
        try {
            $readyPort = [int](Get-Content -LiteralPath (Join-Path $state 'backend-port.txt') -Raw)
            $runtime = Read-Backend $readyPort '/api/runtime'
            if ($runtime.instance_id -eq $identity -and $runtime.pid -ne $before.pid) { $runtime }
        } catch {}
    } 150
    $port = [int](Get-Content -LiteralPath (Join-Path $state 'backend-port.txt') -Raw)
    foreach ($fileName in $fileHashes.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $state $fileName)).Hash -ne $fileHashes[$fileName]) {
            throw "The update changed retained user data: $fileName."
        }
    }
    if (!(Read-Backend $port '/api/settings/account').password_saved -or
        !((Read-Backend $port '/api/list').rows | Where-Object title -eq '验收手动作业')) {
        throw 'The upgraded backend did not load the retained account and assignment.'
    }
    $updatedHash = (Get-FileHash -LiteralPath $desktop).Hash
    if ((Get-FileIdentity (Join-Path (Join-Path $install $runtimeName) 'vcruntime140.dll')) -ne $runtimeIdentity -or
        $updatedHash -ne $publishedHash -or $report.old_version -eq $version) {
        throw 'The runtime file identity, installed desktop checksum or application version is incorrect.'
    }
    $report.https_upgrade = $true
    $report.runtime_file_reused = $true
    $report.retained_data = $true
    $report.desktop_executable_changed = $updatedHash -ne $oldHash
    $report.updated_desktop_sha256 = $updatedHash
    Write-Output "Online acceptance passed. $workspace"
}
finally {
    if ($port -and $identity) {
        try {
            $last = Read-Backend $port '/api/runtime'
            if ($last.instance_id -eq $identity) { $null = Read-Backend $port '/api/shutdown' @{ expected_pid = $last.pid } }
        } catch {}
    }
    Get-Process -Name HomeworkReminder.Desktop -ErrorAction SilentlyContinue | Where-Object Path -eq $desktop |
        ForEach-Object { if (!$_.CloseMainWindow() -or !$_.WaitForExit(4000)) { $_.Kill() } }
    if ($backend -and !$backend.HasExited -and !$backend.WaitForExit(4000)) { $backend.Kill() }
    if ($server -and !$server.HasExited) { $server.Kill() }
    $http.Dispose()
    $tlsKey.Dispose()
    $publisher.Dispose()
    $report | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $workspace 'result.json') -Encoding utf8NoBOM
}
