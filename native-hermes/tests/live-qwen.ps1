#requires -Version 7.2
param(
    [ValidateSet('4B','27B')] [string]$Size = '4B',
    [string]$Assets = "$env:LOCALAPPDATA\HermesOvms-DeveloperPreview-2026.5.0-v1",
    [string]$Hermes = "$env:LOCALAPPDATA\hermes\hermes-agent\venv\Scripts\hermes.exe"
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$overlay = "$repo/native-hermes/overlay"
$pin = 'e06df9c2eae6901f4c88f464e0ae6e753c0428b8'
$catalog = Import-Csv "$overlay/scripts/intel-ovms/assets.tsv" -Delimiter "`t" -Header Path,Size,Hash,Url
$large = $Size -eq '27B'
$model = if ($large) { 'Qwen3.8-27B-int4-ov' } else { 'qwen3.5-4b-int4-ov' }
$graph = if ($large) { 'large' } else { 'llm' }
$group = if ($large) { 'qwen27' } else { 'qwen4' }
function Headroom {
    $os = Get-CimInstance Win32_OperatingSystem
    [math]::Min([long]$os.FreePhysicalMemory,[long]$os.FreeVirtualMemory) * 1KB
}
$weights = @($catalog | Where-Object Path -like "$model/*")
if (!$weights.Count) { throw "No pinned assets for $model" }
$bytes = ($weights | ForEach-Object { [long]$_.Size } | Measure-Object -Sum).Sum
$minimum = 8GB + 2 * $bytes
$free = Headroom
if ($free -lt $minimum) { Write-Output ('SKIP {0}: {1:N1} GiB headroom; need {2:N1} GiB (twice snapshot plus 8 GiB reserve)' -f $Size,($free/1GB),($minimum/1GB)); return }
$work = New-Item -ItemType Directory -Path "$env:TEMP/hermes-live-$([guid]::NewGuid().ToString('N'))"
$leases = [Collections.Generic.List[IO.FileStream]]::new()
$proc = $null
try {
    $source = New-Item -ItemType Directory "$work/source"
    git -C "$repo/dist/hermes-native-src" archive --format=zip "--output=$work/source.zip" $pin
    if ($LASTEXITCODE) { throw 'Cannot archive pinned source' }
    [IO.Compression.ZipFile]::ExtractToDirectory("$work/source.zip",$source.FullName)
    Copy-Item "$overlay/*" $source.FullName -Recurse -Force
    $root = "$work/local/HermesIntelOvms"
    $snapshot = New-Item -ItemType Directory "$root/models/$model" -Force
    $archive = $catalog | Where-Object Path -eq 'ovms_windows.zip'
    $zip = Get-Item "$Assets/kit-ovms-$($archive.Hash).blob"
    if ((Get-FileHash $zip).Hash -ne $archive.Hash) { throw 'Runtime archive hash mismatch' }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName,$root)
    Move-Item "$root/ovms" "$root/runtime"
    foreach ($asset in $weights) {
        $name = Split-Path $asset.Path -Leaf
        $inputPath = if ($large) { "$Assets/ovms-models/$model/$name" } else { "$Assets/ovms-deployment-v1/llm/$name" }
        if (!(Test-Path -LiteralPath $inputPath)) { $inputPath = (Get-Item "$Assets/*-$($asset.Hash).blob").FullName }
        $leases.Add([IO.File]::Open($inputPath,'Open','Read','Read'))
        if ((Get-FileHash -LiteralPath $inputPath).Hash -ne $asset.Hash) { throw "Snapshot hash mismatch: $name" }
        New-Item -ItemType HardLink -Path "$snapshot/$name" -Target $inputPath | Out-Null
    }
    Copy-Item "$overlay/scripts/intel-ovms/$graph.pbtxt" "$snapshot/graph.pbtxt"
    @{model_config_list=@(@{config=@{name=$model;base_path=$snapshot.FullName;group_name=$group}})} | ConvertTo-Json -Depth 6 | Set-Content "$root/models/llm.json" -Encoding utf8NoBOM
    $homeDir = New-Item -ItemType Directory "$work/home"
    Copy-Item "$overlay/scripts/native-intel-profile.yaml" "$homeDir/config.yaml"
    $start = [Diagnostics.ProcessStartInfo]::new($Hermes)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $source.FullName
    $start.RedirectStandardOutput = $start.RedirectStandardError = $start.RedirectStandardInput = $true
    $start.Environment.Clear()
    foreach ($key in 'SYSTEMROOT','WINDIR','SYSTEMDRIVE','COMSPEC','PATH','PATHEXT','PROGRAMDATA','PROGRAMFILES') { $start.Environment[$key] = [Environment]::GetEnvironmentVariable($key) }
    foreach ($pair in @{ HERMES_HOME=$homeDir.FullName; USERPROFILE=$work.FullName; HOME=$work.FullName; LOCALAPPDATA="$work/local"; APPDATA="$work/roaming"; TEMP=$work.FullName; TMP=$work.FullName; PYTHONPATH=$source.FullName; PYTHONDONTWRITEBYTECODE='1'; PYTHONUTF8='1'; HF_HUB_OFFLINE='1'; NO_COLOR='1' }.GetEnumerator()) { $start.Environment[$pair.Key] = $pair.Value }
    foreach ($arg in 'chat','-Q','--provider','intel-ovms-local','-m',$model,'-t','none','-q','What is 17 plus 25? Reply with only the number. Do not use tools.') { $start.ArgumentList.Add($arg) }
    if ((Headroom) -lt $minimum) { throw 'Memory headroom changed before launch' }
    $proc = [Diagnostics.Process]::Start($start)
    $proc.StandardInput.Close()
    $stdout = $proc.StandardOutput.ReadToEndAsync(); $stderr = $proc.StandardError.ReadToEndAsync()
    $clock = [Diagnostics.Stopwatch]::StartNew(); $workerId = $null
    while (!$proc.WaitForExit(500)) {
        if ((Headroom) -lt 8GB -or $clock.Elapsed.TotalMinutes -gt 6) { throw 'Stopped owned run: memory reserve or deadline reached' }
        if (!$workerId) { $workerId = (Get-Process ovms -ErrorAction SilentlyContinue | Where-Object Path -eq "$root/runtime/ovms.exe".Replace('/','\')).Id }
    }
    $answer = $stdout.Result.Trim(); $errors = $stderr.Result.Trim()
    Write-Output "model=$model worker=$workerId exit=$($proc.ExitCode) stdout=$answer"
    if ($proc.ExitCode -or !$workerId -or $answer -notmatch '(?m)^\s*42[.!]?\s*$') { throw "Live route/answer failed: $errors" }
} finally {
    if ($proc -and !$proc.HasExited) { $proc.Kill($true); $proc.WaitForExit() }
    foreach ($lease in $leases) { $lease.Dispose() }
    Remove-Item -LiteralPath $work.FullName -Recurse -Force
}