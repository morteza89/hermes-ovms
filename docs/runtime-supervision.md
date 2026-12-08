# Milestone 2A: offline OVMS supervision

**PASS for synthetic Windows lifecycle orchestration; not approval to execute OVMS.** Library only. A host constructs one `ServiceSupervisor` per immutable LLM/Whisper `ServiceDefinition` with distinct REST/gRPC ports. Each implements Foundation's `IOvmsLifecycle`, retains its own child object, cancellation source and restart budget, and must be stopped/disposed. No environment discovery, installer UI, model download, Hermes call or profile mutation. An installer transaction's `Committed` record and a verified read lease are **not** executable authority.

**Current fixture extension:** the supervisor creates its child inside a kill-on-close Windows job with an explicit inherited-handle list, and refuses restart after unconfirmed cleanup. Fixture tests cover manager crash and descendant cleanup. Worker enrollment and authenticated socket checks also support explicit LLM and Whisper service kinds. These are not qualification of real OVMS, a production manager identity or Hermes integration.

```mermaid
flowchart LR
  A[Trusted launch approval] --> L[LLM supervisor]
  A --> W[Whisper supervisor]
  L --> C[Owned chat child]
  W --> S[Owned STT child]
  L --> I[IPv4 connected-peer check and model catalog probe]
  W --> I
  L --> D[Bounded diagnostic channels]
  W --> D
  P[Python provider] -. future authenticated local IPC .-> W
```

**Configuration and authority.** Schema 1 requires service kind, canonical absolute local executable and graph-config paths, distinct unprivileged ports, model alias, `GPU`, startup and individual probe deadlines, restart count/backoff and a public log-channel identifier. `IRuntimeApproval.Allows` must authorize the *entire definition* on each attempt. There is no default allow policy or production authority. Tests approve only the expected definition and this test apphost. Path validation alone does not establish a safe executable, trusted DLL search environment, immutable graph or GPU selection. Never implement approval as `File.Exists`, or derive it from untrusted input. The trusted host must ensure executable/graph/model integrity through launch and secure working directory, dependencies, environment and ancestors. There is no generic argument string or shell launcher.

In [the pinned release](https://github.com/openvinotoolkit/model_server/blob/f04c90ec9560980d287c9323e8d4b11141fbbe14/docs/parameters.md), local config launch uses `--config_path`, `--rest_bind_address 127.0.0.1 --rest_port <rest>` and `--grpc_bind_address 127.0.0.1 --port <grpc>`. These are separate `ArgumentList` entries. Alias and GPU target belong in the approved local graph/repository, **not** extra flags mixed with config mode. They are required intent, not verified compilation outcomes. No fallback or automatic reassignment of ports. Approval must cover release-specific LLM parser/graph and Whisper graph semantics, local pinned data, and child logging configuration. Runtime diagnostics go to named channels in a bounded in-memory ring (last 512 events total); no disk log provisioning. Child stdout/stderr are drained as bytes and discarded, never copied to diagnostics.

**Lifecycle.** An explicit start moves `Stopped` (or a fully reaped `Failed`) to `Starting`. It waits for readiness or terminal failure. A ready generation requires a live owned child, an approved connected socket, and a bounded HTTP model-catalog response containing the exact alias. The supervisor polls while ready. A catalog hit is readiness for orchestration, not successful chat/tool calling, transcription, or GPU proof. A failed startup deadline, early exit, lost child or failed subsequent probe revokes the endpoint and reaps the child. `Degraded` records the failure; another `Starting` attempt follows exponential backoff if budget remains. Otherwise state becomes `Failed`. Approval, launch and preflight port failures do not retry. The budget is per explicit start, not reset by brief readiness. Startup timeout applies per launched attempt; per-probe deadline also bounds HTTP reads, with 100 ms between probes. OS launch/approval are synchronous, not interruptible calls.

Stop from an active state goes through `Stopping` to `Stopped`. Startup cancellation requests shutdown and joins cleanup; cancellation of a stop *wait* does not cancel the underlying cleanup. For an explicit stop the manager closes stdin and briefly allows cooperative exit; otherwise it terminates the owned job and waits for exit. Whether OVMS itself exits on stdin EOF is unverified. No PID reacquisition for termination, kill-by-name, process-tree sweep or foreign-listener adoption. Unconfirmed cleanup must not authorize another start. The original 2A evidence did not include job containment; the newer fixture coverage above is not a real OVMS qualification. No service persistence, cross-manager adoption or crash recovery is claimed.

**Endpoint handoff.** `Current` returns a per-attempt generation, service, base URL and alias only while ready/alive. It is metadata, not a bearer grant. `ApprovesPeer(generation, connectedSocket)` checks the current generation, retained live child and the Windows IPv4 TCP owner table (`GetExtendedTcpTable`, established server-side reversed address/port tuple plus child PID). Unknown rows, disposed/unsupported peers and stale generations must not authorize uploads. The readiness HTTP transport performs the same connected-peer check before sending HTTP, with no proxy, cookies, redirect or inference payload. Port preflight alone is racy and intentionally not the ownership proof.

The Python plugin needs authenticated, user-scoped local IPC to obtain the generation/alias and approve its **actual already-connected socket**. The newer fixture implementation binds an enrolled worker PID, service kind and generation to the Windows TCP ownership table; it is not wired into the Preview host. Production binary identity, independently provisioned manager trust, adversarial same-user/privileged cases and real listener topology remain **BLOCKED**. No production endpoint enrollment is published by 2A.

## Acceptance evidence (Windows, .NET 10)

| Requested gate | Result |
|---|---|
| 1-3, 5-7: launch, delayed readiness/deadline, unexpected exit, bounded recovery, stop | PASS: real native test apphost, loopback HTTP, two retries then exhaustion, generation replacement, cooperative EOF shutdown. |
| 4, 8-10: early exit, cancellation, occupied port, rejected executable/config | PASS: child reaped, conflict starts no child, original owner remains ready. |
| 11-12: independent services | PASS: Whisper restarts and fails without changing the LLM generation; stopping LLM does not reset Whisper failure. |
| 13-14: OS peer attribution and substitution | PASS in-process on this Windows test target: approved IPv4 connection, wrong service/stale generation rejected; late foreign listener reads zero HTTP bytes. Production plugin IPC/identity BLOCKED. |
| 15-18: privacy, cleanup and launch scope | PASS: seeded stdout/stderr/catalog payload absent from recorded events; fixture PIDs exited and temporary directory removed. Test executable is the launched image; no shell, Hermes, OVMS or installation in the supervision path. |
| Regression/build | PASS: full nonincremental offline build, 0 warnings/errors; runtime 9 grouped cases passed, Foundation 73 passed, Python plugin 18 passed. No outstanding offline FAIL. |

Reproduce on Windows from repo root with .NET 10 SDK and the repository's offline NuGet configuration. Set process environment `DOTNET_GENERATE_ASPNET_CERTIFICATE=false` and `DOTNET_CLI_TELEMETRY_OPTOUT=1` first. Build `dotnet build HermesOvms.slnx --no-incremental --tl:off` (or `--no-restore` once restored); run `dotnet run --project tests/runtime --no-build`, `dotnet run --project tests/unit --no-build`, and `python -B -m unittest discover -s plugins/intel-ovms-stt/tests -v`.

**Real GPU gate remains BLOCKED.** The [approved preparation runbook](../experiments/0.5B.3/README.md) lists the exact candidate Whisper revision, OVMS release, fixture, launch layout and measurements. Requires a named authorized isolated Windows Intel GPU lab with verified GPU exposure/driver, approved start/stop and tracing, pinned and verified local OVMS binary/runtime, graph and weights, licensed known WAV and matched MP3, same-connection manager approval and observed egress/device attribution. For concurrent chat also require an approved pinned LLM graph/model/template/tool parser, known chat/tool round trip and measured joint memory headroom. No CPU/auto result qualifies. No lab search or deployment was performed in 2A.