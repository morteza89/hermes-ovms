param(
    [Parameter(Mandatory)][string]$Package,
    [string[]]$SourceRoot = @(),
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$work = Join-Path ([IO.Path]::GetTempPath()) ('hi-' + [guid]::NewGuid().ToString('N').Substring(0,8))
$packageDir = Join-Path $work 'package'
$local = Join-Path $work 'local'
$root = Join-Path $local 'Hermes-Intel-Unofficial'
$windows = $env:SystemRoot
function Run-Private([string]$name,[string]$command) {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $start = [Diagnostics.ProcessStartInfo]::new("$windows\System32\WindowsPowerShell\v1.0\powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encoded")
    $start.WorkingDirectory = $packageDir
    $start.UseShellExecute = $false
    $start.EnvironmentVariables.Clear()
    foreach ($key in @('SystemRoot','windir','ComSpec','PATHEXT','PROCESSOR_ARCHITECTURE','NUMBER_OF_PROCESSORS','OS','ProgramFiles','ProgramFiles(x86)','ProgramW6432','ProgramData','SystemDrive','USERNAME','COMPUTERNAME')) {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $start.EnvironmentVariables[$key] = $value }
    }
    $private = @{Path="$windows\System32;$windows;$windows\System32\WindowsPowerShell\v1.0"; LOCALAPPDATA=$local; APPDATA="$work\roaming"; USERPROFILE="$work\profile"; HOME="$work\profile"; HOMEPATH=("$work\profile").Substring(2); HOMEDRIVE=$work.Substring(0,2); TEMP="$work\tmp"; TMP="$work\tmp"; PYTHONUTF8='1'; GIT_TERMINAL_PROMPT='0'}
    foreach ($entry in $private.GetEnumerator()) { $start.EnvironmentVariables[$entry.Key] = $entry.Value }
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $child = [Diagnostics.Process]::Start($start)
    $stdout = $child.StandardOutput.ReadToEndAsync()
    $stderr = $child.StandardError.ReadToEndAsync()
    $child.WaitForExit()
    [IO.File]::WriteAllText("$work\$name.out",$stdout.Result)
    [IO.File]::WriteAllText("$work\$name.err",$stderr.Result)
    Write-Host "$name exit $($child.ExitCode)"
    if ($child.ExitCode) { throw "See $work\$name.out and $work\$name.err" }
    return $stdout.Result
}
try {
    Write-Host "Disposable trial: $work"
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path $Package).Path,$packageDir)
    foreach ($dir in @('local','roaming','profile','tmp')) { [void][IO.Directory]::CreateDirectory("$work\$dir") }
    if ($SourceRoot.Count) {
        $source = "$work\staged"
        [void][IO.Directory]::CreateDirectory($source)
        & tar.exe -xf "$packageDir\source.zip" -C $source scripts/intel-ovms
        if ($LASTEXITCODE) { throw 'Cannot extract native provisioner' }
        $mirrors = ($SourceRoot | ForEach-Object { "'" + (Resolve-Path $_).Path.Replace("'","''") + "'" }) -join ','
        Run-Private 'preprovision' "`$ErrorActionPreference='Stop'; & '../staged/scripts/intel-ovms/provision.ps1' -Offline -SourceRoot @($mirrors)"
    }
    Run-Private 'install' "`$ErrorActionPreference='Stop'; & './install-native-windows.ps1'"
    $launch = "& (Join-Path `$env:LOCALAPPDATA 'Hermes-Intel-Unofficial\Launch Hermes.cmd')"
    Run-Private 'version' "$launch --version; exit `$LASTEXITCODE"
    $path = Run-Private 'config' "$launch config path; exit `$LASTEXITCODE"
    if ($path -notmatch [regex]::Escape("$root\home\config.yaml")) { throw "Unexpected config path: $path" }
    Write-Output "PASS: real package install, launcher version and private config path"
} finally {
    if (!$Keep -and [IO.Directory]::Exists($work)) { Remove-Item -LiteralPath $work -Recurse -Force }
}