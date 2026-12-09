#requires -Version 5.1
param([Parameter(Mandatory)][string[]]$SourceRoot, [switch]$Keep)
$ErrorActionPreference = 'Stop'
$test = Join-Path $env:TEMP ('hermes-native-proof-' + [guid]::NewGuid().ToString('N'))
$root = Join-Path $test 'HermesIntelOvms'
$null = [IO.Directory]::CreateDirectory($test)
try {
    Write-Output "Disposable parent: $test"
    & "$PSScriptRoot/provision.ps1" -Offline -Root $root -SourceRoot $SourceRoot
    $models = Join-Path $root 'models'
    $llms = (Get-Content -Raw -LiteralPath "$models/llm.json" | ConvertFrom-Json).model_config_list
    $voice = (Get-Content -Raw -LiteralPath "$models/whisper.json" | ConvertFrom-Json).mediapipe_config_list
    if ($llms.Count -ne 2 -or $llms[0].config.group_name -cne 'qwen4' -or $llms[1].config.group_name -cne 'qwen27' -or $voice.Count -ne 1) { throw 'Incorrect catalog' }
    foreach ($entry in @($llms[0].config,$llms[1].config,$voice[0])) {
        if ($entry.base_path -cne (Join-Path $models $entry.name) -or !(Test-Path -LiteralPath "$($entry.base_path)/graph.pbtxt" -PathType Leaf)) { throw 'Incorrect graph reference' }
    }
    & "$root/runtime/ovms.exe" --version
    if ($LASTEXITCODE -ne 0) { throw 'Native runtime failed to start' }
    & "$PSScriptRoot/provision.ps1" -Offline -Root $root
    [IO.File]::AppendAllText("$models/llm.json", 'x')
    try { & "$PSScriptRoot/provision.ps1" -Offline -Root $root; throw 'Accepted modified catalog' }
    catch { if ($_.Exception.Message -notlike 'Conflicting file:*llm.json') { throw } }
    Write-Output 'PASS: offline install, groups, graph paths, OVMS version, source-free reuse, catalog tamper rejection'
} finally {
    if (!$Keep) { Remove-Item -LiteralPath $test -Recurse -Force }
}