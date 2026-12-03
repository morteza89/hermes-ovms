# Revised 2C.2: enrolled-process recorded-file integration

**PASS for the controlled development launch, 2026-12-03.** Official per-user Hermes v0.22.0, package `NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj`, called the real provider. Official OVMS 2026.5.0 and the 18-file pinned [2B Whisper snapshot](../2B/README.md) returned this result through the released file dispatcher:

```json
{"result":{"success":true,"transcript":"The quick brown fox jumped over the lazy dog.","provider":"intel-ovms-stt"},"calls":["is_available","transcribe"]}
```

## Trust and lifetime

The principal is **one explicitly enrolled process**, not a Python plugin. All native code inside the worker is trusted. The separate diagnostic plugin used the same worker's registered resolver and made accepted metadata requests. This demonstrates the accepted lack of plugin isolation, not a bypass of a promised sandbox. An untrusted native plugin would require a separate worker or equivalent OS isolation.

1. A trusted development controller checks independently recorded [development pins](dev-pins.json) for the exact manager apphost, assemblies and runtime metadata before launch. Its private stdin, not a public pipe message, controls service start/stop and enrollment. It retains the process handle. The server does not publish its own trust anchor. Runtime, models and GPU graph are checked separately. No persistent service, trust-store changes or custom cryptography.
2. The controller starts the manifest-declared official CLI suspended and assigns it to a new **unnamed**, kill-on-close Windows job before resuming. It identifies exactly one process in that job with the expected packaged Python image, retains its query/synchronization handle, and reads kernel creation time. The manager independently opens and retains the process, checks creation time, executable path, session and liveness. Arbitrary same-user Python, another Hermes invocation, and the public launcher itself are not the admitted worker.
3. Independently of the pipe, the controller provisions a bounded, temporary enrollment in the selected isolated home: format version, worker PID, exact manager image/path digest, manager PID and kernel creation timestamp, and a fresh random pipe instance. This is **trusted per-user provisioning**; fields are not secrets. On every exchange [the resolver](../../plugins/intel-ovms-stt/manager.py) gets the OS-reported server PID from the opened local pipe, checks the pinned live process, creation time, image path and digest before sending any bytes, and retains its process handle. The apphost hash alone is not the managed implementation's identity: the controller qualifies the entire build and the exact running instance. No installer/product code silently accepts the development pins. If provisioning or either process is compromised these checks cannot restore trust. A malicious process with the user's effective authority can potentially modify per-user files or compromise the worker. We do not defend against that as if it were a lower-privileged peer.
4. [The manager](../../src/Runtime/WorkerPipe.cs) creates a noninheritable, first-instance, message-mode Windows pipe with a protected current-user DACL and `PIPE_REJECT_REMOTE_CLIENTS`. It compares `GetNamedPipeClientProcessId` against the retained, live, session-checked process. No PID on the wire. One exchange at a time; 2 s exchange deadline; at most 32 admitted exchanges per second. Same-user peers can still cause denial of service; there is no fallback. Worker replacement cancels the old endpoint, disposes its handle, and mints a fresh instance. An exited worker cannot spend its enrollment even before endpoint cleanup. Manager identity includes its **process lifetime**, not just the executable or pipe name.
5. `Describe` is metadata, never a grant. For upload, the provider has already connected a numeric IPv4 socket; it checks its remote and local endpoints and requests approval with its actual local port. Under the supervisor lock the manager checks the same current Whisper generation, its immutable alias/port, and both established loopback rows in one Windows owner-table snapshot: source port owned by the enrolled worker, and the exact reversed tuple owned by the live retained OVMS child. This relies on the **trusted worker truthfully describing the socket it still holds**. It is not a socket-possession proof against malicious code in that worker. The reply is consumed on the same per-request channel and HTTP uses that socket only; no reconnect, proxy, redirect or approval cache. No duplicated socket is given to the manager. Stop/restart rejects new approvals for the preceding generation. A process can exit after the final check; bytes already sent cannot be recalled, and an established connection cannot switch to a new port owner.

### Wire v1

All sizes in bytes, integers little-endian, GUIDs in Windows byte order. Exactly one message per frame. Request `[1,1,instance:16]` (18); reply `[1,1,generation:16,port:u16,aliasLength:u8,ASCII alias]` (22-149). For approval on that channel: `[1,2,generation:16,clientPort:u16]` (20); success echoes the connection fields with opcode 3. No second approval per channel. Unknown, incomplete, oversized, stale or unauthorized messages get no grant. No paths, prompts, media, transcripts or credentials in IPC. No per-request IPC payload logging. `is_available` closes after `Describe`; upload repeats resolution and checks the fresh description against the one it resolved before connecting. Reads, writes and open retries are bounded; the existing transport rechecks cancellation and deadline before sending HTTP. The diagnostic prints only the known test result, not private recordings.

## Acceptance evidence

**15 integration cases** below, grouped by distinct behavior, not by repeated assertions, setup or number of transcripts. Real named pipes, real TCP, the actual installed dispatcher and the project-owned supervisor. Final run: 15 successful WAV result envelopes (one before restart, seven after restart, seven in a fresh worker). Fixed synthetic sentence only. The dispatcher audit guard rejected unexpected DNS, connections, subprocess and sendto during the diagnostic; no observed fallback. This is not a system-wide trace.

| # | Case | Result |
|---|---|---|
| 1 | Fresh worker without valid enrollment | Unavailable, including a replacement worker before its own enrollment. |
| 2 | Enrolled actual worker, real manager | OS-authenticated description succeeded. |
| 3 | Unrelated same-user Python, correct pipe and instance | No authorized reply. |
| 4 | Substitute live pipe server | Wrong OS server PID rejected before IPC bytes. |
| 5 | Incorrect independently provisioned manager digest | Unavailable. |
| 6 | Malformed frame from admitted worker | Rejected. |
| 7 | Oversized 512-byte frame from admitted worker | Rejected. |
| 8 | Recovery after failed exchange | New valid description succeeded. |
| 9 | Known WAV before OVMS restart | Exact Hermes success envelope; generation `5c4a7bd5-05cc-4db2-a8a1-846206390318`. |
| 10 | Foreign listener bound to the stopped server's port | Real provider tried the saved descriptor, rejected identity; listener accepted TCP and read EOF, **zero bytes**. |
| 11 | Restart OVMS, present old descriptor on new socket | Old generation rejected, fresh dispatch returned expected transcript. |
| 12 | Worker exit | Old enrollment did not admit another caller. |
| 13 | Relaunch Hermes and explicitly re-enroll | New worker returned expected transcript. |
| 14 | Parallel submissions | Three pairs per worker; twelve independent same-socket uploads returned correct envelopes. |
| 15 | Manager gone | Real dispatcher returned `success:false`, `transcript:""`, provider `intel-ovms-stt`; only `is_available` called. Post-cleanup independent default-deny diagnostic also reported `attempts:[]`. |

**GPU:** during successful uploads after restart, OVMS PID 1292 showed activity up to 100% on Windows GPU-engine LUID `0x181E0`; Windows DirectX listed adapter LUID 98784 as `Intel(R) Arc(TM) 140V GPU (16GB)`. Same pinned GPU-only graph and model as 2B. This run attributes device activity by PID/LUID; 2B separately captured `EXECUTION_DEVICES: GPU.0`. Supervisor discards raw child output. **LNL:** measured on this configuration only. **PTL:** untested. **NVL:** untested. IPC code contains no GPU-family, driver, model or hardware-ID allowlist.

**Regression:** solution and development host builds succeeded with 0 warnings, 0 errors. Foundation `73 passed, 0 failed`; runtime `9 passed, 0 failed`; existing plugin `Ran 18 tests in 2.991s`, `OK`. The Hermes CLI key warning remains a defaults-schema notice, not a dispatch error; see [initial evidence](README.md).

## Reproduce and roll back

Use the approved package and isolated home from [2C.1](../2C.1/README.md); never select a default home. Verify `hermes config path` before modifying it. Use [the current plugin](../../plugins/intel-ovms-stt/__init__.py), including `manager.py`, `provider.py`, `audio.py` and the manifest. In the isolated home's `plugins` directory, copy the [diagnostic command](ovms-ipc-trial/__init__.py) and its sibling manifest into `ovms-ipc-trial`; enable that name with the official CLI. Retain the previous plugin entry point for rollback. Require a fresh, absent enrollment file. In repo-root PowerShell:

```powershell
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
dotnet build experiments/2C.2/host/Host.csproj --tl:off
$pkg = Get-AppxPackage NousResearch.HermesBundled
if ($pkg.PackageFullName -ne 'NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj') { throw 'Unexpected Hermes package' }
$cli = Join-Path $pkg.InstallLocation 'app/resources/agent-payload/bin/hermes.exe'
python -B experiments/2C.2/enrolled_trial.py $cli
```

The [development controller](enrolled_trial.py) requires reviewed build pins, original 2B artifacts, pywin32, psutil and the 2B telemetry helper. Different builds can have different hashes: **stop and re-review**, do not generate pins from the pipe or automatically trust a rebuild. The previous 2B extraction contained one modified bytecode cache; it was not overwritten or used. The pinned ZIP was separately extracted under ignored `2C.2/obj/verified-runtime` and every member compared. All 18 model digests were checked. [Host](host/Program.cs) is a development-only supervisor entry, not a general launch service.

The controller removes its temporary enrollment, closes its worker job and reaps its child manager during normal cleanup. No listeners on 18080/19000 remained. After verification the diagnostic plugin was disabled and removed via Hermes; the updated isolated STT plugin remains deployed but unavailable without enrollment. To restore 2C.1, restore its backed-up entry point under the isolated home and remove only the added `manager.py` there after confirming file ownership. Do not remove the native Hermes profile. No commit, installer, service, driver, Hermes fork, Desktop or live-voice changes in this milestone.

**Recommended next review:** qualify an independently authenticated production manager distribution, enrollment provisioning, revocation and cleanup on abnormal manager death; test these paths on PTL/NVL separately. A packaged trusted launcher must validate actual package/worker provenance and trusted dependencies, not import development pins. Independent Desktop sessions, untrusted co-resident native code, live audio, gateway fallback, M4A, and LLM integration remain outside this result.