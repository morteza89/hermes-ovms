param([string]$Destination = (Join-Path $env:LOCALAPPDATA 'Hermes-Intel-Unofficial'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$package = Join-Path $PSScriptRoot 'source.zip'
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    foreach ($required in @('LICENSE','scripts/install.ps1','scripts/intel-ovms/provision.ps1','scripts/native-intel-profile.yaml')) {
        if (!$archive.GetEntry($required)) { throw "Incomplete package: missing $required" }
    }
    if (!$archive.GetEntry('plugins/model-providers/intel-ovms-local/plugin.yaml')) { throw 'Incomplete package: missing Intel provider' }
} finally { $archive.Dispose() }
$version = (Get-FileHash -LiteralPath $package).Hash.Substring(0,16)
$root = [IO.Path]::GetFullPath($Destination)
$marker = Join-Path $root '.hermes-intel-unofficial-v1'
if (Test-Path -LiteralPath $root) {
    if (!(Test-Path -LiteralPath $marker -PathType Leaf)) { throw "Refusing to install into existing unowned directory: $root" }
} else {
    [IO.Directory]::CreateDirectory($root) | Out-Null
    [IO.File]::WriteAllText($marker,'Unofficial Hermes Intel source installation')
}
$lock = [IO.File]::Open((Join-Path $root 'install.lock'),'OpenOrCreate','ReadWrite','None')
try {
    $tree = Join-Path $root "releases/$version"
    if (!(Test-Path -LiteralPath $tree)) {
        $staging = Join-Path $root ('stage-' + [guid]::NewGuid().ToString('N'))
        try {
            [IO.Directory]::CreateDirectory($staging) | Out-Null
            & tar.exe -xf $package -C $staging
            if ($LASTEXITCODE) { throw 'Source extraction failed' }
            [IO.Directory]::CreateDirectory((Split-Path $tree)) | Out-Null
            [IO.Directory]::Move($staging,$tree)
        } finally { if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force } }
    }
    $env:HERMES_HOME = Join-Path $root 'home'
    $env:HERMES_INSTALL_ROOT = $tree
    $env:HERMES_RUNTIME_DIR = Join-Path $env:HERMES_HOME 'tools'
    $env:HERMES_PROFILE = $null
    $env:UV_NO_CONFIG = '1'
    $env:UV_PYTHON_INSTALL_DIR = Join-Path $env:HERMES_RUNTIME_DIR 'bootstrap-python'
    $env:UV_CACHE_DIR = Join-Path $env:HERMES_RUNTIME_DIR 'uv-cache'
    if (!(Test-Path -LiteralPath $env:HERMES_HOME)) {
        [IO.Directory]::CreateDirectory($env:HERMES_HOME) | Out-Null
        [IO.File]::Copy((Join-Path $tree 'scripts/native-intel-profile.yaml'),(Join-Path $env:HERMES_HOME 'config.yaml'),$false)
    }
    foreach ($subdir in @('cron','sessions','logs','logs/curator','memories','pairing','hooks','image_cache','audio_cache','skills')) {
        [IO.Directory]::CreateDirectory((Join-Path $env:HERMES_HOME $subdir)) | Out-Null
    }
    function Install-LocalHermes {
        . (Join-Path $tree 'scripts/install.ps1') -HermesHome $env:HERMES_HOME -InstallDir $tree -NonInteractive -SkipBrowser -SkipComputerUse
        Stage-PythonDeps
        $boot = Get-BootstrapPython
        & $boot -I -X utf8 (Join-Path $tree 'hermes_cli/_launchers.py') (Join-Path $tree '.hermes/bin')
        if ($LASTEXITCODE) { throw 'Hermes launcher publication failed' }
    }
    Install-LocalHermes
    $launcher = Join-Path $tree '.hermes/bin/hermes.exe'
    if (![IO.File]::Exists($launcher)) { $launcher = Join-Path $tree '.hermes/bin/hermes.cmd' }
    $env:HERMES_MANAGED = 'unofficial-intel'
    & $launcher --version
    if ($LASTEXITCODE) { throw 'Installed Hermes CLI did not start; active release was not switched' }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tree 'scripts/intel-ovms/provision.ps1')
    if ($LASTEXITCODE) { throw 'Intel provisioning failed; active release was not switched' }
    Copy-Item -LiteralPath "$PSScriptRoot/Launch Hermes.cmd" -Destination $root -Force
    $next = Join-Path $root 'next.txt'
    $current = Join-Path $root 'current.txt'
    [IO.File]::WriteAllText($next,$version,[Text.Encoding]::ASCII)
    if ([IO.File]::Exists($current)) { [IO.File]::Replace($next,$current,(Join-Path $root 'previous.txt')) }
    else { [IO.File]::Move($next,$current) }
    Write-Host "Installed. Launch with: $root\Launch Hermes.cmd"
} finally { $lock.Dispose() }