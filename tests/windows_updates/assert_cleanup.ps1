param(
    [Parameter(Mandatory)][string]$Transaction,
    [Parameter(Mandatory)][string]$InstallRoot
)

$ErrorActionPreference = 'Stop'
$name = Split-Path -Leaf $Transaction
$journal = Get-Content -LiteralPath (Join-Path $Transaction 'transaction.json') -Raw | ConvertFrom-Json
if ($journal.worker -ne $name -or $journal.phase -notin 'committed','rolled-back','aborted','rejected') {
    throw 'The specified update has no terminal transaction journal.'
}
$leftovers = @(
    (Join-Path $Transaction 'candidate.nupkg'),
    (Join-Path $Transaction 'probe-profile'),
    (Join-Path $InstallRoot "stage-$name"),
    (Join-Path $InstallRoot "failed-$name")
) | Where-Object { Test-Path -LiteralPath $_ }
if ($leftovers) {
    throw ('Temporary update files remain: ' + (($leftovers | ForEach-Object { Split-Path -Leaf $_ }) -join ', '))
}
