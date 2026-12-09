param([switch]$AllowIncomplete,[string]$OutputDirectory = "$PSScriptRoot/../../dist")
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
$name = 'Hermes-Intel-Unofficial-e06df9c'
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