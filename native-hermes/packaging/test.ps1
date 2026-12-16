param([string]$Package = "$PSScriptRoot/../../dist/Hermes-Intel-Unofficial-IsvCandidate.zip")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$work = Join-Path "$PSScriptRoot\..\..\dist" ('hi-' + [guid]::NewGuid().ToString('N').Substring(0,8))
$unpacked = Join-Path $work 'package'
$install = Join-Path $work 'private install'
$fixture = Join-Path $work 'fixture'
function Check($ok,$message) { if (!$ok) { throw $message } }
function Run-Installer($target) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$unpacked/install-native-windows.ps1" -Destination $target | Out-Host
    return $LASTEXITCODE
}
try {
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path $Package).Path,$unpacked)
    $payload = Join-Path $unpacked 'source.zip'
    $source = Join-Path $work 'real'
    [IO.Directory]::CreateDirectory($source) | Out-Null
    & tar.exe -xf $payload -C $source
    Check ($LASTEXITCODE -eq 0) 'Real source extraction failed'
    $overlay = (Resolve-Path "$PSScriptRoot/../overlay").Path
    foreach ($file in (Get-ChildItem -LiteralPath $overlay -Recurse -File -Force)) {
        $relative = $file.FullName.Substring($overlay.Length+1)
        Check ((Get-FileHash -LiteralPath $file.FullName).Hash -eq (Get-FileHash -LiteralPath (Join-Path $source $relative)).Hash) "Overlay mismatch: $relative"
    }
    $env:LOCALAPPDATA = $work
    $env:HERMES_HOME = Join-Path $work 'test-home'
    $manifest = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$source/scripts/install.ps1" -Manifest) | ConvertFrom-Json
    Check ($manifest.stages.name -contains 'python-deps') 'Missing upstream PM stage'
    Check ((Run-Installer $work) -ne 0) 'Installer accepted existing unowned directory'
    $provider = 'plugins/model-providers/intel-ovms-local'
    foreach ($dir in @('scripts/intel-ovms',$provider)) { [IO.Directory]::CreateDirectory("$fixture/$dir") | Out-Null }
    foreach ($file in @('LICENSE','scripts/native-intel-profile.yaml',"$provider/plugin.yaml")) { [IO.File]::Copy("$source/$file","$fixture/$file") }
    [IO.File]::WriteAllText("$fixture/scripts/install.ps1", @'
param($HermesHome,$InstallDir,[switch]$NonInteractive,[switch]$SkipBrowser,[switch]$SkipComputerUse)
function Stage-Prerequisites { }
function Stage-PythonDeps { [IO.Directory]::CreateDirectory("$InstallDir/.hermes/bin") | Out-Null; [IO.File]::WriteAllText("$InstallDir/.hermes/bin/hermes.cmd", "@if `"%~1`"==`"--version`" exit /b 0`r`n@exit /b 23`r`n") }
function Get-BootstrapPython { return (Join-Path $InstallDir 'test-bootstrap.cmd') }
'@)
    [IO.File]::WriteAllText("$fixture/test-bootstrap.cmd","@exit /b 0`r`n")
    $provision = "$fixture/scripts/intel-ovms/provision.ps1"
    [IO.File]::WriteAllText($provision,'exit 0')
    [IO.File]::Delete($payload)
    & tar.exe -acf $payload -C $fixture LICENSE scripts plugins test-bootstrap.cmd
    Check ($LASTEXITCODE -eq 0) 'Fixture archive failed'
    Check ((Run-Installer $install) -eq 0) 'Fixture install failed'
    $config = "$install/home/config.yaml"
    Check ((Get-FileHash $config).Hash -eq (Get-FileHash "$source/scripts/native-intel-profile.yaml").Hash) 'Fresh profile was not seeded'
    [IO.File]::WriteAllText($config,'user-config')
    [IO.File]::WriteAllText("$install/home/.env",'test-sentinel')
    Check ((Run-Installer $install) -eq 0) 'Fixture reinstall failed'
    $current = [IO.File]::ReadAllText("$install/current.txt")
    [IO.File]::WriteAllText($provision,'exit 12')
    [IO.File]::Delete($payload)
    & tar.exe -acf $payload -C $fixture LICENSE scripts plugins test-bootstrap.cmd
    Check ($LASTEXITCODE -eq 0) 'Upgrade fixture archive failed'
    Check ((Run-Installer $install) -ne 0) 'Failed provisioner was ignored'
    Check ([IO.File]::ReadAllText("$install/current.txt") -eq $current) 'Failed upgrade switched releases'
    Check ([IO.File]::ReadAllText($config) -eq 'user-config') 'Configuration changed'
    Check ([IO.File]::ReadAllText("$install/home/.env") -eq 'test-sentinel') 'Credentials changed'
    & "$install/Launch Hermes.cmd" test-dispatch
    Check ($LASTEXITCODE -eq 23) 'Private launcher did not dispatch to selected release'
    & "$install/Launch Hermes.cmd" --version
    Check ($LASTEXITCODE -eq 0) 'Private launcher failed successful dispatch'
    $forward = Join-Path $work 'Hermes-Intel-Unofficial'
    [IO.Directory]::CreateDirectory($forward) | Out-Null
    [IO.File]::WriteAllText("$forward\Launch Hermes.cmd", "@if `"%~1`"==`"--version`" exit /b 0`r`n@exit /b 23`r`n")
    & "$unpacked/Launch Hermes.cmd" test-dispatch
    Check ($LASTEXITCODE -eq 23) 'ZIP forwarding launcher lost nonzero exit'
    & "$unpacked/Launch Hermes.cmd" --version
    Check ($LASTEXITCODE -eq 0) 'ZIP forwarding launcher failed successful dispatch'
    Write-Output 'PASS: archive overlay, upstream manifest, ownership guard, new profile, reinstall, failed upgrade, direct and forwarding launch exit codes'
} finally { if ([IO.Directory]::Exists($work)) { Remove-Item -LiteralPath $work -Recurse -Force } }