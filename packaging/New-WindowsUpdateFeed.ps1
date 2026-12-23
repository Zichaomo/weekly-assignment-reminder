param(
    [Parameter(Mandatory)] [string] $Package,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Destination,
    [Parameter(Mandatory)] [Security.Cryptography.RSA] $SigningKey
)

$ErrorActionPreference = 'Stop'
$product = 'BUCTHomeworkReminder.Desktop'
if ($Version.Length -gt 64 -or $Version -cnotmatch '\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z') {
    throw 'Provide a SemVer release version without build metadata.'
}
if ($SigningKey.KeySize -lt 2048) { throw 'Use an RSA publisher key of at least 2048 bits.' }

$source = Get-Item -LiteralPath $Package
$fileName = "$product-$Version-full.nupkg"
if ($source.PSIsContainer -or $source.Name -cne $fileName -or $source.Length -le 0 -or $source.Length -gt 2GB) {
    throw 'Use the canonical Velopack full package for this product and version, up to 2 GiB.'
}
$output = [IO.Path]::TrimEndingDirectorySeparator($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination))
if (Test-Path -LiteralPath $output) { throw 'The feed destination already exists.' }
$parent = [IO.Path]::GetDirectoryName($output)
if (![IO.Directory]::Exists($parent)) { throw 'Create the parent directory before generating a feed.' }
$staging = Join-Path $parent ('.windows-feed-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($staging) | Out-Null
$asset = Join-Path $staging $fileName
$indexFile = Join-Path $staging 'update.json'
$signatureFile = Join-Path $staging 'update.sig'

try {
    [IO.File]::Copy($source.FullName, $asset)
    $archive = [IO.Compression.ZipFile]::OpenRead($asset)
    try {
        $nuspec = $archive.GetEntry("$product.nuspec")
        if ($null -eq $nuspec -or $nuspec.Length -gt 64KB) { throw 'The package identity is missing or invalid.' }
        $readerSettings = [Xml.XmlReaderSettings]::new()
        $readerSettings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $readerSettings.MaxCharactersInDocument = 64KB
        $entry = $nuspec.Open()
        try {
            $reader = [Xml.XmlReader]::Create($entry, $readerSettings)
            try {
                $identity = [Xml.XmlDocument]::new()
                $identity.Load($reader)
            }
            finally { $reader.Dispose() }
        }
        finally { $entry.Dispose() }
        if ($identity.package.metadata.id -cne $product -or $identity.package.metadata.version -cne $Version) {
            throw 'The NuGet identity does not match the release product and version.'
        }
        $runtime = $archive.GetEntry('lib/app/installed-runtime.json')
        if ($null -eq $runtime -or $runtime.Length -gt 16KB) { throw 'The packaged runtime manifest is missing or invalid.' }
        $runtimeReader = [IO.StreamReader]::new($runtime.Open())
        try { $runtimeInfo = $runtimeReader.ReadToEnd() | ConvertFrom-Json -Depth 8 }
        finally { $runtimeReader.Dispose() }
        if ($runtimeInfo.version -cne $Version -or $runtimeInfo.architecture -cne 'win-x64') {
            throw 'The runtime version and architecture do not match the update release.'
        }
        if ($runtimeInfo.python_layout -cne 'shared' -or $runtimeInfo.python_runtime_id -cnotmatch '^[a-f0-9]{64}$') {
            throw 'Build the update feed with a shared-runtime package from --update-only.'
        }
        foreach ($packagedFile in $archive.Entries) {
            $path = $packagedFile.FullName.Replace('\', '/')
            if ($path -match '^lib/app/(?:python/|python-runtime(?:/|-)|(?:.*/)?vcruntime140(?:_1)?\.dll$)') {
                throw 'The app update contains files belonging to the private Python runtime.'
            }
        }
        foreach ($entryName in @('HomeworkReminder.Desktop.exe', 'HomeworkReminder.UpdateWorker.exe', 'data/server.py')) {
            if ($null -eq $archive.GetEntry("lib/app/$entryName")) {
                throw "The complete package is missing $entryName."
            }
        }
    }
    finally { $archive.Dispose() }

    $size = [IO.FileInfo]::new($asset).Length
    if ($size -le 0 -or $size -gt 2GB) { throw 'The staged package size is invalid.' }
    $index = [ordered]@{
        product = $product
        channel = 'win'
        architecture = 'win-x64'
        version = $Version
        file = $fileName
        size = $size
        sha256 = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant()
    } | ConvertTo-Json -Compress
    $indexBytes = [Text.Encoding]::UTF8.GetBytes($index)
    [IO.File]::WriteAllBytes($indexFile, $indexBytes)
    [IO.File]::WriteAllBytes($signatureFile, $SigningKey.SignData($indexBytes,
        [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pss))
    [IO.Directory]::Move($staging, $output)
    Get-Item -LiteralPath $output
}
finally {
    if ([IO.Directory]::Exists($staging)) {
        foreach ($file in @($asset, $indexFile, $signatureFile)) { [IO.File]::Delete($file) }
        [IO.Directory]::Delete($staging)
    }
}
