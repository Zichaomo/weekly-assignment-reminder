param(
    [Parameter(Mandatory)] [string] $Package,
    [Parameter(Mandatory)] [string] $Verifier,
    [string] $Python = (Get-Command python -CommandType Application | Select-Object -First 1).Source
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$scratch = Join-Path (Join-Path $PSScriptRoot 'artifacts') ('windows-update-feed-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$feed = Join-Path $scratch 'feed'
$publicKey = Join-Path $scratch 'update-public.pem'
$signer = [Security.Cryptography.RSA]::Create(2048)
try {
    if ((Split-Path $Package -Leaf) -cnotmatch '^BUCTHomeworkReminder\.Desktop-(.+)-full\.nupkg$') {
        throw 'The HTTPS test requires a canonical Windows app update package.'
    }
    $releaseVersion = $Matches[1]
    $makeFeed = Join-Path $root 'packaging/New-WindowsUpdateFeed.ps1'
    if (!(Test-Path -LiteralPath $makeFeed -PathType Leaf)) { throw 'The release-feed producer is missing.' }
    $wrongDirectory = Join-Path $scratch 'wrong-architecture'
    New-Item -ItemType Directory -Path $wrongDirectory | Out-Null
    $wrongPackage = Join-Path $wrongDirectory 'BUCTHomeworkReminder.Desktop-0.1.0-trial.6-full.nupkg'
    $archive = [IO.Compression.ZipFile]::Open($wrongPackage, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = @{
            'BUCTHomeworkReminder.Desktop.nuspec' = '<package><metadata><id>BUCTHomeworkReminder.Desktop</id><version>0.1.0-trial.6</version></metadata></package>'
            'lib/app/installed-runtime.json' = '{"version":"0.1.0-trial.6","architecture":"win-arm64"}'
        }
        foreach ($file in $files.GetEnumerator()) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry($file.Key).Open())
            try { $writer.Write($file.Value) }
            finally { $writer.Dispose() }
        }
    }
    finally { $archive.Dispose() }
    $wrongFeed = Join-Path $scratch 'invalid-feed'
    try { & $makeFeed -Package $wrongPackage -Version '0.1.0-trial.6' -Destination $wrongFeed -SigningKey $signer }
    catch { if ($_.Exception.Message -notlike '*runtime version and architecture*') { throw } }
    if (Test-Path -LiteralPath $wrongFeed) { throw 'The release-feed producer signed a package for the wrong architecture.' }
    [IO.File]::WriteAllText($publicKey, $signer.ExportSubjectPublicKeyInfoPem())
    & $makeFeed -Package $Package -Version $releaseVersion -Destination $feed -SigningKey $signer

    $env:TEMP = $scratch
    $env:TMP = $scratch
    & $Verifier $feed $publicKey $Python (Join-Path $PSScriptRoot 'windows_updates/serve_https.py')
    if ($LASTEXITCODE -ne 0) { throw "The HTTPS update verification failed ($LASTEXITCODE)." }
}
finally {
    $signer.Dispose()
}
