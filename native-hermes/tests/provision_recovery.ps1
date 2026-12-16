#requires -Version 5.1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$work = Join-Path "$PSScriptRoot\..\..\dist" ('recovery-' + [guid]::NewGuid().ToString('N'))
$scripts = Join-Path $work 'scripts'
$mirror = Join-Path $work 'mirror'
$production = Join-Path $PSScriptRoot '..\overlay\scripts\intel-ovms'
$oldTemp,$oldTmp = $env:TEMP,$env:TMP
function Check($ok,$message) { if (!$ok) { throw $message } }
function Write-File($path,$text) {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path,$text,[Text.UTF8Encoding]::new($false))
}
function Run($root,$failure = '') {
    try {
        & "$scripts\provision.ps1" -Root $root -Offline -SourceRoot $mirror
        if ($failure) { throw "Expected failure: $failure" }
    } catch {
        if (!$failure -or $_.Exception.Message -notlike $failure) { throw }
    }
}
function New-Root($name) {
    $parent = Join-Path $work $name
    $null = [IO.Directory]::CreateDirectory($parent)
    return (Join-Path $parent 'HermesIntelOvms')
}
function Interrupt-Download($root,$checkpoint = 'transfer') {
    $kill = 'Stop-Process -Id $PID -Force; Start-Sleep -Seconds 60'
    $anchor = switch ($checkpoint) {
        'allocation' { '        $journal = [IO.File]::Open' }
        'publication' { '        [IO.File]::Move($temp,$Path)' }
        'retirement' { '            [IO.File]::Move($journal,$retiring)' }
        'cleanup' { '        [IO.File]::Delete($Temp)' }
        default { '        Assert-Asset $temp $Asset' }
    }
    Check ($fixtureText.Contains($anchor)) 'Interruption checkpoint changed'
    $replacement = if ($checkpoint -in @('publication','retirement','cleanup')) { "$anchor`n        $kill" } else { "        $kill`n$anchor" }
    Write-File "$scripts\interrupted.ps1" $fixtureText.Replace($anchor,$replacement)
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$scripts\interrupted.ps1" -Root $root -Offline -SourceRoot $mirror
    Check ($LASTEXITCODE -ne 0) 'Fixture child did not stop at interruption checkpoint'
}
try {
    $null = [IO.Directory]::CreateDirectory($scripts)
    $env:TEMP = Join-Path $work 'compiler'
    $env:TMP = $env:TEMP
    $null = [IO.Directory]::CreateDirectory($env:TEMP)
    foreach ($name in @('llm','large','whisper')) { Copy-Item "$production\$name.pbtxt" $scripts }
    Write-File "$work\zip\ovms\ovms.exe" 'fixture executable bytes'
    Write-File "$work\zip\ovms\lib\library.dll" 'fixture library bytes'
    $cacheRelative = 'python\Lib\site-packages\_distutils_hack\__pycache__\__init__.cpython-314.pyc'
    $sourceRelative = 'python\Lib\site-packages\_distutils_hack\__init__.py'
    Write-File "$work\zip\ovms\$sourceRelative" 'fixture pinned Python source'
    Write-File "$work\zip\ovms\$cacheRelative" 'fixture publisher bytecode'
    Write-File "$work\zip\ovms\python\Lib\__pycache__\sourceless.cpython-314.pyc" 'fixture sourceless bytecode'
    $null = [IO.Directory]::CreateDirectory($mirror)
    $zip = [IO.Compression.ZipFile]::Open("$mirror\ovms_windows.zip",'Create')
    try {
        foreach ($file in (Get-ChildItem "$work\zip" -File -Recurse)) {
            $name = $file.FullName.Substring((Get-Item "$work\zip").FullName.Length+1).Replace('\','/')
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$file.FullName,$name)
        }
    } finally { $zip.Dispose() }
    $paths = @('ovms_windows.zip')
    foreach ($model in @('qwen3.5-4b-int4-ov','Qwen3.8-27B-int4-ov','whisper-large-v3-turbo-fp16-ov')) {
        $paths += "$model\model.bin"
        Write-File "$mirror\$model\model.bin" "tiny verified $model"
    }
    $rows = foreach ($path in $paths) {
        "$path`t$((Get-Item "$mirror\$path").Length)`t$((Get-FileHash "$mirror\$path").Hash)`thttps://invalid.example/fixture"
    }
    Write-File "$scripts\assets.tsv" ($rows -join "`n")
    $original = [IO.File]::ReadAllText("$production\provision.ps1")
    $pin = 'A82A8F666D9DFD758FD465C0F12B386EE33D3139BFEB7871F3721D61CDB6D1B5'
    Check ($original.Contains($pin)) 'Production manifest pin changed; review fixture'
    # Only the disposable copy trusts the tiny fixture manifest. Production
    # hashes, graph pins, archive validation and ownership checks stay intact.
    $fixtureText = $original.Replace($pin,(Get-FileHash "$scripts\assets.tsv").Hash)
    Write-File "$scripts\provision.ps1" $fixtureText

    $root = New-Root 'abandoned-download'
    $asset = "$root.partial\models\$($paths[1])"
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($asset))
    Copy-Item "$mirror\$($paths[1])" $asset
    $time = (Get-Item $asset).LastWriteTimeUtc
    Interrupt-Download $root
    $part = @(Get-ChildItem "$root.partial" -Filter '*.part')[0].FullName
    Check (Test-Path "$part.allocation") 'Interrupted download lacks allocation record'
    Run $root
    Check (!(Test-Path $part)) 'Abandoned part survived recovery'
    Check ((Get-Item "$root\models\$($paths[1])").LastWriteTimeUtc -eq $time) 'Verified asset was recopied'
    Run $root

    foreach ($checkpoint in @('retirement','cleanup')) {
        $root = New-Root "interrupted-$checkpoint"
        Interrupt-Download $root
        Interrupt-Download $root $checkpoint
        Check (@(Get-ChildItem "$root.partial" -Filter '*.allocation.retiring').Count -eq 1) 'Cleanup intent not persisted'
        Check (@(Get-ChildItem "$root.partial" -Filter '*.part').Count -eq $(if ($checkpoint -eq 'cleanup') { 0 } else { 1 })) 'Cleanup interruption checkpoint was not reached'
        Run $root
        Run $root
        Check (@(Get-ChildItem $root -Recurse -Filter '*.allocation*').Count -eq 0) 'Cleanup journal survived successful retry'
    }
    $root = New-Root 'interrupted-publication'
    Interrupt-Download $root 'publication'
    Check (@(Get-ChildItem "$root.partial" -Filter '*.part').Count -eq 0) 'Publication checkpoint was not reached'
    Check (@(Get-ChildItem "$root.partial" -Filter '*.allocation').Count -eq 1) 'Publication journal not retained'
    Run $root

    $root = New-Root 'interrupted-allocation'
    Interrupt-Download $root 'allocation'
    $part = @(Get-ChildItem "$root.partial" -Filter '*.part')[0].FullName
    Run $root 'Unexpected file:*.part'
    Check ((Test-Path $part) -and (Get-Item $part).Length -eq 0) 'Unrecorded allocation was deleted'

    foreach ($case in @('truncated-record','foreign-record','stale-identity','stale-retirement','foreign-retirement')) {
        $root = New-Root $case
        Interrupt-Download $root
        $part = @(Get-ChildItem "$root.partial" -Filter '*.part')[0].FullName
        $journal = "$part.allocation"
        if ($case.EndsWith('-retirement')) {
            [IO.File]::Move($journal,"$journal.retiring")
            $journal += '.retiring'
        }
        if ($case -in @('stale-identity','stale-retirement')) {
            [IO.File]::Move($part,"$root.original-allocation")
            Write-File $part 'unrelated replacement'
            $failure = 'Download allocation identity mismatch:*'
        } else {
            Write-File $journal $(if ($case -eq 'truncated-record') { 'HermesIntelOvms download allocation v1' } else { 'unrelated user record' })
            $failure = 'Invalid download allocation:*'
        }
        $partHash = (Get-FileHash $part).Hash
        $journalHash = (Get-FileHash $journal).Hash
        Run $root $failure
        Check ((Get-FileHash $part).Hash -eq $partHash -and (Get-FileHash $journal).Hash -eq $journalHash) 'Untrusted allocation files changed'
    }

    foreach ($dir in @('runtime','runtime.partial')) {
        $root = New-Root $dir
        Write-File "$root.partial\$dir\ovms.exe" 'fixture exec'
        Write-File "$root.partial\$dir\lib\library.dll" 'fixture library bytes'
        Run $root
        Check ([IO.File]::ReadAllText("$root\runtime\ovms.exe") -ceq 'fixture executable bytes') 'Partial extraction not repaired'
        Check (!(Test-Path "$root\runtime.partial")) 'Runtime staging not atomically published'
        Run $root
        foreach ($prefix in @('fixture exec','')) {
            $root = New-Root ("hardlink-" + $dir + '-' + $prefix.Length)
            $outside = "$root.outside-user-file.txt"
            Write-File $outside $prefix
            $linked = "$root.partial\$dir\ovms.exe"
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($linked))
            $null = New-Item -ItemType HardLink -Path $linked -Target $outside
            Run $root '*Refusing multiply-linked file*'
            Check ((Test-Path $linked) -and (Test-Path $outside)) 'Hardlink rejection removed a name'
            Check ([IO.File]::ReadAllText($outside) -ceq $prefix -and [IO.File]::ReadAllText($linked) -ceq $prefix) 'Recovery mutated an outside hardlink target'
        }
    }

    $root = New-Root 'regenerated-cache'
    Run $root
    $cache = "$root\runtime\$cacheRelative"
    $source = "$root\runtime\$sourceRelative"
    $native = "$root\runtime\ovms.exe"
    $sourceTime = (Get-Item $source).LastWriteTimeUtc
    $nativeTime = (Get-Item $native).LastWriteTimeUtc
    $assetTime = (Get-Item "$root\models\$($paths[1])").LastWriteTimeUtc
    foreach ($content in @('short', ('x' * 100), ('x' * 'fixture publisher bytecode'.Length), '')) {
        Write-File $cache $content
        Run $root
        Check ([IO.File]::ReadAllText($cache) -ceq 'fixture publisher bytecode') 'Regenerated cache not restored from pinned archive'
        Run $root
    }
    Remove-Item -LiteralPath $cache
    Run $root
    Check ((Get-Item $source).LastWriteTimeUtc -eq $sourceTime -and (Get-Item $native).LastWriteTimeUtc -eq $nativeTime -and (Get-Item "$root\models\$($paths[1])").LastWriteTimeUtc -eq $assetTime) 'Cache repair rewrote source, executable or model'

    Write-File $cache 'changed cache'
    Write-File $source 'modified source'
    Run $root 'Conflicting runtime file:*'
    Check ([IO.File]::ReadAllText($cache) -ceq 'changed cache') 'Cache repaired before source verification'
    Copy-Item "$work\zip\ovms\$sourceRelative" $source
    $unknown = "$root\runtime\python\Lib\site-packages\_distutils_hack\__pycache__\foreign.cpython-314.pyc"
    Write-File $unknown 'unrelated bytes'
    Run $root 'Unexpected file:*'
    Check ([IO.File]::ReadAllText($unknown) -ceq 'unrelated bytes' -and [IO.File]::ReadAllText($cache) -ceq 'changed cache') 'Unknown cache was ignored or modified'
    Remove-Item -LiteralPath $unknown
    $sourceless = "$root\runtime\python\Lib\__pycache__\sourceless.cpython-314.pyc"
    Write-File $sourceless 'modified sourceless bytecode'
    Run $root 'Conflicting runtime file:*'
    Check ([IO.File]::ReadAllText($cache) -ceq 'changed cache') 'Sourceless bytecode was treated as disposable cache'
    Copy-Item "$work\zip\ovms\python\Lib\__pycache__\sourceless.cpython-314.pyc" $sourceless

    function Get-CimInstance {
        [CmdletBinding()] param([string]$ClassName,[string]$Filter)
        [pscustomobject]@{ ProcessId = 12345; ExecutablePath = $native }
    }
    try {
        Run $root 'OVMS is running from this runtime*'
        Check ([IO.File]::ReadAllText($cache) -ceq 'changed cache') 'Cache changed while runtime was active'
    } finally { Remove-Item Function:\Get-CimInstance }
    Run $root
    Remove-Item -LiteralPath $cache
    $outside = "$root.outside-cache"
    Write-File $outside 'outside user bytes'
    $null = New-Item -ItemType HardLink -Path $cache -Target $outside
    Run $root '*Refusing multiply-linked file*'
    Check ([IO.File]::ReadAllText($outside) -ceq 'outside user bytes') 'Cache recovery modified a hardlink target'

    $root = New-Root 'foreign'
    $foreign = "$root.partial\notes.part"
    Write-File $foreign 'user data'
    Run $root 'Unexpected file:*notes.part'
    Run $root 'Unexpected file:*notes.part'
    Check ([IO.File]::ReadAllText($foreign) -ceq 'user data') 'Foreign staging file changed'
    Remove-Item -LiteralPath $foreign
    Run $root

    $root = New-Root 'foreign-runtime'
    $foreign = "$root.partial\runtime\notes.txt"
    Write-File $foreign 'user data'
    Run $root 'Unexpected file:*notes.txt'
    Check ([IO.File]::ReadAllText($foreign) -ceq 'user data') 'Foreign runtime file removed'
    Remove-Item -LiteralPath $foreign
    Run $root
    Write-File "$root\runtime\ovms.exe" 'tampered'
    Run $root 'Conflicting runtime file:*'

    $root = New-Root 'conflicting-runtime'
    Write-File "$root.partial\runtime.partial\ovms.exe" 'not fixture'
    Run $root 'Conflicting runtime file:*'
    Check ([IO.File]::ReadAllText("$root.partial\runtime.partial\ovms.exe") -ceq 'not fixture') 'Conflicting bytes overwritten'

    $root = New-Root 'lock'
    $part = "$root.partial\ovms_windows.zip.$([guid]::NewGuid().ToString('N')).part"
    Write-File $part 'do not delete while locked'
    $lock = [IO.File]::Open("$root.provision.lock",'OpenOrCreate','ReadWrite','None')
    try { Run $root '*being used by another process*' } finally { $lock.Dispose() }
    Check (Test-Path $part) 'Recovery ran without lock'
    Remove-Item -LiteralPath $part
    Run $root

    $root = New-Root 'foreign-guid-part'
    $foreign = "$root.partial\ovms_windows.zip.00000000000000000000000000000000.part"
    Write-File $foreign 'unrelated user data'
    Run $root 'Unexpected file:*.part'
    Check ([IO.File]::ReadAllText($foreign) -ceq 'unrelated user data') 'Filename alone authorized deletion'

    $root = New-Root 'unrecognized-part'
    $foreign = "$root.partial\models\$($paths[1]).not-a-guid.part"
    Write-File $foreign 'user data'
    Run $root 'Unexpected file:*.not-a-guid.part'
    Check ([IO.File]::ReadAllText($foreign) -ceq 'user data') 'Unrecognized part was removed'

    $root = New-Root 'reparse'
    $target = Join-Path $work 'untouched'
    Write-File "$target\keep.txt" 'user data'
    $junction = "$root.partial\models"
    $null = [IO.Directory]::CreateDirectory("$root.partial")
    $null = New-Item -ItemType Junction -Path $junction -Target $target
    try {
        Run $root 'Refusing reparse point:*'
        Check ([IO.File]::ReadAllText("$target\keep.txt") -ceq 'user data') 'Reparse target changed'
    } finally { [IO.Directory]::Delete($junction) }

    [IO.File]::AppendAllText("$scripts\assets.tsv",'tamper')
    Run (New-Root 'bad-pin') 'SHA-256 mismatch:*'
    Write-Output 'PASS: locked recovery, interrupted cleanup and repeated retries, source-backed cache repair, active-runtime refusal, unknown/sourceless cache preservation, hardlink/reparse/conflict/pin rejection and published reuse'
} finally {
    $env:TEMP,$env:TMP = $oldTemp,$oldTmp
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
