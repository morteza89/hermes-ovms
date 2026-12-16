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
if (!('HermesOvmsFileIdentity' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class HermesOvmsFileIdentity {
    [StructLayout(LayoutKind.Sequential)]
    private struct Information {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information info);
    public static string SingleLinkId(SafeFileHandle file) {
        Information info;
        if (!GetFileInformationByHandle(file, out info)) throw new Win32Exception();
        if (info.Links != 1) throw new IOException("Refusing multiply-linked file");
        return String.Format("{0:X8}-{1:X8}-{2:X8}", info.Volume, info.IndexHigh, info.IndexLow);
    }
}
'@
}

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
function Remove-DownloadAllocation($Temp,$Asset,$Target) {
    $journal = "$Temp.allocation"
    $retiring = "$journal.retiring"
    Assert-PlainPath $journal
    Assert-PlainPath $retiring
    Assert-PlainPath $Temp
    if ([IO.Directory]::Exists($Temp)) { throw "Unexpected download directory: $Temp" }
    if ([IO.File]::Exists($journal) -and [IO.File]::Exists($retiring)) { throw "Conflicting download allocation records: $Temp" }
    if ([IO.File]::Exists($retiring)) { $journal = $retiring }
    $record = [IO.File]::ReadAllLines($journal)
    if ($record.Count -ne 4 -or $record[0] -cne 'HermesIntelOvms download allocation v1' -or
        $record[1] -cne [IO.Path]::GetFileName($Temp) -or $record[2] -cne $Asset.Hash -or
        $record[3] -cnotmatch '^[0-9A-F]{8}-[0-9A-F]{8}-[0-9A-F]{8}$') { throw "Invalid download allocation: $journal" }
    if ([IO.File]::Exists($Temp)) {
        $stream = [IO.File]::Open($Temp,'Open','Read','None')
        try {
            if ([HermesOvmsFileIdentity]::SingleLinkId($stream.SafeFileHandle) -cne $record[3]) { throw "Download allocation identity mismatch: $Temp" }
        } finally { $stream.Dispose() }
        # Persist cleanup intent atomically before unlinking the allocated file.
        # A retry can then distinguish completed cleanup from a lost allocation.
        if ($journal -cne $retiring) {
            [IO.File]::Move($journal,$retiring)
            $journal = $retiring
        }
        [IO.File]::Delete($Temp)
    } elseif ($journal -cne $retiring) {
        # A crash after publication can leave the allocation record behind.
        Assert-PlainPath $Target
        $stream = [IO.File]::Open($Target,'Open','Read','None')
        try {
            if ([HermesOvmsFileIdentity]::SingleLinkId($stream.SafeFileHandle) -cne $record[3]) { throw "Download allocation identity mismatch: $Target" }
        } finally { $stream.Dispose() }
    }
    [IO.File]::Delete($journal)
}
function New-DownloadAllocation($Path,$Asset) {
    $temp = "$Path.$([guid]::NewGuid().ToString('N')).part"
    $stream = [IO.File]::Open($temp,'CreateNew','Write','None')
    $journal = $null
    try {
        $identity = [HermesOvmsFileIdentity]::SingleLinkId($stream.SafeFileHandle)
        $bytes = [Text.Encoding]::UTF8.GetBytes("HermesIntelOvms download allocation v1`n$([IO.Path]::GetFileName($temp))`n$($Asset.Hash)`n$identity")
        $journal = [IO.File]::Open("$temp.allocation",'CreateNew','Write','None')
        $journal.Write($bytes,0,$bytes.Length)
        $journal.Flush($true)
    } catch {
        if ($journal) { $journal.Dispose(); [IO.File]::Delete("$temp.allocation") }
        $stream.Dispose(); [IO.File]::Delete($temp)
        throw
    } finally {
        if ($journal) { $journal.Dispose() }
        $stream.Dispose()
    }
    return $temp
}
function Install-Asset($Path,$Asset) {
    Assert-PlainPath $Path
    if (!$published -and [IO.Directory]::Exists([IO.Path]::GetDirectoryName($Path))) {
        foreach ($journal in [IO.Directory]::GetFileSystemEntries([IO.Path]::GetDirectoryName($Path))) {
            if ([IO.Path]::GetFileName($journal) -cmatch ('^' + [regex]::Escape([IO.Path]::GetFileName($Path)) + '\.[0-9a-f]{32}\.part\.allocation(\.retiring)?$')) {
                Remove-DownloadAllocation ($journal -creplace '\.allocation(\.retiring)?$','') $Asset $Path
            }
        }
    }
    if ([IO.File]::Exists($Path)) { Assert-Asset $Path $Asset; return }
    if ($published) { throw "Missing published asset: $Path" }
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    $temp = New-DownloadAllocation $Path $Asset
    try {
        $local = $null
        foreach ($mirror in $SourceRoot) {
            foreach ($candidate in @((Join-Path $mirror $Asset.Path),(Join-Path $mirror $Asset.Hash))) {
                if ([IO.File]::Exists($candidate)) { $local = $candidate; break }
            }
            if (!$local) { $local = [IO.Directory]::EnumerateFiles($mirror,"*-$($Asset.Hash).blob") | Select-Object -First 1 }
            if ($local) { break }
        }
        if ($local) {
            $inputStream = [IO.File]::OpenRead($local)
            try {
                $output = [IO.File]::Open($temp,'Open','Write','None')
                try {
                    $null = [HermesOvmsFileIdentity]::SingleLinkId($output.SafeFileHandle)
                    $inputStream.CopyTo($output)
                } finally { $output.Dispose() }
            } finally { $inputStream.Dispose() }
        }
        elseif ($Offline) { throw "Offline source missing: $($Asset.Path)" }
        else {
            Write-Host "Downloading $($Asset.Path) ($($Asset.Size) bytes)"
            & "$env:SystemRoot\System32\curl.exe" --disable --fail --location --proto '=https' --proto-redir '=https' --retry 3 --max-filesize $Asset.Size --output $temp $Asset.Url
            if ($LASTEXITCODE -ne 0) { throw "Download failed: $($Asset.Path) (curl $LASTEXITCODE)" }
        }
        Assert-Asset $temp $Asset
        [IO.File]::Move($temp,$Path)
    } finally { Remove-DownloadAllocation $temp $Asset $Path }
}
function Set-ExactBytes($Path,[byte[]]$Bytes) {
    Assert-PlainPath $Path
    if ([IO.File]::Exists($Path)) {
        if ([IO.FileInfo]::new($Path).Length -ne $Bytes.Length -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -cne [Convert]::ToBase64String($Bytes)) { throw "Conflicting file: $Path" }
    } elseif ($published) { throw "Missing published file: $Path" }
    else {
        $output = [IO.File]::Open($Path,'CreateNew','Write','None')
        try { $output.Write($Bytes,0,$Bytes.Length) } finally { $output.Dispose() }
    }
}
function Assert-RuntimeIdle($Directory) {
    foreach ($process in @(Get-CimInstance Win32_Process -Filter "Name = 'ovms.exe'" -ErrorAction Stop)) {
        if (!$process.ExecutablePath) { throw "Cannot verify OVMS process $($process.ProcessId); close OVMS sessions before retrying cache repair." }
        if ([IO.Path]::GetFullPath($process.ExecutablePath).StartsWith("$Directory\",[StringComparison]::OrdinalIgnoreCase)) {
            throw "OVMS is running from this runtime (PID $($process.ProcessId)); close its Hermes session and retry installation. No processes were stopped."
        }
    }
}
function Expand-Runtime($Zip,$Directory) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        if ($archive.Entries.Count -notin (1..6000)) { throw 'Unexpected archive entry count' }
        $total = 0L
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $runtimeFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $cacheRepairs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $files = @()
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
            if ($dir) { continue }
            $null = $runtimeFiles.Add($path)
            $files += ,@($entry,$path)
        }
        if (!$seen.Contains('ovms/ovms.exe')) { throw 'Missing runtime executable' }
        if ([IO.Directory]::Exists($Directory)) { Assert-Inventory $Directory $runtimeFiles }
        # Validate all existing bytes before resuming any extraction. Unknown or
        # conflicting files are never removed, even in an unpublished tree.
        foreach ($file in $files) {
            $entry,$path = $file
            $cache = $entry.FullName -cmatch '^ovms/python/(.+)/__pycache__/([^/]+)\.cpython-[0-9]+(?:\.opt-[12])?\.pyc$'
            if ($cache) { $cache = $runtimeFiles.Contains((Join-Path $Directory "python\$($Matches[1].Replace('/','\'))\$($Matches[2]).py")) }
            if (![IO.File]::Exists($path)) {
                if ($cache) { $null = $cacheRepairs.Add($path) }
                elseif ($published) { throw "Missing runtime file: $path" }
                continue
            }
            $inputStream = $entry.Open()
            $existing = [IO.File]::OpenRead($path)
            try {
                $null = [HermesOvmsFileIdentity]::SingleLinkId($existing.SafeFileHandle)
                $length = $existing.Length
                if ($cache -and $length -ne $entry.Length) { $null = $cacheRepairs.Add($path); continue }
                if ($length -gt $entry.Length -or ($published -and $length -ne $entry.Length)) { throw "Conflicting runtime file: $path" }
                $buffer = New-Object byte[] 65536
                $expected = New-Object byte[] 65536
                while (($count = $existing.Read($buffer,0,$buffer.Length)) -gt 0) {
                    $read = 0
                    while ($read -lt $count) {
                        $next = $inputStream.Read($expected,$read,$count-$read)
                        if (!$next) { throw "Incomplete archive entry: $($entry.FullName)" }
                        $read += $next
                    }
                    if ([Convert]::ToBase64String($buffer,0,$count) -cne [Convert]::ToBase64String($expected,0,$count)) {
                        if (!$cache) { throw "Conflicting runtime file: $path" }
                        $null = $cacheRepairs.Add($path)
                        break
                    }
                }
            } finally { $existing.Dispose(); $inputStream.Dispose() }
        }
        # Restore only archive-listed caches after all source/native files pass.
        # Cache contents are never trusted, even when Python regenerated them.
        if ($cacheRepairs.Count) { Assert-RuntimeIdle $Directory }
        foreach ($file in $files) {
            $entry,$path = $file
            if ($cacheRepairs.Contains($path) -or (!$published -and (![IO.File]::Exists($path) -or [IO.FileInfo]::new($path).Length -ne $entry.Length))) {
                $inputStream = $entry.Open()
                try {
                    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                    $output = [IO.File]::Open($path,'OpenOrCreate','Write','None')
                    try {
                        $null = [HermesOvmsFileIdentity]::SingleLinkId($output.SafeFileHandle)
                        $output.SetLength(0)
                        $inputStream.CopyTo($output)
                        if ($output.Length -ne $entry.Length) { throw "Incomplete entry: $name" }
                    } finally { $output.Dispose() }
                } finally { $inputStream.Dispose() }
            }
        }
        if ($cacheRepairs.Count) { Write-Host "Restored $($cacheRepairs.Count) source-backed Python cache file(s) from the verified OVMS archive." }
        return ,$runtimeFiles
    } finally { $archive.Dispose() }
}
function Assert-Inventory($Directory,$Inventory = $allowed) {
    foreach ($path in [IO.Directory]::GetFileSystemEntries($Directory)) {
        Assert-PlainPath $path
        if ([IO.Directory]::Exists($path)) { Assert-Inventory $path $Inventory }
        elseif (!$Inventory.Contains($path)) { throw "Unexpected file: $path" }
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
    $staging = Join-Path $work 'runtime.partial'
    Assert-PlainPath $runtime
    Assert-PlainPath $staging
    if (!$published -and [IO.Directory]::Exists($runtime) -and [IO.Directory]::Exists($staging)) { throw 'Conflicting runtime staging directories' }
    # Older installers extracted directly to runtime; validate/resume those too.
    $extract = if ($published -or [IO.Directory]::Exists($runtime)) { $runtime } else { $staging }
    $runtimeFiles = Expand-Runtime (Join-Path $work 'ovms_windows.zip') $extract
    foreach ($path in $runtimeFiles) { $null = $allowed.Add($path) }
    Assert-Inventory $work
    if (!$published -and $extract -eq $staging) { [IO.Directory]::Move($staging,$runtime) }
    if (!$published) { [IO.Directory]::Move($work,$Root) }
    Write-Host "Verified native OVMS runtime and models: $Root"
} finally { $lock.Dispose() }