#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$Root = "$env:LOCALAPPDATA\HermesIntelOvms",
    [string[]]$SourceRoot = @(),
    [switch]$Offline
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression

function Assert-PlainPath([string]$Path) {
    for ($cursor = $Path; $cursor; $cursor = [IO.Path]::GetDirectoryName($cursor)) {
        try { $attrs = [IO.File]::GetAttributes($cursor) }
        catch [IO.FileNotFoundException] { continue }
        catch [IO.DirectoryNotFoundException] { continue }
        if ($attrs -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing reparse point: $cursor" }
    }
}
function Assert-Hash($Path,$Hash) {
    $stream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
    finally { $sha.Dispose(); $stream.Dispose() }
    if ($actual -cne $Hash) { throw "SHA-256 mismatch: $Path" }
}
function Assert-Asset($Path,$Asset) {
    Assert-PlainPath $Path
    if ([IO.FileInfo]::new($Path).Length -ne [long]$Asset.Size) { throw "Size mismatch: $Path" }
    Assert-Hash $Path $Asset.Hash
}
function Install-Asset($Path,$Asset) {
    Assert-PlainPath $Path
    if ([IO.File]::Exists($Path)) { Assert-Asset $Path $Asset; return }
    if ($published) { throw "Missing published asset: $Path" }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    $temp = "$Path.$([guid]::NewGuid().ToString('N')).part"
    try {
        $local = $null
        foreach ($mirror in $SourceRoot) {
            foreach ($candidate in @((Join-Path $mirror $Asset.Path),(Join-Path $mirror $Asset.Hash))) {
                if ([IO.File]::Exists($candidate)) { $local = $candidate; break }
            }
            if (!$local) { $local = [IO.Directory]::EnumerateFiles($mirror,"*-$($Asset.Hash).blob") | Select-Object -First 1 }
            if ($local) { break }
        }
        if ($local) { [IO.File]::Copy($local,$temp) }
        elseif ($Offline) { throw "Offline source missing: $($Asset.Path)" }
        else {
            Write-Host "Downloading $($Asset.Path) ($($Asset.Size) bytes)"
            & "$env:SystemRoot\System32\curl.exe" --disable --fail --location --proto '=https' --proto-redir '=https' --retry 3 --max-filesize $Asset.Size --output $temp $Asset.Url
            if ($LASTEXITCODE -ne 0) { throw "Download failed: $($Asset.Path) (curl $LASTEXITCODE)" }
        }
        Assert-Asset $temp $Asset
        [IO.File]::Move($temp,$Path)
    } finally { [IO.File]::Delete($temp) }
}
function Set-ExactBytes($Path,[byte[]]$Bytes) {
    Assert-PlainPath $Path
    if ([IO.File]::Exists($Path)) {
        if ([IO.FileInfo]::new($Path).Length -ne $Bytes.Length -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -cne [Convert]::ToBase64String($Bytes)) { throw "Conflicting file: $Path" }
    } elseif ($published) { throw "Missing published file: $Path" }
    else { [IO.File]::WriteAllBytes($Path,$Bytes) }
}
function Expand-Runtime($Zip,$Directory) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        if ($archive.Entries.Count -notin (1..6000)) { throw 'Unexpected archive entry count' }
        $total = 0L
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            $dir = $name.EndsWith('/')
            $parts = $name.TrimEnd('/').Split('/')
            $type = ($entry.ExternalAttributes -shr 16) -band 0xf000
            $total += $entry.Length
            if ($parts[0] -cne 'ovms' -or ($parts.Count -eq 1 -and !$dir) -or $name.Contains('//') -or !$seen.Add(($parts -join '/')) -or $type -notin 0,0x8000,0x4000 -or ($entry.ExternalAttributes -band 1024) -or ($dir -and $entry.Length) -or $entry.Length -gt 512MB -or $total -gt 2GB) { throw "Unsupported archive entry: $name" }
            foreach ($part in $parts) {
                if (!$part -or $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $part -match '[. ]$|^(con|prn|aux|nul|conin\$|conout\$|com[0-9\u00b9\u00b2\u00b3]|lpt[0-9\u00b9\u00b2\u00b3])(\.|$)') { throw "Unsafe archive entry: $name" }
            }
            if ($parts.Count -eq 1) { continue }
            $path = Join-Path $Directory ($parts[1..($parts.Length-1)] -join '\')
            Assert-PlainPath $path
            if ($dir) { if (!$published) { $null = [IO.Directory]::CreateDirectory($path) }; continue }
            $inputStream = $entry.Open()
            try {
                if ($published) {
                    $sha = [Security.Cryptography.SHA256]::Create()
                    try { $hash = [BitConverter]::ToString($sha.ComputeHash($inputStream)).Replace('-','') } finally { $sha.Dispose() }
                    Assert-Hash $path $hash
                } else {
                    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                    $output = [IO.File]::Open($path,'CreateNew','Write','None')
                    try { $inputStream.CopyTo($output); if ($output.Length -ne $entry.Length) { throw "Incomplete entry: $name" } } finally { $output.Dispose() }
                }
                $null = $allowed.Add($path)
            } finally { $inputStream.Dispose() }
        }
        if (!$seen.Contains('ovms/ovms.exe')) { throw 'Missing runtime executable' }
    } finally { $archive.Dispose() }
}
function Assert-Inventory($Directory) {
    foreach ($path in [IO.Directory]::EnumerateFileSystemEntries($Directory)) {
        Assert-PlainPath $path
        if ([IO.Directory]::Exists($path)) { Assert-Inventory $path }
        elseif (!$allowed.Contains($path)) { throw "Unexpected file: $path" }
    }
}

if ($Root -notmatch '^[A-Za-z]:[\\/]' -or [IO.Path]::GetFileName($Root) -cne 'HermesIntelOvms') { throw 'Root must be an absolute local path ending in HermesIntelOvms' }
$Root = [IO.Path]::GetFullPath($Root)
Assert-PlainPath $Root
$parent = [IO.Path]::GetDirectoryName($Root)
if (![IO.Directory]::Exists($parent)) { throw 'Parent must exist' }
$manifest = Join-Path $PSScriptRoot 'assets.tsv'
Assert-Hash $manifest 'A82A8F666D9DFD758FD465C0F12B386EE33D3139BFEB7871F3721D61CDB6D1B5'
$assets = Import-Csv -LiteralPath $manifest -Delimiter "`t" -Header Path,Size,Hash,Url
$large = 'Qwen3.8-27B-int4-ov'; $small = 'qwen3.5-4b-int4-ov'; $voice = 'whisper-large-v3-turbo-fp16-ov'
$graphs = @(@($small,'llm','FEFEFCFFDFB0E0815BD92C5F6B4D224967888F24F01B7FD85481B46310EA0E2D'),@($large,'large','BFBDCC9B063DE6B892F97092CC27D6259383509F76EB00DF2FCF00B2BB313CCB'),@($voice,'whisper','FFE48D46E26CF002C962CAD9589D6DA9F9ADBE312F554AADEC39A9B7BA3ED63C'))
$lockPath = "$Root.provision.lock"
Assert-PlainPath $lockPath
$lock = [IO.FileStream]::new($lockPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None,4096,[IO.FileOptions]::DeleteOnClose)
try {
    $published = [IO.Directory]::Exists($Root)
    $work = if ($published) { $Root } else { "$Root.partial" }
    Assert-PlainPath $work
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $models = Join-Path $work 'models'
    foreach ($asset in $assets) {
        $path = if ($asset.Path -ceq 'ovms_windows.zip') { Join-Path $work $asset.Path } else { [IO.Path]::GetFullPath((Join-Path $models $asset.Path)) }
        Install-Asset $path $asset
        $null = $allowed.Add($path)
    }
    foreach ($graph in $graphs) {
        $template = Join-Path $PSScriptRoot ($graph[1]+'.pbtxt')
        Assert-Hash $template $graph[2]
        $path = Join-Path (Join-Path $models $graph[0]) 'graph.pbtxt'
        Set-ExactBytes $path ([IO.File]::ReadAllBytes($template)); $null = $allowed.Add($path)
    }
    $entries = foreach ($pair in @(@($small,'qwen4'),@($large,'qwen27'))) {
        @{config=[ordered]@{name=$pair[0];base_path=(Join-Path "$Root\models" $pair[0]);group_name=$pair[1]}}
    }
    $catalogs = @{llm=@{model_config_list=@($entries)};whisper=[ordered]@{model_config_list=@();mediapipe_config_list=@([ordered]@{name=$voice;base_path=(Join-Path "$Root\models" $voice)})}}
    foreach ($kind in $catalogs.Keys) {
        $path = Join-Path $models "$kind.json"
        Set-ExactBytes $path ([Text.Encoding]::UTF8.GetBytes(($catalogs[$kind] | ConvertTo-Json -Depth 6 -Compress))); $null = $allowed.Add($path)
    }
    $runtime = Join-Path $work 'runtime'
    if (!$published -and [IO.Directory]::Exists($runtime)) { throw "Incomplete runtime; inspect and remove $runtime before retry" }
    Expand-Runtime (Join-Path $work 'ovms_windows.zip') $runtime
    Assert-Inventory $work
    if (!$published) { [IO.Directory]::Move($work,$Root) }
    Write-Host "Verified native OVMS runtime and models: $Root"
} finally { $lock.Dispose() }