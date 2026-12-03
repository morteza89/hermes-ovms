# 2C.2: Windows IPC identity gate

**Revised decision and result:** the explicitly enrolled worker and all native code inside it are trusted. [Process-level integration: PASS](process-enrollment.md). The blocked assessment below is the historical, pre-decision baseline, not the current recorded-file result.

**BLOCKED before socket approval; no Hermes-to-OVMS transcript.** On 2026-12-03, started from a clean `main` at `cb0e731`. [2B](../2B/README.md) measured the real GPU and [2C.1](../2C.1/README.md) measured shipped Hermes dispatch. Neither supplied an independently authenticated manager process to the plugin. Nothing below grants permission to upload. No production files or Hermes core changes.

## What Windows actually identified

The [controller](peer_probe.py) created a local-only, first-instance, one-client pipe with a current-user DACL. It retained the public CLI launcher and explicitly inherited a benign event via `STARTUPINFO`'s handle allowlist. A separate [native CLI plugin](ovms-peer-probe/__init__.py) in the isolated test home connected to the pipe. It compared the inherited handle with a separately opened reference to the same event using `CompareObjectHandles`. The event was named for measurement; it was **not a secret or an authentication credential**. The frame contained only a version byte and the comparison result. No TCP socket, audio, transcript, signing material or endpoint metadata was passed. The controller obtained the peer PID from the server pipe handle, not from the frame.

```text
launcher=27156 peer=19552 image=python.exe same_process=False inherited_event=True
launcher=9268 peer=3572 image=python.exe same_process=False inherited_event=True
```

Two completed measurements, separate fresh official v0.22.0 CLI processes. This falsifies using the retained public launcher as the pipe client. It also shows an explicit handle can reach this build's Python host, not that only the STT module can use it. The diagnostic itself was a different plugin. The experiment used **no manager at all**: ordinary same-user launch code could produce both observations. Therefore neither the event, a purported manager GUID, nor a pipe name delivered by the launcher authenticates a manager to an independently started provider. The experiment did not test a hostile kernel, steal another process's handles, or establish that a dedicated trusted launch mode is impossible.

## Boundary and proposed protocol (not implemented)

- The supervisor is a library, not a separately enrolled manager executable. [Launch approval](../../docs/runtime-supervision.md) authorizes a service definition; it does not identify a manager to Hermes. [Release trust](../../docs/artifact-trust-policy.md) is fixture/read-only, not an installed manager trust root. A framework host image such as `dotnet.exe` cannot identify the loaded manager implementation. Do not accept the first same-user server or a hash supplied by that server.
- [Pipe client PID](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getnamedpipeclientprocessid) and [server PID](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getnamedpipeserverprocessid) attribute pipe endpoints to processes, not Python frames or plugins. Use a local-only pipe, logon/session-scoped DACL and token checks, then compare live, retained process objects to **independent** enrollment on both sides. A SID alone is not session or application identity. Validate the actual worker, not a claimed child or any process with the package name. An inherited connected pipe's original opener need not be the code using the inherited handle.
- Decision needed: is the intended client **one explicitly admitted Hermes worker, including all code loaded in it**, or exclusively the STT plugin even against another native plugin in that worker? The latter needs an isolation boundary Hermes v0.22.0's in-process registration does not provide. The former permits a narrower development route: a trusted bootstrap explicitly provisions manager identity to the isolated client and admits one controlled worker launch. Ordinary CLI invocations must remain unavailable without enrollment. Pick and review that bootstrap before deriving any authority from inherited handles. A developer enrollment does not require production installer packaging. Compromised approved processes and hostile same-user modification of trusted code must not silently be treated as defended.
- Once peers are authenticated: one bounded exchange per request. Proposed v1 `Describe(Whisper)` returns manager instance ID, service generation, explicit loopback port and alias. It grants no upload right. `Approve` on the same authenticated channel binds those fields, a per-request correlation ID, and a one-use representation of the connected socket. Refuse unsolicited replies, unknown versions/fields, trailing data and stale instance, generation, alias or service. No media, paths, URLs from callers, transcripts or credentials. No portable or cached approval token.
- [WSADuplicateSocket](https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-wsaduplicatesocketw) is a supported option **after peer authentication**. Target the verified manager, not a PID from a message. Import once, inspect the actual local/remote endpoints, and close without reading/writing or changing shared socket state. Duplication is not read-only, hence trust must precede sharing. Under the supervisor's generation lock, compare the established IPv4 tuple **in both directions** in the [owner PID table](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getextendedtcptable), to the admitted client and retained live OVMS child. A table snapshot alone does not establish possession of an arbitrary socket described in a request. Recheck liveness and generation before reply. The existing provider must send on that same still-open socket only. Stop cannot recall bytes already delivered; a new generation or connection always needs new approval.
- Before implementation, fix hard limits (proposed: 1 KiB/frame including the checked native duplication record, 2 s absolute IPC deadline, up to 4 active exchanges per admitted worker, bounded request rate, reject overflow without queue growth). Cancel outstanding I/O on disconnect, stop or deadline; close duplicates on every path. Log only bounded reason codes/counters. Validate framing, revocation, rejection with zero bytes received by an unauthorized listener, and recovery using real pipes and TCP. These are design criteria, not claimed tests.

## Results

| Gate | Actual result |
|---|---|
| Pipe feasibility and Hermes restart | Two measured launches above. Not two authenticated approvals. |
| Real recorded-file dispatch with no manager | `available=false`, `calls=["is_available"]`, `attempts=[]`, `success=false`, `transcript=""`, provider `intel-ovms-stt`; named error `STT plugin 'intel-ovms-stt' is not available`. No call to `transcribe()` and no guarded DNS, connect or subprocess attempt. |
| Authenticated IPC acceptance cases 1-15 | No production bridge enabled; **0 qualified**. In particular no positive/negative authorization, wrong-manager, unauthorized-client, replay, timeout, malformed-frame, concurrency or recovery claim. The two-byte diagnostic is not the proposed approval schema. |
| Stop, restart and listener substitution | Existing runtime `EarlyExits`, `Deadline`, `Collision`, `SubstitutedListener` etc. passed in their original scope. Not exercised through real Hermes-to-OVMS IPC. |
| Real inference this milestone | Not attempted. No WAV uploaded, OVMS started or new GPU evidence. LNL: only prior measured 2B configuration. PTL: untested. NVL: untested. Desktop, live voice, gateway, M4A and chat remain unqualified. |
| Regressions | Full offline build: 0 warnings, 0 errors. Foundation: `73 passed, 0 failed`. Runtime: `9 passed, 0 failed`. Python: `Ran 18 tests in 2.966s`, `OK`. |

**Configuration warning:** installed `hermes_cli/config.py` validates recognized keys against `DEFAULT_CONFIG`; its get-path comment explicitly lists `stt.provider` as a deliberately unseeded live key. The released `tools/transcription_tools.py` distinguishes `"provider" in stt_config` and reads `stt_config.get("provider", DEFAULT_PROVIDER)`. This is a CLI schema notice, not rejection or fallback; the actual unavailable-provider envelope corroborates selection. No `--force` or core patch needed.

## Reproduce the measurement

Use the reviewed installed package and the existing 2C.1 isolated home. In a fresh PowerShell process, from the repository root:

```powershell
$pkg = Get-AppxPackage NousResearch.HermesBundled
if ($pkg.PackageFullName -ne 'NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj') { throw 'Unexpected package' }
$cli = Join-Path $pkg.InstallLocation 'app/resources/agent-payload/bin/hermes.exe'
$env:HERMES_HOME = (Resolve-Path experiments/2C.1/obj/home-01).Path
if ((& $cli config path | Out-String).Trim() -ne (Join-Path $env:HERMES_HOME config.yaml)) { throw 'Isolation mismatch' }
$dst = Join-Path $env:HERMES_HOME 'plugins/ovms-peer-probe'
if (Test-Path $dst) { throw 'Diagnostic already exists' }
Copy-Item -Recurse experiments/2C.2/ovms-peer-probe $dst
try {
    & $cli plugins enable ovms-peer-probe
    1..2 | ForEach-Object { python -B experiments/2C.2/peer_probe.py $cli; if ($LASTEXITCODE) { throw 'Measurement failed' } }
} finally {
    & $cli plugins disable ovms-peer-probe
    & $cli plugins remove ovms-peer-probe
    Remove-Item Env:HERMES_HOME
}
```

Actual cleanup: diagnostic disabled and removed through Hermes; all four deployed production STT files compared equal to repository source. Default profile not configured. No service, driver, updater, package or security setting changed. No secrets, raw logs or private media in experiment sources.

**Next review:** approve the client principal and independent manager enrollment above, then finish 2C.2, not a later feature milestone. Future automatic installation must provision and update that trust policy and authorized profile explicitly, invalidate old enrollments, preserve existing user data and remove only owned state. Do not ship a self-asserted manager descriptor in the interim.