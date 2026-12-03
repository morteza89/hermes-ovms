# 0.5A: Hermes Windows installation feasibility

2026-12-02. Partial result; installation is NOT demonstrated. No Hermes activation, package install, feature enablement, policy change, tracing setup or user configuration change was performed. The PowerShell terminal hosted read-only research and compiler commands, not a Hermes installer. The unpackaged C# probe uses Windows package APIs directly; it needs no PowerShell subprocess. Its install branch has only been compiled.

## Evidence and scope

Host reported `Microsoft Windows NT 10.0.26300.0`, x64-based HP OmniBook Ultra Flip Laptop 14-fh0xxx. `Get-Command` found neither `WindowsSandbox.exe` nor `Get-VM`. This does not prove there is no VM elsewhere; no disposable guest was identified or authorized. App Installer registration was `Microsoft.DesktopAppInstaller_8wekyb3d8bbwe`, version `1.29.380.0`, signature kind `Store`. No interactive deployment was attempted on this physical host.

The [official site](https://hermes-agent.nousresearch.com/) linked [Store product 9PMXK8CZC7KR](https://apps.microsoft.com/detail/9PMXK8CZC7KR) and a setup EXE. The latter is not evidence for the MSIX path and was not downloaded. The [Hermes guide](https://github.com/NousResearch/hermes-agent/blob/c4a4065031272550eacc162b021787861f8fa25c/website/docs/getting-started/installation.md) documents opening the `.appinstaller`; the [release writer](https://github.com/NousResearch/hermes-agent/blob/c4a4065031272550eacc162b021787861f8fa25c/scripts/bundles/release_artifacts.py) publishes the stable path. One auxiliary GitHub raw-doc read was rate-limited (HTTP 429); package fields below come from live metadata, not extrapolation from that read.

### Read-only commands and observed fields

From the workspace root, Windows PowerShell 5.1. These inspect metadata only; do not run the VM trial on the host.

```powershell
[Environment]::OSVersion.VersionString
Get-CimInstance Win32_ComputerSystem | Select-Object Manufacturer,Model,SystemType
Get-Command dotnet,csc.exe,WindowsSandbox.exe,Get-VM -ErrorAction SilentlyContinue | Select-Object Name,Source
Get-AppxPackage | Where-Object { $_.Name -match 'Hermes|DesktopAppInstaller' } | Select-Object Name,PackageFamilyName,Version,SignatureKind
dotnet --list-sdks
$catalog=Invoke-RestMethod 'https://displaycatalog.mp.microsoft.com/v7.0/products/9PMXK8CZC7KR?market=US&languages=en-US'
$catalog.Product.Properties | Select-Object PackageFamilyName,PackageIdentityName
$uri='https://hermes-assets.nousresearch.com/releases/win32/stable/stable.appinstaller'
$response=Invoke-WebRequest -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 20 $uri
$xml=New-Object System.Xml.XmlDocument; $xml.XmlResolver=$null; $xml.Load($response.RawContentStream)
$root=$xml.DocumentElement
[pscustomobject]@{Status=$response.StatusCode;Self=$root.GetAttribute('Uri');Version=$root.GetAttribute('Version');Name=$root.MainBundle.Name;Publisher=$root.MainBundle.Publisher;Bundle=$root.MainBundle.Uri} | Format-List
[Windows.Management.Deployment.PackageManager,Windows.Management.Deployment,ContentType=WindowsRuntime].GetMethods() | Where-Object Name -eq AddPackageByAppInstallerFileAsync | ForEach-Object ToString
```

Observed Store catalog: `Hermes Agent`, `Nous Research Inc.`, `NousResearchInc.HermesAgent_sznbd6dv1j3v4`. The stable descriptor returned HTTP `200`; self URI matched `$uri`; version `2026.6864.2132.0`; main bundle `NousResearch.HermesBundled`; publisher `CN=Nous Research Inc., O=Nous Research Inc., L=Austin, S=Texas, C=US`; bundle URI `https://hermes-assets.nousresearch.com/releases/tag/rc.3-v0.22.0/HermesBundled-2026.6864.2132.0-win.msixbundle`. The first XML cast failed on a byte-array response; reading the response stream succeeded. This is live metadata, **not** payload signature verification. The GitHub latest source release returned `v0.23.6`; neither that tag nor the package version proves the CLI version inside. Resolve the RC-tagged target with Nous before qualification.

Reflection returned `AddPackageByAppInstallerFileAsync(System.Uri, Windows.Management.Deployment.AddPackageByAppInstallerOptions, Windows.Management.Deployment.PackageVolume)` returning an async operation with deployment progress. That establishes method presence only.

### Follow-up: physical host and full artifact verification (2026-12-02)

`Get-CimInstance Win32_ComputerSystem` reported `HypervisorPresent : True` on the same physical HP. `Get-Command` found none of `Get-VM`, `WindowsSandbox.exe`, `VBoxManage.exe`, `vmrun.exe`, `qemu-system-x86_64.exe`, `multipass.exe`; default VirtualBox/VMware management executable paths yielded no guest listing. `Get-CimInstance -Namespace root/virtualization/v2 -ClassName Msvm_ComputerSystem` returned `Invalid namespace`. No accessible disposable guest or explicit guest approval. This is not a claim that no remote VM exists.

The live descriptor specifies `OnLaunch HoursBetweenUpdateChecks="12"`. HEAD on its bundle returned `200`, `4333826858` bytes, range `bytes`. Verification used a fresh temporary `.msixbundle` path (`$file`), no redirects, no package activation, and removed the file in `finally`. Commands against the descriptor's reviewed RC-tagged `$uri` (the **bundle** URI for this block):

```powershell
curl.exe --proto '=https' --fail --silent --show-error --connect-timeout 15 --max-time 900 --output $file $uri
Get-FileHash $file -Algorithm SHA256
& "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe" verify /pa /v $file
```

Actual output: `Bytes: 4333826858`; SHA-256 `45FAA4E1846096F8D68A3F76E2FC70F505C9DF596D86C1190811A2E64BB148E4`; `Issued to: Nous Research Inc.`; `The signature is timestamped: Tue Oct 13 17:53:39 2026`; `Number of files successfully Verified: 1`; `Number of warnings: 0`; `Number of errors: 0`; `SignTool exit: 0`. Reading `AppxMetadata/AppxBundleManifest.xml` with `System.IO.Compression.ZipFile.OpenRead` returned the **same full publisher DN, identity and version as the descriptor**. Application packages: `HermesBundled-0.22.0-win-x64.msix` and ARM64 counterpart; both declare `Windows.Desktop`, `MinVersion="10.0.22621.0"`, `MaxVersionTested="10.0.26100.0"` (not a maximum supported OS). No CLI runtime version was observed. The digest identifies these bytes; it is not an independently published lock.

### Build and actual test output

The entire experiment is one x64 C# source file. No NuGet, SDK install, shell wrapper or service. The first compilation without the facade failed with `CS0012` (System.Runtime reference missing). Final build and invocations:

```powershell
$meta="$env:windir\System32\WinMetadata"
$facade="${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\Facades\System.Runtime.dll"
& "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /platform:x64 /out:experiments\0.5A\Probe.exe /r:System.Management.dll "/r:$facade" "/r:$meta\Windows.Management.winmd" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.ApplicationModel.winmd" "/r:$meta\Windows.System.winmd" experiments\0.5A\Probe.cs
.\experiments\0.5A\Probe.exe
"Inventory exit: $LASTEXITCODE"
.\experiments\0.5A\Probe.exe --unknown
"Unknown argument exit: $LASTEXITCODE"
.\experiments\0.5A\Probe.exe --check-guest
"Guard exit: $LASTEXITCODE"
```

```text
warning CS1701: Assuming assembly reference 'System.Runtime, Version=4.0.0.0' [matches Version=4.1.2.0; compiler warning abbreviated]
Current-user Hermes/Nous package candidates: 0
Visible hermes.exe paths: 0
HERMES_HOME override: unset
Inventory exit: 0
Unknown argument exit: 2
Refused: not a recognized x64 Hyper-V guest. No deployment requested.
Guard exit: 8
```

| Test | Result | Interpretation |
|---|---|---|
| Official stable descriptor and Store metadata | PASS | Distinct package identities. |
| Actual bundle signature, manifest and x64 target | PASS | Full timestamped signature accepted by local SignTool; identity/version/publisher match. |
| Stable target equals latest source release tag | FAIL (comparison only) | `rc.3-v0.22.0` differs from `v0.23.6`. Whether this Desktop release is intentional is BLOCKED pending Nous confirmation. |
| Physical-host refusal | PASS | Read-only guard test returned 8; native install command was not run. |
| Unpackaged C# current-user enumeration, no candidate present | PASS | Real WinRT enumeration; `hermes.exe` path scan is corroboration only, not comprehensive detection of source installs. |
| Positive qualified reuse | BLOCKED | No matching installed package. Identity alone does not establish version, provenance, CLI usability or supported APIs. |
| Unpackaged native installation | BLOCKED | Method exists and call compiles; consent, policy, dependencies and result untested. |
| Opening official descriptor via Windows App Installer | BLOCKED | App Installer present; no permission to initiate installation on this host. Relative reliability unknown. |
| Post-install alias, launch, CLI version and provenance | BLOCKED | No Hermes package launched. |
| Actual home/profile and installed LLM/STT interfaces | BLOCKED | Unset override is not the actual data path; upstream source is not the installed build. |
| Installation and first-launch PowerShell involvement | BLOCKED | No deployment/activation trace. Upstream later-update staging explicitly includes PowerShell. |
| Registered update owner | BLOCKED | Descriptor self URI is not proof of OS registration. Store and App Installer channels must be checked separately. |

## Approval-only guest procedure (not run)

1. Provide a disposable serviced Windows 11 x64 VM and approve guest package installation, first launch and process/file tracing. Use a fresh standard-user profile with no credentials, mapped user home or shared Hermes state. Snapshot before either arm. Do not enable a host feature, weaken policy, install a certificate, force an update, or proceed over an existing installation. A negative probe is not proof of a clean VM; establish cleanliness from the image and snapshot.
2. Before capture, verify the live descriptor still agrees with the reviewed identity, publisher, same-origin HTTPS bundle and approved release. Stop on change. Copy the compiled probe into the guest; run `Probe.exe` in Command Prompt. Capture a baseline of current-user package registrations and aliases. Start an approved guest-only process/file trace with process creation for all users/services, timestamps, parent IDs, images, loaded modules and dropped-event accounting (e.g. existing Procmon). Use a benign `cmd.exe /c exit` marker to verify collection; exclude no deployment brokers. If tracing is unavailable, the PowerShell criterion stays blocked.
3. Arm A (App Installer first): verify the baseline snapshot ID, manifest identity and expected release. Open the reviewed downloaded descriptor in Windows App Installer; check publisher before consenting. Do not invoke the web protocol, bare bundle or bootstrap EXE. Record prompts, time and deployment diagnostics. Complete steps 5-8, export evidence and **restore the original snapshot** before arm B.
4. Arm B only if approved and permitted without extra privileges: from the restored baseline in Command Prompt run `Probe.exe --check-guest` then `Probe.exe --approved-clean-vm-native-install`; type `INSTALL` only after confirming the guest, clean account and snapshot. Native trial recognizes only Microsoft Hyper-V guest hardware; recognition is not approval or proof of disposability. Do not spoof hardware or change hosts to defeat refusal. Record exit code, HRESULT, deployment activity, time and prompts. On access, capability or policy denial stop, not elevate; on timeout reconcile state before reset. Repeat steps 5-8 and restore again. Use an already authorized trace facility; if collection requires unapproved privileges stop and report the blocker.
5. After each arm, run `Probe.exe` and `where.exe hermes` in a fresh Command Prompt. Inspect the installed package manifest for its declared execution alias and compare publisher, package full name/version, architecture, signature kind and health against the approved bundle. Do not execute an unrelated PATH match. Run the verified alias with `--help`, then the version option it advertises, and `doctor` for provenance. Record both package and CLI version. Mark missing/disabled or ambiguous aliases as such. Rerun inventory over this installation without installing again (positive reuse test).
6. Only in the clean guest account: trace file access on first CLI and Desktop launches separately to identify effective data root, active profile and configuration path; record paths, not contents. Cross-check `doctor` and CLI help. Use a second guest-only profile or process-scoped `HERMES_HOME` for config tests. Inspect `config --help`; read nonsensitive fields via `config get` and test a named provider and explicit STT route **only in that disposable profile**. Confirm effective values survive a process restart and that the shipped runtime exposes the transcription registration contract (not just arbitrary YAML key storage). Record separately what was read from the bundle vs exercised. No OVMS, inference or external credentials.
7. The no-argument probe calls `Windows.ApplicationModel.Package.GetAppInstallerInfo()` for recognized identities. Compare its reported URI with the reviewed self URI; reconcile with `doctor`, package identity and Windows deployment records. For a Store-owned reference fixture verify Store signature/provenance independently; do not convert it to App Installer ownership. Inspect update settings without triggering an upgrade. If the owner cannot be established, leave it blocked.
8. Compare trace intervals for install, first CLI launch, first Desktop launch and updater activity. Look for `powershell.exe`, `pwsh.exe`, script arguments, and in-process automation-engine loads, including deployment services outside the initiating process tree. Report only what the capture covers. Save redacted evidence before reverting the guest. No changes to the host Hermes environment.

Recommendation: prefer Windows App Installer consent for a fresh supported package and reuse qualified Store installations in place. Native unattended deployment is a candidate only if it preserves the same registered update URI and succeeds under target standard-user policy. Neither route is qualified yet. Stop at 0.5A.