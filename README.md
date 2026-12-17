# Hermes + Intel OVMS

Guided Windows **developer preview**, not a production or generally qualified GPU integration.

```mermaid
flowchart TD
    S["Setup"] --> H["Install or reuse pinned Hermes Desktop"]
    H --> P["Provision OVMS and pinned models"]
    P --> B["Bundled preview supervisor"]
    B --> W["Hermes enrolled worker and plugins"]
    W --> Q["GPU Qwen chat via native LLM plugin"]
    W --> V["GPU Whisper via enrolled STT plugin"]
```

Whisper uses the supervisor's process-bound endpoint checks. The native Qwen plugin holds its own child process, checks its generation and connected socket ownership, and requires both configured model aliases before reuse. It does not activate the experimental enrolled LLM transport.

## Install

Requires Windows 11 x64 (build 22621 or later), an Intel GPU with a compatible driver, internet access and about 39 GiB of free disk space. Installation and launch need at least 10 GiB of available RAM **and** Windows commit. The 27B model may need substantially more. Setup's demo mode still checks the real Windows host, Intel display adapter and nonzero driver version; a mismatch with the exact signed GPU/driver allowlist is explicitly **unqualified preview**, not a hardware pass. Neither this minimum inventory check nor readiness proves supported OpenVINO hardware, chat or transcription.

### Candidate status: source only

The installer candidate ZIP is **unpublished and held pending authorized signing renewal**. There is no candidate binary download to use yet. The source fixes passed independent regression review, but target-laptop acceptance is still required; this is not a promoted release.

For development-only testing, follow **Build from source** below and run `HermesOvms.Setup.exe` from the complete local publish folder. **Rebuilding does not renew the signed lock or extend its expiry.** Existing release assets remain unchanged.

Click **Run setup** to begin checks. Setup asks separately before installing Hermes if needed, installing/repairing payloads, and starting sequential OVMS readiness checks. **No** declines that action and stops subsequent steps; run setup again to retry. Hermes support is limited to the pinned 0.22.0 and 1.0.0 packages, not every package with those version labels.

The candidate and older installer branches use the **same** per-user install root and isolated Hermes profile; extracting another ZIP is not side-by-side isolation. Close old sessions before testing. Existing releases and shared branches remain unchanged. The 8 December `preview-hermes-offline-test-2` ZIP lacks these fixes.

### Install when model downloads are blocked

Before lock expiry, on a PC where this preview is already fully installed, use the development publish folder built below and double-click **Prepare offline inputs.cmd**. Allow about 23 GB of extra free space. This copies only pinned, hash-verified OVMS and model files; it includes Whisper INT4 if installed. Wait for **Verified offline inputs ready**. For an explicitly approved development test, transfer the complete publish folder, including `offline-inputs`, to a local fixed drive on the target PC using NTFS or exFAT media (one file exceeds FAT32's limit). Double-click **HermesOvms.Setup.exe** there. A previously interrupted setup can reuse verified files. This does not authorize publishing the held candidate ZIP.

Source publishes and any future authorized installer ZIP contain no model weights. Only transfer inputs where the publisher licenses and your organization permit it. The target still needs a supported Windows Hermes Desktop installation or access to install it, the supported GPU/driver, and setup disk/memory headroom in addition to the transferred folder. This is not a general offline installer for Hermes Desktop.

### Build from source

Install Git and the [.NET 10.0.404 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), then run:

```powershell
git clone --branch candidate/hermes-installer-isv-fixes https://github.com/morteza89/hermes-ovms.git
cd hermes-ovms
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet publish .\src\Setup\HermesOvms.Setup.csproj -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -p:PublishBundledPreviewOnBuild=false -o .\dist\HermesOvms-IsvCandidate
.\dist\HermesOvms-IsvCandidate\HermesOvms.Setup.exe
```

Follow setup. It installs or reuses Hermes, then downloads OVMS, Qwen 3.5 4B, Qwen 3.8 27B and Whisper Turbo (about 21.3 GB total). Select **Install Whisper INT4** for the optional second speech model.

## Use

### Start Whisper after installation

1. Wait until Setup finishes successfully. Start with **Whisper Turbo**: it is included in the standard install. **Whisper INT4** is optional; select **Install Whisper INT4** and wait for it to finish before choosing that model.
2. **Easiest launch:** in Setup, select the Whisper model and click **Launch Hermes**. Then skip to **Test your microphone** below. Use only one launch method at a time.
3. **PowerShell alternative:** open the development publish folder containing `HermesOvms.Setup.exe` in File Explorer. Type `powershell` in the address bar and press Enter. In that window, run **both lines** below as a normal user. They start local Qwen 4B chat with Whisper Turbo.

```powershell
$env:HERMES_OVMS_DEMO = '1'
& ".\preview-bundle\HermesOvms.Preview.exe" chat-whisper --developer-preview --approve-launch whisper-large-v3-turbo-fp16-ov --provider intel-ovms-local --model qwen3.5-4b-int4-ov
```

For installed Whisper INT4, replace only `whisper-large-v3-turbo-fp16-ov` with `whisper-large-v3-int4-ov`. Do not substitute `hermes chat` for `chat-whisper`: it does not start the supervised Whisper service.

### Test your microphone

1. In the launch window, wait for `Whisper whisper-large-v3-turbo-fp16-ov ready; Hermes worker enrolled.` (INT4 shows its own model name.) This means the service started; it does not yet test the microphone.
2. At the **Hermes prompt**, not the PowerShell `PS>` prompt, type `/voice on` and press Enter.
3. Press **Ctrl+B**, say "Testing local voice input", then press **Ctrl+B** again. **Pass:** the words you spoke appear as text in Hermes. If recording starts but you get no speech, check the selected input under Windows **Settings > System > Sound > Input** and desktop app microphone access under **Privacy & security > Microphone**.

### If launch stops

Source builds with stale-enrollment recovery automatically back up an enrollment record left by an interrupted session once its manager and worker are confirmed inactive. This applies to both **Launch Hermes** in Setup and the PowerShell launch command; it does not reinstall models or stop other sessions. The existing `preview-hermes-offline-test-2` release ZIP does not include this fix.

| Message | What to do |
| --- | --- |
| PowerShell cannot find the executable | Open PowerShell from the folder containing `HermesOvms.Setup.exe`, not from inside the ZIP or the `preview-bundle` subfolder. |
| `GPU/driver failed admission` | Check the actual Windows host, Intel display adapter and installed driver in `plan`. The demo switch only relaxes the exact allowlist; it cannot replace missing hardware or certify compatibility. |
| `COMException Unspecified error` at `WindowsInventory.Read` during repair | Update this candidate branch and rebuild. The hardware recheck now uses explicit WMI property access after asynchronous work; retrying the older build does not fix this error. |
| `OVMS LLM runtime is unavailable` | Close your earlier native chat/readiness session and retry. An occupied port is never adopted or stopped by this plugin. Report persistent failures; do not kill an unidentified listener. |
| `Insufficient model startup headroom` | Close memory-heavy apps and retry. Startup needs at least 10 GiB of available RAM **and** 10 GiB of available Windows commit. Reinstalling the models will not free this memory. |
| `An existing Hermes worker enrollment is still active` | Close the previous Hermes session, then retry. Do not delete its enrollment record while it is running. |
| `Cannot acquire the worker enrollment startup lock` | Another launch may be starting. Wait and retry using only one launch method. If it persists, check write access to the isolated Hermes profile. |
| `Cannot safely inspect the existing worker enrollment` / `Cannot verify the existing Hermes processes` | The record is preserved because automatic recovery cannot establish that it is safe. Check file/process access and report the full error; do not delete the record blindly. |

In Hermes, use `/model` to switch between the two Qwen models under **Intel OVMS local**, or select a configured hosted provider. Hosted providers need their own supported authentication in this isolated Hermes profile; GitHub sign-in alone does not guarantee access. They may send prompts to their servers. To change Whisper models, exit Hermes and relaunch with the other Whisper selection.

This candidate's unchanged signed development lock expires on **18 December 2026 at 02:06:57.6290526 UTC** (17 December at 18:06:57 Pacific). After expiry, Setup validation, install/repair, verification and new supervised launches are blocked. Receipt-matched rollback/uninstall remains allowed; expiry does not forcibly stop an already running chat. Do not change the clock or bypass validation. Renewal requires publisher-authorized signed bytes and an independently approved successor pin/bootstrap update; the repository's unsigned successor draft has the same expiry and is not a renewal. See the [release-owner workflow](docs/capability-admission.md#signed-transition-and-budgets).

The 27B snapshot is pinned separately from that lock. Local OVMS endpoints are unauthenticated. See the [preview documentation](src/Preview/README.md) for limitations.