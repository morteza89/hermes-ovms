# Hermes + Intel OVMS developer preview

**Milestone 4B OPEN.** Start with the [second-PC build and operator runbook](../../README.md). This opt-in x64 Windows console apphost is framework-dependent (.NET 10); it is not a signed standalone installer. Installation downloads signed, pinned publisher inputs or reads an explicit authorized import. No elevation, service registration, driver changes, automatic launch or edits to the main Hermes home. Build output carries its pinned inputs beside the apphost and can run from any working directory.

A self-contained `win-x64` publish can include the .NET runtime, but still requires the accompanying asset directories and remains a command-line developer preview, not a double-click installer. It does not install Hermes or enable authenticated end-to-end inference.

```powershell
dotnet restore src/Preview/Preview.csproj --locked-mode
dotnet build src/Preview/Preview.csproj -c Release --no-restore
$setup = (Get-Item -LiteralPath '.\src\Preview\bin\Release\net10.0-windows\HermesOvms.Preview.exe' -ErrorAction Stop).FullName
& $setup plan
& $setup verify-inputs
```

`plan` uses the pinned official Hermes MSIX CLI with a new temporary home. It reports actual adapter, driver, versions, destination, input sizes and admission floors; blocked admission exits nonzero. `verify-inputs` checks detached CMS, validity, the pinned release digest, all artifact lengths and hashes, graphs and plugin pins. With no import it streams the full 5.35 GB without saving it. It does not install. Signed release sequence 1 expires **2026-12-18 02:06:57 UTC**. Do not change the clock or skip checks. Installation and execution require a current release. Fixture-tested removal after expiry requires the original signed release, matching existing acceptance floor and owned receipts; physical recovery is not qualified.

## Install and maintain

Sequence 1's signed provisioning profile has no inference-only qualifier for its RAM or commit minima. `ProvisioningCache.PrepareAsync` checks both before reconciling any artifact. Streaming verification alone is possible below these floors (`verify-inputs`); it is not an installation. A smaller installation budget needs a separately reviewed and signed phase-specific release, not a CLI override. `INSTALL READY` describes plan-time prerequisites only. Inference readiness is never inferred from installation. After install or repair, `& $setup verify-installed --developer-preview` checks the enrolled publisher ledger and isolated registration, selections and plugin without starting Hermes or OVMS.

1. Require a supported GPU/driver, stock Hermes 0.22.0, at least 24 GiB free disk, 10 GiB available RAM and 10 GiB remaining commit. Close unneeded workloads yourself if resources are low; don't alter system settings. No model files need to be moved by hand.
2. `& $setup install --developer-preview` creates a private per-user root at `%LOCALAPPDATA%\HermesOvms-DeveloperPreview-2026.5.0-v1`. It obtains an exclusive operation lock, records the NTFS root/home identities, creates a **new** isolated `hermes-home`, detects Hermes there, reconciles and verifies all 46 signed targets, then installs/reuses `ovms-deployment-v1`. The versioned root contains cache, receipt and active tree. No cache payload is executed. Unknown roots are refused.
3. Only in that new home: register `intel-ovms-local`, enable the verified `intel-ovms-stt` plugin, select the local main model and STT provider. No copying main profile, keys, or enrollment. `INSTALLED` means files and isolated profile configured; it does not mean GPU readiness or working transcription. Do not use the isolated selections as a general network sandbox.
4. `& $setup repair --developer-preview` resumes normal cache transactions, verifies the enrolled tree/identity and reapplies the owned settings. Retry `install` is also supported. Unrecognized or edited files are not force-replaced. An interrupted enrollment, publication, receipt write or withdrawal may require manual receipt review. Don't delete a pending state file to force success. If interruption precedes the complete cache receipt, rerun install/repair to finish reconciliation before removal; partial artifacts may otherwise remain.
5. After stopping the manager, `& $setup rollback --developer-preview` or `& $setup uninstall --developer-preview` restores/removes owned profile entries and removes only matching enrolled tree and cache objects. This one-version preview rolls back to **no integration**, not a previous binary generation. The private root, release floor, control records and unrelated user profile data are retained. No recursive uninstall. Conflicts stop the operation. Exit codes: `0` completed command, `1` failure, `2` invalid arguments/missing opt-in.

Models: publisher `OpenVINO/Qwen3.5-4B-int4-ov@f2377291372c62c0114ee20a094261fa3b193b0b` and `OpenVINO/whisper-large-v3-turbo-fp16-ov@0250c28d68c7c10d6b5cb39707e876c0c66ab6f8`. Publisher Qwen EOS/output reliability limitations remain. The experimental EOS overlay is not installed or selected.

## Proposed launch for separate approval

No launch as part of setup, repair or validation. After install, review its receipt and destination. Use **one** foreground service at a time; the lock prevents another preview operation and the manager enforces a ten-minute lifetime, resource admission and cancellation. The signed release is reaccepted and the exact enrolled publisher tree held and verified before launch. The fixed loopback ports must be free. Console close/crash and whole-process-tree containment are not qualified; use Ctrl+C, observe shutdown and verify the PID has exited. Restart explicitly with the same command.

| Operator command (not executed) | Fixed child operation |
|---|---|
| `& $setup run-llm --developer-preview --approve-launch` | Under the versioned root, run `ovms-deployment-v1\ovms\ovms.exe --config_path <absolute tree>\llm.json --rest_bind_address 127.0.0.1 --rest_port 18082 --grpc_bind_address 127.0.0.1 --port 18083`. |
| `& $setup run-whisper --developer-preview --approve-launch` | Same image, `<absolute tree>\whisper.json`, REST `18084`, gRPC `18085`, both loopback. No worker enrollment or WAV submission. |

CWD is the executable's directory; the child gets only Windows-derived SystemRoot/WINDIR/System32 PATH. `READY` requires the manager's actual connected HTTP probe to match its held child in the OS TCP table and `/v1/models` to advertise the expected alias. Record the emitted PID, UTC creation time, actual image, generation, alias, model path, runtime version and startup latency. These are **not** evidence of GPU utilization or authentication of an independent stock chat client's socket. Startup timeout 120 s; probe timeout 4 s; no automatic retry after failure. The LNL driver policy result is compatibility evidence, not actual GPU execution.

## Physical acceptance sequence

| Gate | Action and acceptance evidence | Current result |
|---|---|---|
| A | Install, retain ledger hash; retry/repair must reuse matching IDs. | Physical LNL run: 46/46 publisher install and repair passed under unchanged signed floors. Same tree receipt, cache operation IDs and ledger `13DAEE2BDE26DE9D31A44EB788BD1491D1688D704E63BBCD055562FFE971A899`; `verify-installed` passed before rollback. No active tree now. |
| B/C | Separately approve LLM readiness command above; record child identity/alias, GPU device/driver, and PID-linked GPU activity during subsequent inference. | Not run. |
| D/E | Use only the new isolated home and opt-in stock CLI. Adapt the [bounded stock tool trial](../../experiments/3B.2/README.md) to this supervised endpoint before submitting the inert chat and single `get_fixture_value` lookup. Require loopback-only outbound guard, exact allowed tool/arguments and marker, and fail closed on outage; no general-purpose toolset, proxy or cloud fallback. The old trial cannot be used unmodified as evidence for this tree. | Historical success only; preview acceptance adapter and live trial outstanding. |
| F/G | Stop LLM; separately approve Whisper readiness. Use the existing [process-enrolled trial](../../experiments/2C.2/README.md) as the contract: pin/review the **new** dev manager build and worker, bind generation and connected socket, then use only the original known WAV. Require expected transcript and refusal before audio on foreign listener or revoked manager. | Readiness command implemented; authenticated worker bootstrap for this host is missing. Do not transplant historical pins, manufacture enrollment from the live listener or send audio via an unguarded endpoint. |
| H | Ctrl+C, verify exit and endpoint disappearance, repeat same readiness command, require fresh process and generation. | Not live-tested. |
| I/J | Compare main and historical isolated YAML digests to the [preservation baseline](../../experiments/4B.2/README.md); exercise repair and receipted removal. | Real rollback passed: tree absent, cache/enrollment/tree receipts cleared, owned plugin and integration receipt absent. Both YAML hashes still match after the subsequent reinstall failure. |
| Reinstall | Repeat rollback/reinstall and recover interrupted publication without relaxing ownership. | Disposable real NTFS: PASS, three signed-cache cycles, interrupted rollback, seven isolated preview checks. Physical old-build retry: BLOCKED, both incident objects preserved. Physical fixed-build retry: NOT RUN, requires independent disposition and approval. See [incident evidence and next commands](journal-reinstall.md). |

No implied production grant. This same-user, mutable preview trusts the designated operator and their processes. Held verified files do not prevent insertion of new DLLs into a writable directory. Production path admission, native loader enforcement, protected generation/epoch binding, independent manager bootstrap, chat listener protection, lifecycle recovery, non-LNL hardware and model-output reliability remain release blockers. See the [4B.4 decision](../../experiments/4B.4/README.md).