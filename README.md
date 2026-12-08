# Hermes + Intel OVMS

## Install

On Windows x64, install Git and the [.NET 10.0.404 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). An Intel GPU, internet access and about 39 GiB of free disk space are required. The 27B model needs substantial available memory.

```powershell
git clone --branch whisper-enabled https://github.com/morteza89/hermes-ovms.git
cd hermes-ovms
dotnet publish src/Setup/HermesOvms.Setup.csproj -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o .\dist\HermesOvms
.\dist\HermesOvms\HermesOvms.Setup.exe
```

Follow setup. It installs or reuses Hermes, then downloads OVMS, Qwen 3.5 4B, Qwen 3.8 27B and Whisper Turbo (about 21.3 GB total). Select **Install Whisper INT4** for the optional second speech model.

## Use

1. Open setup, select a Whisper model, and click **Launch Hermes**.
2. In Hermes, type `/model` to switch between the two Qwen models under **Intel OVMS local**, or select a configured hosted provider. Other local models require separate setup. Hosted providers may require credentials and send prompts to their servers.
3. Type `/voice on` to use Whisper. Press **Ctrl+B** to start or stop recording. To change Whisper models, exit Hermes, select the other model in setup, and launch again.

This is a developer preview, not a production release. The 27B snapshot is pinned separately from the signed development lock, which expires on 18 December 2026. Local OVMS endpoints are unauthenticated. See the [preview documentation](src/Preview/README.md) for limitations.