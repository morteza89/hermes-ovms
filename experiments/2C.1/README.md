# 2C.1: Shipped Hermes recorded-file routing

2026-12-03. **PASS for registration, selection, restart and default-deny recorded-file dispatch.** The installed dispatcher called the unmodified provider's `is_available()`. Its false result deliberately prevented a call to `transcribe()`. No successful transcript from Hermes is claimed. [2B](../2B/README.md) independently measured real GPU transcription. Only LNL has been measured; PTL and NVL are untested. No production platform logic changed.

## Installed distribution

Before install: current-user Hermes packages, visible commands and processes: zero. No home override, conventional Local/Roaming Hermes directories or `~/.hermes`. Microsoft Desktop App Installer `1.29.380.0`, Store signature, healthy. Opened the validated [official stable descriptor](https://hermes-assets.nousresearch.com/releases/win32/stable/stable.appinstaller) with its normal Windows file association and user consent; no direct deployment API, bootstrap script, elevation, update override or replacement installation.

Windows reported `NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj`, status `Ok`, signature kind `Developer`, publisher `CN=Nous Research Inc., O=Nous Research Inc., L=Austin, S=Texas, C=US`. This is the App Installer package, not the distinct Store Hermes identity. `GetAppInstallerInfo().Uri` returned the exact stable descriptor above; update check on launch every 12 hours. The [previous full SignTool verification](../0.5A/README.md) applies to the reviewed bundle digest `45faa4e1846096f8d68a3f76e2fc70f505c9df596d86c1190811a2e64bb148e4`; we rechecked the descriptor and installed identity, not a second independent download/signature of all 4.33 GB.

The stable descriptor targets **`rc.3-v0.22.0`**. The installed CI stamp says **`v0.22.0`**, commit `e06df9c2eae6901f4c88f464e0ae6e753c0428b8`, `dirty: false`, `desktop-app`, `app-installer`. The public CLI printed `Hermes Agent v0.22.0 · stable`, `Install method: unknown`, `Python: 3.14.7`, `OpenAI SDK: 2.24.0`. Windows registration, not CLI install-method detection, establishes this channel. Latest GitHub source release was `v0.23.6`; the channel is serving a different build, not a failed source update. Upstream channel intent is not established.

## Reproduce in a fresh isolated home

Run from repo root in a fresh PowerShell process. Confirm the current-user package identity/version first; do not reuse an unrelated home. `--version` and `config path` are separate CLI processes. A version change requires requalification. Do not start Desktop, chat or gateway for this test.

```powershell
$pkg = Get-AppxPackage NousResearch.HermesBundled
if ($pkg.PackageFullName -ne 'NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj') { throw 'Unexpected package' }
$cli = Join-Path $pkg.InstallLocation 'app/resources/agent-payload/bin/hermes.exe'
$homePath = [IO.Path]::GetFullPath("$PWD/experiments/2C.1/obj/repeat-home")
if ((Test-Path $homePath) -or $env:HERMES_HOME -or $env:HERMES_PROFILE) { throw 'Fresh unselected home required' }
$env:HERMES_HOME = [IO.Directory]::CreateDirectory($homePath).FullName
& $cli --version
if ((& $cli config path | Out-String).Trim() -ne (Join-Path $homePath 'config.yaml')) { throw 'Isolation not confirmed' }
$dst = [IO.Directory]::CreateDirectory("$homePath/plugins/intel-ovms-stt").FullName
'plugin.yaml','__init__.py','provider.py','audio.py' | ForEach-Object { Copy-Item "plugins/intel-ovms-stt/$_" $dst }
& $cli plugins enable intel-ovms-stt
& $cli config set stt.provider intel-ovms-stt
& $cli plugins list | Select-String intel-ovms-stt
& $cli config get stt.provider
& $cli plugins doctor intel-ovms-stt --ci
Copy-Item -Recurse experiments/2C.1/ovms-route-check "$homePath/plugins/ovms-route-check"
& $cli plugins enable ovms-route-check
$wav = (Resolve-Path experiments/2B/obj/v2026.5.0/media/known.wav).Path
1..2 | ForEach-Object { & $cli ovms-route-check --expected-home $homePath --fixture $wav; if ($LASTEXITCODE) { throw 'Routing check failed' } }
Remove-Item Env:HERMES_HOME
```

The shipped native plugin discovery directory is `get_hermes_home()/plugins`; no remote catalog install or dependencies needed. The CLI warns `stt.provider` is not a recognized config key, but saves it without `--force`. Actual runtime selection, not just YAML readback, passed. The older `tools.transcription_tools.transcribe_audio` entry point replaces the path used at the [development pin](../../plugins/intel-ovms-stt/README.md); the shipped ABC, registry and `register_transcription_provider` contract worked without changes. Direct shell execution of a package-private interpreter was denied; no permissions changed. The [diagnostic plugin](ovms-route-check/__init__.py) instead uses the public `register_cli_command` API. It does not patch Hermes/provider code, register a second STT provider or supply endpoint authority.

## Actual output and acceptance

```text
Plugin intel-ovms-stt enabled. Takes effect on next session.
Set stt.provider = intel-ovms-stt in <isolated home>\config.yaml
plugins list: intel-ovms-stt  enabled  0.1.0  user
config get stt.provider: intel-ovms-stt
OK: runtime discovery, manifest parsing, import, and registration passed
registrations: 0 tool(s), 0 hook(s)
doctor exit=0
{"available": false, "calls": ["is_available"], "attempts": [], "result": {"success": false, "transcript": "", "error": "STT plugin 'intel-ovms-stt' is not available \u2014 check that its required credentials / dependencies are configured.", "provider": "intel-ovms-stt"}}
dispatch run 1 exit=0
dispatch run 2 exit=0
```

| Acceptance | Result | Evidence / limit |
|---|---|---|
| Signed distribution, identity, installed version and official updater | PASS | Windows registration, exact descriptor, install stamp and CLI agree on the installed distribution. |
| Isolated configuration | PASS | CLI reported project config path before configuration; subsequent writes and copied plugins were under that home. |
| Provider discovery, collision and persistence | PASS | Real registry returned a shipped ABC instance from the isolated plugin's exact source path, not a built-in or configured command. Same selection and class origin in separate CLI processes. |
| Known WAV to dispatcher and unavailable provider | PASS | Hash-checked 2B fixture; real dispatcher called provider availability and returned its named failure without calling its transcription method. |
| No silent cloud fallback on this path | PASS | Empty transcript; zero Python audit events for connect, sendto, DNS resolution or subprocess launch during measured dispatch. Guard would deny and fail the test on attempts. Not a system-wide network trace. |
| Full successful Hermes-to-OVMS transcription | BLOCKED | No authenticated manager-to-plugin approval in the shipped integration. The 2B in-process adapter is not IPC. |
| Desktop, live voice, gateway or other GPU platforms | NOT TESTED | CLI result does not qualify those paths. |
| Regressions | PASS | Offline rebuild: 0 warnings, 0 errors. Post-install: Foundation `73 passed, 0 failed`; runtime `9 passed, 0 failed`; plugin `Ran 18 tests in 2.913s`, `OK`. |

## Preservation and rollback

The user observed Desktop open after install. Local and Roaming Hermes directories and Windows package data appeared; Windows' native Hermes config existed by the preservation check. These first-launch changes are not evidence of Desktop STT. No default provider or credentials were configured by the experiment. No default recording or chats were read. During an additional isolated dispatch, the native config's presence, SHA-256 and last-write timestamp stayed unchanged; neither experiment plugin existed in the native plugin directory. No persistent user/machine `HERMES_HOME`. This comparison is bounded to that run, not a trace of first launch.

The per-user package and test home were retained; uninstall was not exercised. To roll back just this configuration, close the isolated CLI, unset its process override or close that shell, and remove only the project-owned `experiments/2C.1/obj/home-01` (or your fresh repeat home). To discard the reviewed descriptor remove only `experiments/2C.1/obj/channel`. To undo the new package, first preserve any subsequent personal Hermes data, close Hermes, then uninstall this exact Hermes package from Windows **Settings > Apps > Installed apps**; verify `Get-AppxPackage NousResearch.HermesBundled` returns nothing. Do not delete Local/Roaming profile data, other packages, or shared caches. No driver, security, service, production config or Hermes source changes to undo.

**2C.2 recommendation (not implemented):** authenticate the manager and caller, bind each approval to the active launch generation and the actual connected server-side socket before any audio bytes, and fail closed on timeout, stop, restart, port reuse or unverifiable ownership. Then repeat this same real dispatcher test for positive GPU transcription and negative stale/substituted listeners, with no fallback. Review before implementation.