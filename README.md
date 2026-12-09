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

After setup passes, open the extracted folder containing `HermesOvms.Setup.exe` in File Explorer. Type `powershell` in the address bar and press Enter. Run these two lines in that window to launch local Qwen 4B chat with the included Whisper Turbo model:

```powershell
$env:HERMES_OVMS_DEMO = '1'
& ".\preview-bundle\HermesOvms.Preview.exe" chat-whisper --developer-preview --approve-launch whisper-large-v3-turbo-fp16-ov --provider intel-ovms-local --model qwen3.5-4b-int4-ov
```

The first line selects the same developer-demo mode as Setup for this PowerShell session. It does not certify the GPU. For optional Whisper INT4, select **Install Whisper INT4** in Setup and replace `whisper-large-v3-turbo-fp16-ov` in the command with `whisper-large-v3-int4-ov`. Wait for the Hermes prompt, type `/voice on`, press **Ctrl+B**, speak a short sentence, and press **Ctrl+B** again. Seeing the transcript verifies the voice path. A direct `hermes chat` does not start the Whisper session.

Alternatively, launch through Setup:

1. Open setup, select a Whisper model, and click **Launch Hermes**.
2. In Hermes, type `/model` to switch between the two Qwen models under **Intel OVMS local**, or select a configured hosted provider. Other local models require separate setup. Hosted providers may require credentials and send prompts to their servers.
3. Type `/voice on` to use Whisper. Press **Ctrl+B** to start or stop recording. To change Whisper models, exit Hermes, select the other model in setup, and launch again.

This is a developer preview, not a production release. The 27B snapshot is pinned separately from the signed development lock, which expires on 18 December 2026. Local OVMS endpoints are unauthenticated. See the [preview documentation](src/Preview/README.md) for limitations.