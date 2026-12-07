# Hermes + Intel OVMS integration demo

## Integration status

OVMS is not currently a native Hermes plugin. It is a custom provider entry plus a separate STT plugin, so switching models is not fully inside Hermes yet.

Inside Hermes, `/model` currently recognizes `intel-ovms-local`, but only because OVMS serves one alias. It can switch between providers and models when the provider exposes multiple OVMS `/v1/models` entries, but this preview does not yet dynamically discover, load, or unload models. The production plugin needs to register that provider, enumerate OVMS aliases, and manage OVMS/LMM processes per selection.

Today you run OVMS in one terminal and `/model` or `/new` in Hermes. Converting this to the plugin version is the remaining integration work: provider switching works inside Hermes, while OVMS manages model loading and switching behind it.

This branch documents the tested Windows demo. It is not a production release or general hardware compatibility claim.

## After installation

The installer creates OVMS and an isolated Hermes profile. To start local LLM chat:

1. Open a PowerShell window and start OVMS:

Use the bundled Preview executable in the extracted installer package:

```powershell
& ".\dist\HermesOvms-Installer\preview-bundle\HermesOvms.Preview.exe" run-llm --developer-preview --approve-launch
```

Wait for the `READY` line. Keep this window open.

2. Open a second PowerShell window and launch the isolated Hermes profile:

```powershell
$env:HERMES_HOME="$env:LOCALAPPDATA\HermesOvms-DeveloperPreview-2026.5.0-v1\hermes-home"
& 'C:\Program Files\WindowsApps\NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj\app\resources\agent-payload\bin\hermes.exe' chat --provider 'custom:intel-ovms-local' --model 'qwen3.5-4b-int4-ov'
```

Inside Hermes:

- Type `/new` for a clean session.
- Use `/model` to select providers/models when the OVMS provider exposes multiple aliases.
- Press Ctrl+C to leave chat.
- In the OVMS window, press Ctrl+C to stop OVMS.

The isolated provider is configured at `http://127.0.0.1:18082/v1` and uses the `qwen3.5-4b-int4-ov` alias.

## Original developer runbook

**Intel capability work, not a one-installer compatibility claim:** see the [capability policy and Panther Lake diagnostic](docs/capability-admission.md). Broader Intel-generation support is a goal under that policy, not verified. The exact GPU/driver gate below belongs to the **historical signed sequence 1**, not the product's definition of compatible hardware. An unsigned successor is not an install authorization.

**Milestone 4B is open.** This is an opt-in, per-user installer for an isolated stock-Hermes configuration, Intel OVMS 2026.5.0, Qwen3.5-4B and Whisper. It is not a production release or a general Intel GPU compatibility claim. Start on the **second PC**, not the preserved incident laptop. These commands do not require its journal, signing key, user account, file IDs or model cache.

## A. Clone and build

Use unelevated x64 PowerShell, Git for Windows and the pinned Microsoft .NET x64 SDK **10.0.404** (includes the Windows Desktop framework). Use any writable local NTFS checkout. Build output includes the tracked release/config/plugin inputs and can be run from another working directory; keep those inputs beside the apphost. Clone **after the reviewed portability changes have been pushed**:

```powershell
git clone https://github.com/morteza89/hermes-ovms.git
Set-Location -LiteralPath hermes-ovms
git rev-parse HEAD
git status --short --branch
dotnet --list-sdks
```

If the exact SDK is missing, use the [official .NET 10 SDK download](https://dotnet.microsoft.com/download/dotnet/10.0), or install the verified SDK archive **for this user only**:

```powershell
$meta = Invoke-RestMethod https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
$sdkVersion = (Get-Content global.json -Raw | ConvertFrom-Json).sdk.version
$sdk = @($meta.releases.sdks | Where-Object version -eq $sdkVersion)[0]
$asset = @($sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -like '*.zip' })[0]
if (!$asset -or ([uri]$asset.url).Scheme -ne 'https' -or ([uri]$asset.url).Host -ne 'builds.dotnet.microsoft.com') { throw 'SDK archive not found at Microsoft' }
$sdkHome = Join-Path $env:LOCALAPPDATA ("HermesBuildSdk-" + $sdkVersion)
if (Test-Path -LiteralPath $sdkHome) { throw 'SDK destination already exists. Inspect it; do not overwrite.' }
$archive = Join-Path $env:TEMP ("dotnet-sdk-" + [guid]::NewGuid() + '.zip')
Invoke-WebRequest -UseBasicParsing -Uri $asset.url -OutFile $archive
if ((Get-FileHash $archive -Algorithm SHA512).Hash -ne $asset.hash) { throw 'SDK digest mismatch' }
Expand-Archive -LiteralPath $archive -DestinationPath $sdkHome
$env:DOTNET_ROOT = $sdkHome
$env:PATH = "$sdkHome;$env:PATH"
```

```powershell
if ((dotnet --version) -ne '10.0.404') { throw 'Wrong SDK' }
dotnet restore src/Preview/Preview.csproj --locked-mode
if ($LASTEXITCODE) { throw 'Locked restore failed' }
dotnet build src/Preview/Preview.csproj -c Release --no-restore
if ($LASTEXITCODE) { throw 'Build failed' }
$setup = (Resolve-Path '.\src\Preview\bin\Release\net10.0-windows\HermesOvms.Preview.exe').Path
function Invoke-Preview { & $setup @args; if ($LASTEXITCODE) { throw "Preview stopped: $args" } }
Invoke-Preview self-test
```

## B. Check the actual PC

Windows x64 client build 22621+ and the qualified current-user stock Hermes MSIX are required. The active v1 development lock additionally requires its legacy GPU/driver pair. `plan` reports actual adapter IDs/versions. Under v1 only `PCI\VEN_8086&DEV_64A0&SUBSYS_8CDE103C&REV_04` + `32.0.101.9028` passes provisioning. A mismatch is **not** a failed OpenVINO test. Use the capability diagnostic; do not edit the allowlist or issue per-PC locks. Hermes must already be the qualified official MSIX; do not downgrade or modify another registration.

```powershell
$profileSpec = Get-Content config/integration-v1.json -Raw | ConvertFrom-Json
Get-AppxPackage | Where-Object PackageFullName -eq $profileSpec.PackageFullName | Select-Object Name,Version,PackageFullName
$root = Join-Path $env:LOCALAPPDATA 'HermesOvms-DeveloperPreview-2026.5.0-v1'
$homePreview = Join-Path $root 'hermes-home'
$mainHome = if ($env:HERMES_HOME) { $env:HERMES_HOME } else { Join-Path $env:LOCALAPPDATA 'hermes' }
$mainConfig = Join-Path $mainHome 'config.yaml'
function Main-Hash { if (Test-Path -LiteralPath $mainConfig) { (Get-FileHash -LiteralPath $mainConfig).Hash } else { '<absent>' } }
$baseline = Main-Hash
if (Test-Path -LiteralPath $root) { throw 'Expected a fresh second-PC preview root; do not delete or adopt existing state' }
Invoke-Preview plan
```

Require `INSTALL READY`: at least 24 GiB free disk, 10 GiB available RAM **and** 10 GiB remaining commit. Install and launch independently recheck admission. Do not adjust security, clock or page file. Preserve the baseline for each additional existing home you use; no main profile is selected by the installer.

## C–E. Install, verify and repair

The signed [release manifest](experiments/4B/release.json) covers **46 files, 5,352,081,543 bytes**. Installation obtains them directly from GitHub Releases and the two immutable Hugging Face revisions. No Python downloader, API key, previous cache, or private signing key required. Transport starts only at authorized HTTPS URLs, follows bounded allowlisted publisher redirects, then checks length and SHA-256. A changed CDN, unavailable source, license/access denial or changed content is a stop, not permission to use a mirror. Fetch is permitted; redistribution is **not** authorized. Do not upload archives, imports or weights to GitHub. Interrupted transfers restart the interrupted artifact; completed transactions are rehashed and reused, not byte-range resumed. Ownership conflicts stop for review.

For authorized local acquisition on the second PC instead, set `$env:HERMES_OVMS_IMPORT` to an absolute directory of 46 ordinary files named **exactly** by target `Id` (e.g. `ovms`, without an extension). Use `Invoke-Preview verify-inputs` to rehash the full import against the authenticated lock. The installer uses only the selected source, never falls back from an invalid import. For direct publisher download leave the variable unset. Source verification is not deployment verification.

```powershell
Invoke-Preview install --developer-preview
Invoke-Preview verify-installed --developer-preview
$statePath = Join-Path $root 'preview-state.json'
function Reuse-Evidence {
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    $ops = @($state.Cache.Operations.PSObject.Properties | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" })
    if ($ops.Count -ne 46 -or !$state.Tree -or !$state.Enrollment -or !$state.HomeId -or $state.Removing) { throw 'Incomplete installation' }
    [ordered]@{Home=$state.HomeId; Enrollment=$state.Enrollment; Tree=$state.Tree; Operations=$ops} | ConvertTo-Json -Compress -Depth 20
}
$before = Reuse-Evidence
Invoke-Preview repair --developer-preview
Invoke-Preview verify-installed --developer-preview
if ((Reuse-Evidence) -cne $before) { throw 'Repair changed installation receipts' }
if ((Main-Hash) -ne $baseline) { throw 'Existing Hermes profile changed' }
```

`verify-installed` rehashes the 46 committed signed artifacts, checks the enrolled deployment tree, isolated provider, LLM/STT selections and plugin. Do not interpret that as a successful inference. The selected graphs and model paths are created for this PC. Development sequence 1 expires **2026-12-18 02:06:57 UTC**. The bootstrap digest and public signer pin authorize only this development lock, not a production installer or upstream attestation. Installation and execution require a current release. After expiry, fixture-tested removal requires the original signed release, a matching existing acceptance floor and owned receipts; physical recovery remains unqualified.

## F–K. Separately authorized live tests

**First live gate: get explicit authorization on the second PC before running `run-llm`.** Stop if either port is in use, including by another OVMS. Do not kill or adopt a listener. Run one manager at a time; it rechecks the signed deployment and binds readiness to its observed child PID, connected socket and model alias. All commands here are for later operator execution, not part of install.

```powershell
if (Get-NetTCPConnection -State Listen | Where-Object { $_.LocalPort -in 18082,18083 }) { throw 'LLM ports occupied' }
Invoke-Preview run-llm --developer-preview --approve-launch
```

* **G, GPU evidence:** in a second unelevated shell, enter the PID from this manager's `READY` observation. Compare image and start time with that observation. Sample **during** the authorized workload; map the reported engine adapter to the Intel GPU in Task Manager (Details: GPU engine; Performance: adapter name). Capture PID-linked activity; device detection, a graph requesting `GPU`, or idle zero counters are **not proof**. English counter names below; localized systems may require the local counter name.

```powershell
$child = [int](Read-Host 'OVMS PID from the current READY line')
Get-Process -Id $child | Select-Object Id,Path,StartTime
Get-Counter '\GPU Engine(*)\Utilization Percentage' -SampleInterval 1 -MaxSamples 20 | ForEach-Object { $_.CounterSamples | Where-Object { $_.InstanceName -like "pid_${child}_*" -and $_.CookedValue -gt 0 } | Select-Object InstanceName,CookedValue }
```

* **H/I, one stock chat and one harmless tool call: BLOCKED.** The current stock HTTP client does not authenticate its own socket against the managed child. The [historical bounded tool trial](experiments/3B.2/README.md) cannot be run unchanged. A reviewed adapter for this installation must enforce connected-peer identity, isolated home, loopback-only traffic, one allowed `get_fixture_value` call with exact arguments and a marker, and fail closed on outage. There is no approved chat/tool command yet; do not substitute `curl`, generic tools, cloud fallback or an unguarded stock chat.
* **J, Whisper:** stop the LLM with Ctrl+C and confirm exit first. With separate permission, `Invoke-Preview run-whisper --developer-preview --approve-launch` is readiness **only**, on free loopback ports 18084/18085. Transcription remains **blocked** until a reviewed [worker enrollment](experiments/2C.2/README.md) binds this new manager build, held child, generation, worker and connected socket; then use an approved nonprivate WAV. The stock plugin is installed, not authenticated to a worker by registration alone. No transcription command is authorized yet.
* **K, restart:** record PID/start time and generation, Ctrl+C, and run the checks below in the manager shell. Only after a clean stop and separate permission, repeat the same launch command. Require a new child identity and generation with the expected alias; stop it again. A timeout, port conflict or missing identity is a failure, not authorization to retry against the old listener.

```powershell
$oldChild = [int](Read-Host 'PID from the just-stopped READY line')
if (Get-Process -Id $oldChild -ErrorAction SilentlyContinue) { throw 'PID still present; inspect before restart' }
if (Get-NetTCPConnection -State Listen | Where-Object { $_.LocalPort -in 18082,18083,18084,18085 }) { throw 'Listener remains' }
```

## L–M. Preserve settings and test removal

Run only on this second PC with no manager running. Rollback is removal of this single preview version; unrelated home data and the anti-replay floor remain. Reinstall creates new operations; repair within a generation must preserve them.

```powershell
if ((Main-Hash) -ne $baseline) { throw 'Existing Hermes settings changed' }
Invoke-Preview rollback --developer-preview
function Check-Removed {
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    if ($state.Tree -or $state.Enrollment -or $state.Cache -or $state.Removing -or (Test-Path (Join-Path $root 'ovms-deployment-v1'))) { throw 'Removal incomplete' }
    if ((Main-Hash) -ne $baseline) { throw 'Existing Hermes settings changed' }
}
Check-Removed
Invoke-Preview plan
Invoke-Preview install --developer-preview
Invoke-Preview verify-installed --developer-preview
if ((Reuse-Evidence) -ceq $before) { throw 'Unexpected reuse of removed generation' }
Invoke-Preview uninstall --developer-preview
Check-Removed
```

## Qualification and transfer

Tested from a clean Git-index export in another directory with no prior build output or experiment snapshots, .NET 10.0.404 and a new NuGet package directory. Foundation 107/107; configuration 67/67; inert runtime 12/12; plugin fixtures 18/18; preview 11/11 (7 lifecycle, 4 acquisition transport). Missing import and a wrong-hash archive of the signed length were refused. **Full public acquisition verified:** `verify-inputs` streamed all 46 signed targets (5,352,081,543 bytes) from the publishers and every hash matched. This optional standalone check does not retain payloads; do not run it before normal install unless you intend to transfer them twice. Physical second-PC installation, GPU execution and live Hermes requests **were not tested**. See [preview limits and physical acceptance](src/Preview/README.md) and [incident history](src/Preview/journal-reinstall.md); the old incident is not a transfer prerequisite. Production protected installation, loader enforcement, independent manager trust and stock-chat endpoint protection remain open. No model or credential belongs in the source checkout.