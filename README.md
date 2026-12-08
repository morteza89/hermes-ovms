# Hermes + Intel OVMS

## Install

On Windows x64, install Git and the [.NET 10.0.404 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). An Intel GPU, internet access and about 24 GiB of free disk space are required.

```powershell
git clone --branch whisper-enabled https://github.com/morteza89/hermes-ovms.git
cd hermes-ovms
dotnet publish src/Setup/HermesOvms.Setup.csproj -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o .\dist\HermesOvms
.\dist\HermesOvms\HermesOvms.Setup.exe
```

Follow setup. It installs or reuses Hermes, then downloads OVMS, Qwen 3.5 4B and Whisper Turbo. Select **Install Whisper INT4** for the optional second speech model.

## Use

1. Open setup, select a Whisper model, and click **Launch Hermes**.
2. In Hermes, type `/model` to switch between **Intel OVMS local** and any configured hosted provider. Only the 4B language model is installed by default; other local models require separate setup. Hosted providers may require credentials and send prompts to their servers.
3. Type `/voice on` to use Whisper. Press **Ctrl+B** to start or stop recording. To change Whisper models, exit Hermes, select the other model in setup, and launch again.

This is a developer preview, not a production release. The development lock expires on 18 December 2026; local OVMS endpoints are unauthenticated. See the [preview documentation](src/Preview/README.md) for limitations.