# Hermes + Intel OVMS

## Install

Windows x64, an Intel GPU, internet access and about 39 GiB of free disk space are required. The 27B model needs substantial available memory and is not qualified on every GPU.

### Download the installer

1. Download [HermesOvms-Windows-x64.zip](https://github.com/morteza89/hermes-ovms/releases/download/preview-hermes-offline-test-2/HermesOvms-Windows-x64.zip), the one-click developer installer built from this test branch. Use the installer asset, not GitHub's source ZIP.
2. Extract the entire ZIP, then double-click `HermesOvms.Setup.exe` in the extracted folder. Keep the other files alongside it.

Git and .NET are not needed for this option.

### Install when model downloads are blocked

On a PC where this preview is already fully installed, extract the new installer and double-click **Prepare offline inputs.cmd**. Allow about 23 GB of extra free space. This copies only pinned, hash-verified OVMS and model files; it includes Whisper INT4 if installed. Wait for **Verified offline inputs ready**. Transfer the whole extracted installer folder, including `offline-inputs`, to a local fixed drive on the target PC using NTFS or exFAT media (one file exceeds FAT32's limit). Double-click **HermesOvms.Setup.exe** there. No folder selection or model network connection is needed. A previously interrupted setup can reuse verified files.

The public ZIP contains no model weights. Only transfer inputs where the publisher licenses and your organization permit it. The target still needs a supported Windows Hermes Desktop installation or access to install it, the supported GPU/driver, and setup disk/memory headroom in addition to the transferred folder. This is not a general offline installer for Hermes Desktop.

### Build from source

Install Git and the [.NET 10.0.404 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), then run:

```powershell
git clone --branch test/hermes-1-whisper-installer https://github.com/morteza89/hermes-ovms.git
cd hermes-ovms
dotnet publish src/Setup/HermesOvms.Setup.csproj -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o .\dist\HermesOvms
.\dist\HermesOvms\HermesOvms.Setup.exe
```

Follow setup. It installs or reuses Hermes, then downloads OVMS, Qwen 3.5 4B, Qwen 3.8 27B and Whisper Turbo (about 21.3 GB total). Select **Install Whisper INT4** for the optional second speech model.

## Use

### Start Whisper after installation

1. Wait until Setup finishes successfully. Start with **Whisper Turbo**: it is included in the standard install. **Whisper INT4** is optional; select **Install Whisper INT4** and wait for it to finish before choosing that model.
2. **Easiest launch:** in Setup, select the Whisper model and click **Launch Hermes**. Then skip to **Test your microphone** below. Use only one launch method at a time.
3. **PowerShell alternative:** open the extracted folder containing `HermesOvms.Setup.exe` in File Explorer. Type `powershell` in the address bar and press Enter. In that window, run **both lines** below as a normal user. They start local Qwen 4B chat with Whisper Turbo regardless of where you extracted the ZIP.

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
| `GPU/driver no longer matches legacy policy` | Run both PowerShell lines in the **same window**, or use **Launch Hermes** in Setup. The first line selects Setup's developer-demo mode for that session; it does not certify the GPU. |
| `Insufficient model startup headroom` | Close memory-heavy apps and retry. Startup needs at least 10 GiB of available RAM **and** 10 GiB of available Windows commit. Reinstalling the models will not free this memory. |
| `An existing Hermes worker enrollment is still active` | Close the previous Hermes session, then retry. Do not delete its enrollment record while it is running. |
| `Cannot acquire the worker enrollment startup lock` | Another launch may be starting. Wait and retry using only one launch method. If it persists, check write access to the isolated Hermes profile. |
| `Cannot safely inspect the existing worker enrollment` / `Cannot verify the existing Hermes processes` | The record is preserved because automatic recovery cannot establish that it is safe. Check file/process access and report the full error; do not delete the record blindly. |

In Hermes, use `/model` to switch between the two Qwen models under **Intel OVMS local**, or select a configured hosted provider. Hosted providers may require credentials and send prompts to their servers. To change Whisper models, exit Hermes and relaunch with the other Whisper selection.

This is a developer preview, not a production release. The 27B snapshot is pinned separately from the signed development lock, which expires on 18 December 2026. Local OVMS endpoints are unauthenticated. See the [preview documentation](src/Preview/README.md) for limitations.