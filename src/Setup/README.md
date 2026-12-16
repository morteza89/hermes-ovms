# Hermes OVMS Setup (Preview Foundation)

This directory contains a standalone Windows GUI setup foundation for Hermes + OVMS.

## Important Scope Notice

- This app is **preview-only orchestration**.
- It executes the bundled `HermesOvms.Preview` output and captures output.
- It does **not** bypass security controls, approval gates, signatures, or policy checks.
- It can reuse stock Hermes when already present.
- If stock Hermes is absent, it can install the pinned official Hermes MSIX bundle directly for the current user through Windows PackageManager APIs after verifying the pinned SHA-256 and signed identity.
- It installs the native `intel-ovms-local` model-provider plugin into the isolated Hermes home. The provider starts OVMS and discovers live `/v1/models` aliases; `/model` switching is performed inside Hermes.
- It can run preview loopback OVMS readiness checks after staging, but live chat remains a demo until provider runtime approval is fully qualified.
- It must **not** be presented as production qualification.
- `install` and `repair` are not download-free: after confirmation they may download about 21.3 GB (46 signed files plus the separately pinned 27B snapshot), write an isolated `HERMES_HOME`, and select an unauthenticated local HTTP chat endpoint. Native chat verifies its held child's connected socket before sending requests; this developer preview is still not a general confidentiality boundary.

## What It Does

- Provides a native WinForms GUI with:
  - Clear preview warning banner.
  - Explicit scope warning that this is not production and not inference readiness evidence.
  - Action selection for `demo install`, `discover`, `verify-inputs`, `plan`, `install`, `repair`, `verify-installed`, `rollback`, `uninstall`.
  - A guided workflow started by **Run setup**, with separate default-No confirmations for missing Hermes installation, payload install/repair, and loopback readiness launches. Opening the form does not start setup. Declining stops subsequent steps; retry starts a fresh review.
  - Explicit user confirmation prompts before operations that may download, install, repair, rollback, or uninstall preview-owned state.
  - Responsive status and live stdout/stderr logging.
  - User cancellation confirmation that warns about abrupt termination and waits for bounded cleanup confirmation.
  - Bounded shutdown recovery if redirected stdout/stderr do not close after root process exit.
- Supports optional absolute `HERMES_OVMS_IMPORT` directory injection.
- Auto-resolves only the bundled `HermesOvms.Preview.exe` and checks that required asset files exist beside it. This is a layout check, not executable or asset signature/digest verification; authenticated asset verification belongs to the Preview workflow.
- For `install` and `repair`, automatically runs `verify-installed` before reporting installation success.

## Process Containment Safety Notes

- Setup is fail-closed for process containment. If Windows kill-on-close job creation, configuration, or assignment fails, Setup terminates the started preview process and fails the action.
- On cancellation, Setup uses `TerminateJobObject` and then performs a bounded confirmation loop over job active process count (`QueryInformationJobObject`).
- If Setup cannot prove active process count reached zero in time, it reports that processes may remain and does not claim clean shutdown.
- Residual race remains by design: Windows job assignment occurs immediately after `CreateProcess`, but there is still a narrow start-to-assignment window where descendants spawned before assignment can escape job containment unless launch-in-suspended mode is introduced in a future change.

## Diagnostic Limits

- Stdout and stderr each use an independent stateful sanitizer before retention or progress reporting. Known secret environment values are masked; local user names are masked in diagnostic paths, and startup logging shows only the executable file name.
- Streams are read in 4,096-character chunks, with physical lines capped at 128 Ki characters before sanitization. If a line exceeds that cap, the remainder of that stream's diagnostics is withheld and drained, not split into potentially unsafe fragments.
- Sanitized lines and retained result histories use the shared Setup limits; oldest lines are omitted with a notice. Discovery summaries can therefore be unavailable if their lines have aged out of retention.
- The visible UI log is capped at 256 Ki characters. Pending UI messages are capped at 1,000 lines and 256 Ki characters, drained every 100 ms without posting one UI callback per output line. Older pending messages are omitted with a notice.

## What It Does Not Do Yet

- No direct orchestration for `discover-runtime` arguments (`zip`, probe directory, optional GPU UUID).
- No embedded policy visualization beyond what preview command output provides.
- No production release claims and no inference-success claims.

## Build

Bundled Preview publishing is lockfile-enforced and fail-closed:

- Building or publishing Setup restores `src/Preview` with locked mode for `win-x64`.
- Setup never auto-generates or mutates `packages.lock.json`.
- If the existing lock file cannot satisfy the current target/runtime restore, Setup build fails by design until lock maintenance is performed in a separate reviewed change.
- Debug and Release builds default to self-contained `win-x64` executables with the preview bundle. No installed .NET runtime is required. Keep the complete output directory together; this is not a single-file executable or a production-qualified installer.
- Preview is published by explicit build targets, not referenced as an executable assembly. Generated `bin` and `obj` source trees and the nested test sources are excluded from Setup compilation.
- Publish the self-contained GUI and preview together for distribution:

```powershell
$dotnet = "$env:LOCALAPPDATA\Temp\hermes-ovms-dotnet-sdk-10.0.404\dotnet.exe"
& $dotnet publish src/Setup/HermesOvms.Setup.csproj -c Release -p:RestoreLockedMode=true
```

Use the pinned SDK when available:

```powershell
$dotnet = "$env:LOCALAPPDATA\Temp\hermes-ovms-dotnet-sdk-10.0.404\dotnet.exe"
$env:DOTNET_ROOT = Split-Path $dotnet
$env:NUGET_PACKAGES = "$env:USERPROFILE\.nuget\packages\"
& $dotnet build src/Setup/HermesOvms.Setup.csproj -c Debug -p:RestoreLockedMode=true
& $dotnet build src/Setup/HermesOvms.Setup.csproj -c Release -p:RestoreLockedMode=true
```

## Test

The Windows-only test project is self-contained `win-x64` so consent-form tests and sanitized child processes do not depend on a machine-wide .NET desktop runtime.

```powershell
$dotnet = "$env:LOCALAPPDATA\Temp\hermes-ovms-dotnet-sdk-10.0.404\dotnet.exe"
$env:DOTNET_ROOT = Split-Path $dotnet
$env:NUGET_PACKAGES = "$env:USERPROFILE\.nuget\packages\"
& $dotnet restore src/Setup/Tests/HermesOvms.Setup.Tests.csproj --locked-mode
if ($LASTEXITCODE) { throw 'Locked restore failed' }
& $dotnet build src/Setup/Tests/HermesOvms.Setup.Tests.csproj -c Release --no-restore
if ($LASTEXITCODE) { throw 'Setup test build failed' }
& $dotnet test src/Setup/Tests/HermesOvms.Setup.Tests.csproj -c Release --no-build --no-restore
```

## Run

```powershell
& .\src\Setup\bin\Debug\net10.0-windows\win-x64\HermesOvms.Setup.exe

# Release publish output:
& .\src\Setup\bin\Release\net10.0-windows\win-x64\publish\HermesOvms.Setup.exe
```

Launch the GUI and run the desired action.

No executable selection is required in the GUI. If the bundled preview is missing, rebuild or publish Setup. `PublishBundledPreviewOnBuild=false` is an explicit opt-out for builds that do not need a runnable packaged layout.
