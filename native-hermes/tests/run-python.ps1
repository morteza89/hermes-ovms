#requires -Version 5.1
param(
    [Parameter(Mandatory)][string]$Python,
    [string]$Package = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (!$Package) { $Package = Join-Path $PSScriptRoot '..\..\dist\Hermes-Intel-Unofficial-IsvCandidate.zip' }
$work = Join-Path "$PSScriptRoot\..\..\dist" ('py-' + [guid]::NewGuid().ToString('N').Substring(0,8))
$previous = $env:HERMES_TEST_SOURCE
try {
    $null = [IO.Directory]::CreateDirectory($work)
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $Package).Path)
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('source.zip'),"$work\source.zip")
    } finally { $archive.Dispose() }
    $source = Join-Path $work 'source'
    $null = [IO.Directory]::CreateDirectory($source)
    & tar.exe -xf "$work\source.zip" -C $source --exclude=website --exclude=docs
    if ($LASTEXITCODE) { throw 'Candidate source extraction failed' }
    $env:HERMES_TEST_SOURCE = (Get-Item $source).FullName
    foreach ($test in @('provider_native.py','voice_native.py')) {
        & $Python -IB "$PSScriptRoot\$test"
        if ($LASTEXITCODE) { throw "$test failed ($LASTEXITCODE)" }
    }
} finally {
    $env:HERMES_TEST_SOURCE = $previous
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
