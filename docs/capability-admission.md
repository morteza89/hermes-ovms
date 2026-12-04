# One installer, independent qualification stages

**4B open.** Windows IDs and driver versions are observations, not the product's supported-device list. Hardware qualification is evidence about a combination, not a credential embedded in an installer. No PTL exception, speculative driver minimum, new model, CPU/NPU fallback or cloud fallback.

## Transfer verification, 2026-12-04

The failed runbook verifier looked for a top-level `Kind=runtime` and `Url`. It selected no row and stopped **before HTTP or cryptographic verification**. The correct fields are `Targets[Id == Provisioning.RuntimeId].Policy.Kind` (`ovms`) and `.Policy.Source`. The documented lookup was executed against the pinned payload. Anonymous HTTPS ranged GET: `302` then `206`, one redirect, one byte, TLS verification result `0`. No HEAD dependency, credential, mirror or URL change. The full publisher check below used normal GET, not a range or a status-only check.

An empty Git-index export contained all 154 intended source paths, including the NTFS publication implementation, graph templates and runtime discovery. No old build output or imported model files. SDK 10.0.404, locked whole-solution restore with fresh NuGet package directory and no HTTP cache, all eight Release projects built. Foundation 108/108, configuration/deployment 67/67, runtime manager 12/12, preview lifecycle/selection/transport 12/12, Whisper plugin 18/18: **217 passed**. With the import unset, `verify-inputs` authenticated the historical CMS and independently streamed all **46/46** publisher objects, **5,352,081,543 bytes**, checking lengths and SHA-256 without retaining weights. Windows-only discovery ran; optional accelerator WMI was unavailable. Tests used disposable fixture state on the same local Windows account, not a physical second PC. No real install, model initialization or inference occurred. The signed successor and process-local serving-device binding are still outstanding.

| Layer | Decision and authority |
|---|---|
| Artifacts | Detached CMS, independently trusted bootstrap/SPKI, signed URL/version/length/SHA-256 of every one of the 46 original targets. NTFS receipts, replay floor, enrollment and verified reads unchanged. |
| Provisioning | `ProvisioningAdmission.Inspect`: v1 interprets its signed policy as legacy PCI/driver pairs; v2 interprets a hash-pinned requirements document and admits the supported x64 Windows host independently of installed graphics hardware. Neither approves a service launch. |
| Runtime | The versioned draft binds OVMS 2026.5.0 and requires its OpenVINO Intel GPU backend. The diagnostic uses the exact archive from the accepted lock, not a separately installed OpenVINO wheel. `ov_get_openvino_version` reports its actual build. |
| Device discovery | Windows CPU/display/optional accelerator inventory; actual OpenVINO `ov_core_get_available_devices` and `ov_core_get_property` for full names, UUID/LUID, optimization capabilities and total GPU memory. Null means not reported, never zero or free memory. A GPU must expose usable capabilities and a unique nonzero UUID for a proposal. CPU and NPU are informational only. |
| Model binding | Same Qwen3.5 INT4 and Whisper FP16 revisions, signed graph templates. A unique GPU UUID resolves to its **current** plugin name. Multiple GPUs require explicit identity; missing/duplicate UUID refuses. For each model the probe proposes a graph digest from the signed template with only its device slot substituted. It does **not** write an installed graph, infer support from INT4/FP16 flags or persist an ordinal. |
| Initialized / executed / qualified | Require separate evidence **per model**: supervised OVMS initialization for the exact revision/graph/device and alias; authorized bounded workload plus actual execution device and child PID/adapter attribution; finally review of lifecycle, Hermes behavior and matrix. No JSON discovery report grants execution authority. |

[OpenVINO GPU documentation](https://docs.openvino.ai/2025/openvino-workflow/running-inference/inference-devices-and-modes/gpu-device.html) documents that `GPU` aliases `GPU.0` and ordering of other adapters is not predefined. Use backend initialization and reported properties, not GPU branding or inferred driver cutoffs. The [C API](https://github.com/openvinotoolkit/openvino/blob/master/src/bindings/c/include/openvino/c/ov_core.h) provides enumeration/property calls without loading a model. Enumeration is not a successful GenAI pipeline compilation or an inference result.

## Signed transition and budgets

* The active development release is still sequence 1, bootstrap `1915A85F2529671E098065D4F14FE408CEC528AD113B3704076B55C29D6874C2`, SPKI `745F9DF0175004FECF8219CBA28C1702DE113A69D266D6EE63304883FF3025BC`, scope `[1,1]`, expires **2026-12-18 02:06:57 UTC**. The historical author generated a disposable RSA key; the repository contains no authorized successor private key. Do not run that author to manufacture authority.
* `draft-policy` emits an **unsigned** sequence-2 proposal derived from the accepted v1 release. Its `Provisioning.Version=2` and signed digest slot would bind [capability-v2.json](../config/capability-v2.json); all 46 target claims are unchanged. No runtime accepts this draft. Release owners must approve exact bytes and validity, authorize a development signer and sequence window, issue detached CMS externally, and distribute the trusted bootstrap/pins for the **common release**. Qualify migration or clean install before promoting it; never erase the old floor. This is once per policy/release, not per machine. A newly discovered GPU under that same issued policy needs evidence, not a new binary or a new signer.
* Provisioning retains 24 GiB minimum disk and 10 GiB each available RAM/remaining commit, even in the candidate. A later budget reduction needs measured peak working set and commit during download, decompression, verification and repair, with a margin and separate authorization. Execution independently checks 10 GiB startup headroom, 2.5 GiB running reserve and one model at a time in `SequentialRuntime`; these are current conservative limits, **not measured per-model minima**. Maintain separate, revision-bound execution budgets when measurements exist.
* Existing exact-match path: [legacy comparison](../src/Foundation/Prerequisites.cs), [v1 policy data](../experiments/4B/gpu-development.json), [signed provisioning gate](../src/Foundation/ProvisioningCache.cs), [plan](../src/Preview/Program.cs), [install and launch](../src/Preview/Workflow.cs). The plan and install now share the versioned evaluator. v1 launch remains unchanged. v2 launch explicitly refuses until the deployed model/device binding is enrolled and revalidated. Legacy graphs and supervisor still expect `GPU`; do not pass a proposed digest to the old launcher.

## Panther Lake: diagnostic, not installation

**Signing request to the development release owner:** review [the exact unsigned payload](../config/release-v2.unsigned.json), SHA-256 `F9D4E21781AD0BA3444991C0D78105E458551152DF74285DF336C0B6A4E4FD14`. Scope: `hermes-ovms/development`, schema 2, sequence 2, provisioning version 2, same validity as sequence 1. The reproducible exporter changes only the sequence, provisioning version and policy digest. No signature requested for any individual PC. Supply externally authorized detached CMS over these exact bytes and an independently approved signer SPKI/window and bootstrap update; do not extend the sequence-1 signer. Verify both fresh admission and transition of the existing floor without resetting it. If this window expires, review new bytes and a new digest before issuance. Do not copy the candidate over the active lock.

After the reviewed commit is pushed, follow [clone, SDK and build steps](../README.md#a-clone-and-build). Verify `git rev-parse HEAD` against the commit supplied by the release owner. Run `Invoke-Preview verify-inputs` with `HERMES_OVMS_IMPORT` unset for full signed-release and publisher verification. `Invoke-Preview plan` is expected to **refuse B390 on sequence 1**. Stop there; only after trusted successor activation and a successful plan use [install, verify, repair and receipt comparison](../README.md#ce-install-verify-and-repair). Those commands do not start OVMS. The [live and removal sequence](../README.md#fk-separately-authorized-live-tests) requires separate approval. It is not a workaround for the capability launch gate.

The probe's current ordinal is local to the probe. The stock child is started by `ServiceDefinition.LaunchInfo` with a config path, not an OpenVINO core or a UUID. The launcher cannot currently verify the UUID-to-ordinal mapping in that child. Therefore even a matching diagnostic, unchanged driver and identical runtime do not authorize a capability launch. After adapter, driver or runtime changes, discard prior observations; missing or duplicate device identity and unknown/unsupported model combinations do not fall back. Do not infer INT4/FP16 model support from a plugin property.

From the reviewed checkout on the **second PC**, use unelevated PowerShell. No signing key, model weights, installer receipts, Hermes changes, OVMS service, prompt, or audio needed. The standalone probe loads native Intel DLLs and initializes device plugins, but does **not** compile a model, open a listener or execute inference. Use only a trusted checkout; this remains a same-user developer preview. For binary-parity testing transfer the complete Release output directory with the matching checkout and compare the apphost **and managed DLL hashes**, not just the executable name.

```powershell
dotnet restore src/Preview/Preview.csproj --locked-mode
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet build src/Preview/Preview.csproj -c Release --no-restore
if ($LASTEXITCODE) { throw 'Build failed' }
$out = (Resolve-Path src/Preview/bin/Release/net10.0-windows).Path
$setup = Join-Path $out 'HermesOvms.Preview.exe'
Get-ChildItem $out -File | Sort-Object Name | Get-FileHash | Select-Object Hash,Path
& $setup discover
if ($LASTEXITCODE) { throw 'Windows inventory failed' }
$work = New-Item -ItemType Directory -Path (Join-Path $env:LOCALAPPDATA ('HermesProbe-' + [guid]::NewGuid()))
$probe = (New-Item -ItemType Directory -Path (Join-Path $work.FullName 'libraries')).FullName
$archive = Join-Path $work.FullName 'ovms.zip'
$lockPath = 'experiments/4B/release.json'
if ((Get-FileHash $lockPath).Hash -ne '1915A85F2529671E098065D4F14FE408CEC528AD113B3704076B55C29D6874C2') { throw 'Unexpected v1 bootstrap' }
$release = Get-Content $lockPath -Raw | ConvertFrom-Json
$runtime = @($release.Targets | Where-Object Id -eq $release.Provisioning.RuntimeId)
if ($runtime.Count -ne 1 -or $runtime[0].Policy.Kind -ne 'ovms') { throw 'Missing unique runtime claim' }
$url = $runtime[0].Policy.Source
curl.exe --disable --fail --location --proto '=https' --proto-redir '=https' --max-redirs 6 --output $archive $url
if ($LASTEXITCODE) { throw 'Publisher download failed' }
& $setup discover-runtime --developer-preview $archive $probe
```

The probe checks the ZIP against the signed artifact, extracts a fixed DLL set into the empty private NTFS directory and compares and holds each member before loading. No `ovms.exe` is extracted. It retains the diagnostic directory for repeat testing. On multiple GPUs rerun `& $setup discover-runtime --developer-preview $archive $probe (Read-Host 'Unique DEVICE_UUID from the report')`. Do not substitute PCI IDs or trust indices from a previous process. An inaccessible driver/plugin, missing dependencies/UUID, unsupported archive, expired lock, or conflicting directories stop the test. A nonzero exit is **not a pass**. Preserve stdout, stderr, status, build and actual driver for comparison. No inference launch is authorized by these commands.

| Platform | Detected | Runtime supported | Models initialized | Functional requests | Release-qualified |
|---|---|---|---|---|---|
| LNL Arc 140V | Observed on historical PC | GPU backend previously observed | Historical trials, not this new path | Historical bounded LLM/Whisper experiments only | No |
| PTL Arc B390 | Operator reports `DEV_B080`, driver `32.0.101.8860`; collect actual inventory | Unknown until probe runs there | Not tested | Not tested | No |
| NVL / other generations | Not observed here | Unknown | Not tested | Not tested | No |

**What still blocks full v2 use:** issuance of a trusted common release, enrollment of a fresh graph/device binding with per-launch UUID remapping, supervised initialization and verified per-model execution on the intended PC. The probe has no access to the remote PTL hardware from this checkout. Existing stock-Hermes detection, isolated provider/plugin, verify/repair/rollback remain; automatic MSIX installation, general in-place upgrade, stock-chat peer protection, new-build authenticated Whisper worker enrollment and production protected-path/loader approval are not delivered by this change. Do not claim a new hardware generation or model pipeline is qualified until it passes the actual tests.