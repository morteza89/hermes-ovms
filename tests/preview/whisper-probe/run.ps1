[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $PreviewExecutable
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($PreviewExecutable -notmatch '^[A-Za-z]:\\' -or
    -not (Test-Path -LiteralPath $PreviewExecutable -PathType Leaf)) {
    throw 'PreviewExecutable must be an absolute local path to an existing executable.'
}
$PreviewExecutable = [IO.Path]::GetFullPath($PreviewExecutable)
if ([IO.Path]::GetExtension($PreviewExecutable) -ine '.exe') {
    throw 'PreviewExecutable must be an executable.'
}
if (-not (Get-Command Get-NetTCPConnection -ErrorAction SilentlyContinue)) {
    throw 'Get-NetTCPConnection is required to verify Whisper port cleanup.'
}

$tempRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Temp'))
if ($tempRoot -notmatch '^[A-Za-z]:\\' -or -not (Test-Path -LiteralPath $tempRoot -PathType Container)) {
    throw 'A local temp directory is required.'
}
$testRoot = Join-Path $tempRoot ('hermes-whisper-probe-' + [guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $testRoot) { throw 'Temporary directory already exists.' }
$created = $false
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$expectedText = 'The quick brown fox jumped over the lazy dog'
$ports = @(18084, 18085)

function Assert-PortsFree {
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { $_.LocalPort -in $ports })
    if ($listeners.Count -ne 0) {
        throw "Whisper ports are occupied: $(($listeners.LocalPort | Sort-Object -Unique) -join ', '). No processes were stopped."
    }
}

try {
    Assert-PortsFree
    $null = New-Item -ItemType Directory -Path $testRoot
    $created = $true
    foreach ($alias in @('whisper-large-v3-turbo-fp16-ov', 'whisper-large-v3-int4-ov')) {
        Assert-PortsFree
        $testHome = Join-Path $testRoot $alias
        $plugins = Join-Path $testHome 'plugins'
        $providerDir = Join-Path $plugins 'intel-ovms-stt'
        $probeDir = Join-Path $plugins 'ovms-stt-probe'
        $null = New-Item -ItemType Directory -Path $providerDir -Force
        $null = New-Item -ItemType Directory -Path $probeDir -Force
        foreach ($name in @('__init__.py', 'audio.py', 'manager.py', 'provider.py', 'plugin.yaml')) {
            Copy-Item -LiteralPath (Join-Path $repoRoot "plugins/intel-ovms-stt/$name") -Destination $providerDir
        }
        foreach ($name in @('__init__.py', 'plugin.yaml')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot "ovms-stt-probe/$name") -Destination $probeDir
        }
        $config = "plugins:`n  enabled: [intel-ovms-stt, ovms-stt-probe]`nstt:`n  provider: intel-ovms-stt`n"
        [IO.File]::WriteAllText((Join-Path $testHome 'config.yaml'), $config, [Text.UTF8Encoding]::new($false))

        $wav = Join-Path $testHome 'speech.wav'
        $resultFile = Join-Path $testHome 'result.json'
        $record = Join-Path $testHome 'ovms-worker-enrollment.json'
        $voice = New-Object -ComObject SAPI.SpVoice
        $voices = $voice.GetVoices('Language=409')
        if ($voices.Count -eq 0) { throw 'An English (US) Windows SAPI voice is required.' }
        $voice.Voice = $voices.Item(0)
        $stream = New-Object -ComObject SAPI.SpFileStream
        try {
            $stream.Format.Type = 22
            $stream.Open($wav, 3, $false)
            $voice.AudioOutputStream = $stream
            $null = $voice.Speak($expectedText + '.')
        } finally {
            $stream.Close()
            $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($stream)
            $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($voice)
        }

        try {
            & $PreviewExecutable chat-whisper --developer-preview --approve-launch $alias --isolated-home $testHome --hermes-command ovms-stt-probe --wav $wav --result $resultFile
            $exitCode = $LASTEXITCODE
            if ($exitCode -ne 0) { throw "Preview failed for $alias with exit code $exitCode." }
            if (-not (Test-Path -LiteralPath $resultFile -PathType Leaf)) { throw "Missing result for $alias." }
            if ((Get-Item -LiteralPath $resultFile).Length -gt 32768) { throw "Oversized result for $alias." }
            $result = Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json
            $properties = @($result.PSObject.Properties.Name | Sort-Object)
            if (($properties -join ',') -cne 'provider,success,transcript,worker_pid' -or
                $result.success -isnot [bool] -or $result.success -ne $true -or
                $result.provider -cne 'intel-ovms-stt' -or
                ($result.worker_pid -isnot [int] -and $result.worker_pid -isnot [long]) -or $result.worker_pid -le 0 -or
                $result.transcript -isnot [string] -or $result.transcript.Length -gt 2048 -or
                $result.transcript.Trim() -notmatch ('^' + [regex]::Escape($expectedText) + '[.!?]?$')) {
                throw "Invalid transcription result for $alias."
            }
            Write-Host "PASS $alias (Hermes worker PID $($result.worker_pid))"
        } finally {
            if (Test-Path -LiteralPath $record) { throw "Enrollment record remains for $alias." }
            Assert-PortsFree
        }
    }
} finally {
    if ($created -and (Test-Path -LiteralPath $testRoot)) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}