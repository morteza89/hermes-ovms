param([switch]$AllowIncomplete,[string]$OutputDirectory = "$PSScriptRoot/../../dist",
      [string]$Name = 'Hermes-Intel-Unofficial-IsvCandidate')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$root = Split-Path (Split-Path $PSScriptRoot)
$dist = Join-Path $root 'dist'
$repo = Join-Path $dist 'hermes-native-src'
$overlay = Join-Path $root 'native-hermes/overlay'
$pin = 'e06df9c2eae6901f4c88f464e0ae6e753c0428b8'
if ((git -C $repo rev-parse HEAD) -ne $pin) { throw "Expected Hermes checkout $pin" }
$required = @('scripts/install-native-windows.ps1','scripts/native-intel-profile.yaml','scripts/intel-ovms/provision.ps1','scripts/intel-ovms/assets.tsv','plugins/model-providers/intel-ovms-local/plugin.yaml','plugins/model-providers/intel-ovms-local/__init__.py','plugins/model-providers/intel-ovms-local/runtime.py')
$required += @('plugins/voice/intel-ovms-stt/plugin.yaml','plugins/voice/intel-ovms-stt/__init__.py')
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath (Join-Path $overlay $_) -PathType Leaf) })
if ($missing.Count -and !$AllowIncomplete) { throw "Missing overlay inputs: $($missing -join ', ')" }
if ($Name -notmatch '^[A-Za-z0-9-]+$' -or $Name -eq 'Hermes-Intel-Unofficial-e06df9c') { throw 'Choose a distinct candidate archive name; the original distribution is immutable' }
if ($missing.Count) { $name += '-INCOMPLETE' }
$work = Join-Path $OutputDirectory ([guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
$epoch = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
function Add-Entry($zip, $path, $entryName) {
    $old = $zip.GetEntry($entryName)
    if ($old) { $old.Delete() }
    $entry = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$path,$entryName,[IO.Compression.CompressionLevel]::Optimal)
    $entry.LastWriteTime = $epoch
}
try {
    $payload = Join-Path $work 'source.zip'
    git -C $repo archive -o $payload $pin
    if ($LASTEXITCODE) { throw 'git archive failed' }
    $zip = [IO.Compression.ZipFile]::Open($payload,'Update')
    try {
        # Keep the upstream archive pinned; apply only this reviewed integration
        # hunk, failing closed if the upstream streaming interface ever changes.
        $entry = $zip.GetEntry('agent/turn_api_call.py')
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $before = '    if _base.startswith(("acp://", "acp+tcp://")) or _is_external_process_provider(agent.provider):'
        $after = @'
    # External-process auth also admits provider-owned native HTTP clients.
    from providers import get_provider_profile
    _profile = get_provider_profile(agent.provider)
    _http_streaming = (
        _base.startswith(("http://", "https://"))
        and getattr(_profile, "supports_http_streaming", False)
    )
    if _base.startswith(("acp://", "acp+tcp://")) or (
        _is_external_process_provider(agent.provider) and not _http_streaming
    ):
'@
        if (($text.Split(@($before),[StringSplitOptions]::None)).Count -ne 2) { throw 'Pinned streaming hunk no longer matches' }
        $patched = Join-Path $work 'turn_api_call.py'
        [IO.File]::WriteAllText($patched,$text.Replace($before,$after.Replace("`r`n","`n")),[Text.UTF8Encoding]::new($false))
        Add-Entry $zip $patched 'agent/turn_api_call.py'
        foreach ($file in (Get-ChildItem -LiteralPath $overlay -Recurse -File -Force | Sort-Object FullName)) {
            $relative = $file.FullName.Substring($overlay.Length+1).Replace('\','/')
            if ($relative -match '(^|/)(\.git|\.env|__pycache__|\.venv)(/|$)|\.pyc$') { throw "Unexpected overlay input: $relative" }
            Add-Entry $zip $file.FullName $relative
        }
        if (!$zip.GetEntry('LICENSE')) { throw 'Missing upstream license' }
    } finally { $zip.Dispose() }
    $archive = Join-Path $work "$name.zip"
    $zip = [IO.Compression.ZipFile]::Open($archive,'Update')
    try {
        Add-Entry $zip $payload 'source.zip'
        Add-Entry $zip "$overlay/scripts/install-native-windows.ps1" 'install-native-windows.ps1'
        Add-Entry $zip "$PSScriptRoot/Install Hermes.cmd" 'Install Hermes.cmd'
        Add-Entry $zip "$PSScriptRoot/Launch Hermes.cmd" 'Launch Hermes.cmd'
        Add-Entry $zip "$PSScriptRoot/README.md" 'README.md'
    } finally { $zip.Dispose() }
    Move-Item -LiteralPath $archive -Destination "$OutputDirectory/$name.zip" -Force
    Get-FileHash -LiteralPath "$OutputDirectory/$name.zip"
} finally { Remove-Item -LiteralPath $work -Recurse -Force }