# Hermes with native Intel providers (unofficial Windows CLI)

Extract the distribution ZIP to a local folder, then double-click `Install Hermes.cmd`. Start the normal Hermes CLI with `%LOCALAPPDATA%\Hermes-Intel-Unofficial\Launch Hermes.cmd`. The launcher accepts normal Hermes CLI arguments. This is a separate unsigned source distribution, not Nous Desktop or an OVMS setup executable. Windows x64, Windows PowerShell 5.1, tar.exe, network access for uncached upstream dependencies and provisioner assets, and suitable Intel hardware are required. No administrator access or PATH change is intended.

Run the next package's installer to upgrade. Each source ZIP gets a versioned tree; the launcher switches only after provisioning succeeds. The private home, tool cache and credentials survive reinstalls. No official profile is imported. Close Hermes before upgrading. Existing homes are never reseeded: use Hermes configuration commands to enable the Intel provider there. Do not use `hermes update` to upgrade this fork. To remove this distribution, back up the private home and remove the unofficial installation directory.

Build from the integration repository in Windows PowerShell:

```powershell
git clone --depth 1 --branch rc.3-v0.22.0 https://github.com/NousResearch/hermes-agent.git dist/hermes-native-src
git -C dist/hermes-native-src rev-parse HEAD
powershell.exe -NoProfile -ExecutionPolicy Bypass -File native-hermes\packaging\build.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File native-hermes\packaging\test.ps1
```

The checkout must be `e06df9c2eae6901f4c88f464e0ae6e753c0428b8`. Build uses `git archive` of the commit (including upstream LICENSE), applies `native-hermes/overlay`, and writes `dist/Hermes-Intel-Unofficial-e06df9c.zip`. No fetching, checkout edits, MSIX signing or official package changes. `-AllowIncomplete` is only for staging while collaborators are landing inputs; a ZIP marked INCOMPLETE is not a distributable installation. Neither runtime binaries nor models are bundled.

## Provider contract

For upstream review, the `native-hermes/overlay` directory mirrors paths in the Hermes source tree. The LLM plugin lives under `plugins/model-providers/`, the transcription plugin under `plugins/voice/`, and model provisioning under `scripts/intel-ovms/`. The private Windows distribution uses `scripts/install-native-windows.ps1` to install dependencies and provision the models before activating the release. Integrating this into the official Desktop build and signing it would be a separate upstream release decision.

The first install retrieves about 21.3 GB of OVMS and model assets in addition to Hermes dependencies. Allow space for the extracted runtime, model files and Python tools. In chat, use `/model` for local or configured hosted providers and `/voice on` for local Whisper Turbo transcription. Hosted accounts need their own login in this profile. Local inference needs a compatible Intel GPU; installing 27B does not guarantee sufficient memory to run it. This package does not include the optional Whisper INT4 variant from the separate preview.

Bundled model-provider discovery reads `plugins/model-providers/intel-ovms-local/`. A newly created private home gets `model.provider: intel-ovms-local` and `model.default: qwen3.5-4b-int4-ov`. No API key, fixed port or generic `plugins.enabled` setting is required. In an existing private profile select **Intel OVMS local** in `hermes model` or `/model`. Provisioning uses the provider's expected `%LOCALAPPDATA%\HermesIntelOvms` store, separate from the Hermes installation; reinstall verifies existing assets. To prepopulate from local artifacts, use the bundled provisioner's `-SourceRoot` and `-Offline` options before installation. Package deletion does not delete these model files.

The test extracts the real package, compares overlay contents and checks the upstream installer manifest. Disposable fixtures replace PM and provisioning for the install, reinstall, launch and failure checks; these tests do not qualify hardware inference or a full dependency install.

For a real CLI installation test, run `native-hermes\packaging\test-live.ps1 -Package <distribution.zip>` from PowerShell. Add `-SourceRoot @('D:\mirror', 'D:\model-parent')` to copy and verify native assets offline before installing; Python and tool dependencies still use the packaged upstream installer and its locks. Without a mirror the native provisioner downloads its assets. Allow at least 24 GiB for native assets plus space for the source, dependencies and temporary downloads. Use `-Keep` to retain the disposable directory and per-stage logs. The test starts children with private profile and AppData paths and a Windows-only PATH, then runs `Launch Hermes.cmd --version` and `config path`. It does not test inference. Neither Git nor an existing Hermes or Python installation is required on the end-user PATH. For qualification builds, `build.ps1 -OutputDirectory <temporary-directory>` leaves the final ZIP untouched.