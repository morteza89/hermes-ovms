# Validation plan

A source reference confirms an interface exists; it does not pass a deployment test. Record versions, environment, commands, actual output, pass/fail/blocked and ownership. No production support claims before real release gates.

| Stage | Required evidence |
|---|---|
| 0 | Conditional architecture approval, documented assumptions and named release gates. |
| 0.5A (deferred release blocker) | PASS: signed bundle matches HTTPS descriptor, negative inventory and physical-host guard. BLOCKED: intended release, positive reuse, installation, first launch and downstream package checks. Resume only in an explicitly approved disposable VM; no host deployment tests. |
| 1A: offline foundation | PASS: 13 executable unit tests for Windows floor, architecture, GPU presence vs configured policy, manifest parsing, diagnostics and fake-only runtime boundaries. WMI read-only smoke is separate from unit results. |
| 1B.1: offline artifact staging | PASS on local Windows NTFS; see acceptance evidence below. |
| 1B.2: offline transactions | PASS on local Windows NTFS; separate-process contention and injected process exits, not power-loss testing. |
| 2 | Clean install/reuse; real local chat and harmless Hermes tool call with result returned on named Intel GPU. Wrong listener, crash, restart, config recovery and no external prompt route. |
| 3 | Known licensed WAV, exact model alias, expected normalized transcript, unsupported format, wrong model, concurrent GPU memory and latency. |
| 4 | Capture actual Hermes voice input, validate provider and transcript, changed port, wrong listener, missing URL with cloud credentials present, bounded outage, zero external attempts, restart and reboot. Select built-in or plugin on evidence. |
| 5 | Clean and preconfigured VMs: install, interrupt, repair, upgrade, failed upgrade rollback, uninstall. Confirm post-install user edits survive and reused packages remain. |
| 6 | Signed release, verified artifacts and licenses, published hardware matrix, actual end-to-end output, diagnostic redaction and upgrade from prior candidate. |

### Reproduce the offline suite

Use the .NET 10 SDK, reference packs and runtime on Windows with a user-private temporary directory on local NTFS. NuGet sources are cleared; no external test adapter is required. Before any SDK command set `DOTNET_GENERATE_ASPNET_CERTIFICATE=false` and `DOTNET_CLI_TELEMETRY_OPTOUT=1` in the build process environment. Historically the initial 1A build reported installing its ASP.NET Core development certificate before these flags were set; no trust or removal command was run.

```
dotnet build HermesOvms.slnx --nologo
dotnet run --no-build --project tests/unit
```

Use `dotnet run --no-build --project tests/unit -- --inventory-smoke` only for an optional Windows WMI read. Observed in 1A: `Windows client=True; build=26300; arch=X64; video controllers=1`. This neither queries Hermes nor validates any GPU for OVMS. Default tests inject machine inventory and HTTP responses and exercise real temporary files. Run the executable, not `dotnet test`, to execute these tests.

`config/gpu-policy.json` is an array of `HardwareId` (PCI hardware portion, without instance suffix) and `DriverVersion` pairs; no real approvals are shipped. Manifest schema 1 requires `schemaVersion` and a nonempty `artifacts` array with unique `id`, `version`, HTTPS `url`, positive `sizeBytes` and 64 hexadecimal `sha256` digits. Parsing checks metadata, not signatures or payload bytes. Diagnostic JSON lines contain only an event identifier, success flag and fixed category.

### 1B.1 acceptance evidence (2026-12-03)

`dotnet build HermesOvms.slnx --no-restore --tl:off`: build succeeded, 0 warnings, 0 errors (0.78 s). `dotnet run --project tests/unit --no-build`: 34 passed, 0 failed (13 original, 21 new). No network transport, artifact execution, installation or archive extraction in these fixtures. The junction test uses Windows `mklink /J` only inside a temporary directory.

| # | Acceptance check | Result and observed evidence |
|---|---|---|
| 1 | Valid artifact | PASS: known bytes, one verified final blob. |
| 2 | Incorrect SHA-256 | PASS: verification error, empty directory. |
| 3 | Truncation | PASS: unknown-length response ends early, no promotion. |
| 4 | Transient retry | PASS: 503 then success in two requests; mid-body fault also restarts without stale bytes. |
| 5 | Permanent error | PASS: one 404, no retry. |
| 6 | Exhaustion | PASS: two 429s, explicit exhausted error, no files. |
| 7 | Cancellation | PASS: cancel after partial write, no files, next attempt succeeds. Stalled body times out separately. |
| 8 | Unowned destination | PASS: conflicting bytes preserved, no HTTP request. |
| 9 | Path safety | PASS: traversal, stream names, noncanonical roots, junction ancestor and writable-by-others root rejected. |
| 10 | Verified reuse | PASS: no second request; altered bytes rejected. |
| 11 | Concurrency | PASS: two transfers overlap before EOF, return the same single correct file. |
| 12 | Diagnostic privacy | PASS: seeded query and exception secrets absent from exact structured failure record. |
| 13 | Redirects | PASS: same-origin, cross-origin and downgrade targets all refused without a follow-up request; initial HTTP rejected. |
| 14 | Oversize | PASS: declared oversize rejected before HTTP; unknown-length body stopped on excess chunk. |
| 15 | No execution or installation | PASS: script-named fixture stored unchanged as a blob, no execution marker; no installer invoked. |

Not qualified by 1B.1: real release provenance and signing, live TLS/network behavior, abrupt process/power loss, hostile same-user races and Hermes deployment.

### 1B.2 acceptance evidence (2026-12-03)

Windows x64, local NTFS, .NET 10. SDK telemetry and certificate generation disabled as above. `dotnet build HermesOvms.slnx --no-restore --no-incremental --tl:off`: Foundation and Unit built, 0 warnings, 0 errors, 1.13 seconds. `dotnet run --project tests/unit --no-build`: **55 passed, 0 failed** (34 existing, 21 transaction tests). Child processes run only the offline unit executable, with an injected transport. Intentional exit code 73 simulates abrupt process termination without transaction cleanup; code 24 identifies actual lock contention.

| # | Acceptance check | Result and evidence |
|---|---|---|
| 1 | Complete transaction | PASS: journal contains Committed and the returned GUID; final bytes match. |
| 2 | Idempotent repeat | PASS: unchanged snapshot, operation and path; no second request. |
| 3 | Before staging | PASS: child exits at Verified; temp exists, final absent; new manager commits without HTTP. |
| 4 | After rename | PASS: child exits with Verified journal and final present; ownership and digest revalidated, no HTTP. |
| 5 | During persistence | PASS: child exits halfway through writing Committed; prior state is Staged, torn pending never counts as success. |
| 6 | Corrupt/incomplete state | PASS: truncated current or initial pending with no trusted predecessor preserved and rejected. |
| 7 | Unsupported schema | PASS: schema 2 rejected. |
| 8 | Unowned destination | PASS: even correctly matching bytes preserved, not adopted. |
| 9 | Modified owned file | PASS: changed bytes preserved, prior Committed becomes RecoveryRequired. |
| 10 | Different expected digest | PASS: metadata/journal mismatch rejected without download. |
| 11 | Cancellation | PASS: Cancelled saved, no final, lock released; retry commits original GUID. |
| 12 | Concurrent processes | PASS: competing unit executable returns busy; snapshot unchanged; later process succeeds. |
| 13 | Bounded cleanup | PASS: proven partial removed; decoy and substituted partial preserved; unowned pending snapshot not deleted. |
| 14 | Repeated recovery | PASS: three reconciliations, one original GUID, one journal, one blob, no HTTP. |
| 15 | Private diagnostics | PASS: exact fixed ownership-conflict and stop events; seeded secrets absent from diagnostics and journal. |
| 16 | Malicious destination | PASS: absolute external destination rejected even with recomputed checksum; external bytes unchanged. |
| 17 | User data | PASS: binary sentinel compared byte-for-byte after failure/recovery cases, including permanent HTTP failure and retry. |
| 18 | No execution/extraction/install | PASS: real synthetic ZIP containing a command file remains an identical opaque blob after commit and repeat; no extracted files or deployment. |

BLOCKED / not qualified: publisher authenticity, power interruption, hostile same-user or privileged interference, upgrade/uninstall, real deployment and inference. These results do not establish production readiness. No work beyond 1B.2 is approved.

### Proposed 1C.1 offline acceptance

1C.0 was a document review only. The following criteria were subsequently exercised for 1C.1 with .NET 10, an injected clock, ephemeral fixture signing keys/certificates, injected transport and private temporary NTFS roots. The 55/0 result above remains historical evidence for 1B.2.

| ID | Fixture / action | Required observation |
|---|---|---|
| T01 | Valid exact-byte lock and detached CMS under the authorized fixture pin. Project public metadata for the legacy downloader. | Correct audience/claims; one accepted floor and an inspect-only target. Legacy parser alone cannot issue approval. |
| T02 | Change one byte, whitespace or encoding after signing; swap signatures between locks; missing/truncated signature or attached content. | Reject before URL use; no target, transfer or state advancement. |
| T03 | Valid unrelated signer (including same subject name), denied/retired pin, weak/wrong algorithm/key, extra signer; reject a key supplied by the lock. | No acceptance or trust-store change. Only trusted bootstrap policy and the actual verified key authorize. |
| T04 | Valid signature on wrong product/channel, unknown schema/class/field, duplicate JSON field or normalized ID/path, oversized signature/payload, invalid digest/size or secret-bearing URL. | Bounded fail-closed validation; no HTTP, floor mutation or raw input diagnostics. |
| T05 | Freeze fixture clock at validity boundaries; expired, inverted, too-far-future and excessively long validity; attempt use after expiry. | Enforce documented skew and interval (inclusive not-before, exclusive expiry); no new lease from expired metadata. |
| T06 | Fresh root with exact bundled lock vs another valid older/unbundled lock; corrupt/truncated floor; replay same sequence with identical then changed bytes. | Only exact bootstrap accepted at first use; corrupt floor preserved; equal sequence only exact-byte idempotence. |
| T07 | Accept sequences N then N+1, replay N; higher sequence lowers target generation or numeric version, removes then reintroduces older target, or rebinds same generation to new bytes. | No downgrade, including across restart; retained per-target floor unchanged on failure. Model revisions never compared lexicographically. |
| T08 | Rotation policy with old/new sequence windows; emergency denied key signs a newer lock; run two concurrent floor updates and interrupt atomic publication. | Denied key cannot sign its way back; no lower floor wins or unpersisted approval escapes. Recovery accepts a complete valid snapshot or stops. |
| T09 | Synthetic Store vs Desktop records; mismatch publisher, identity, payload arch, version, dependency URI or update owner. Mock evidence is labeled synthetic. | No channel takeover; ambiguous registration or missing platform validation blocks deployment. No broker invocation even for matching claims. |
| T10 | OVMS fixture from approved vs lookalike origin, mismatched subject/workflow, unsigned archive with signed inner file, colocated checksum or missing upstream proof. | Distinguish kit-reviewed from upstream-verified. No execution grant, no automatic version selection. |
| T11 | Model revision is branch/tag vs pinned commit; correct hashes but missing/cross-revision member, LFS pointer, unlisted loader, missing license or redistribution approval. | Enforce complete allowlist, immutable approved revision and separate use/redistribution permissions. No model download or parser. |
| T12 | Stage synthetic bytes, request lease with current target/operation; read stream to EOF; try forged/raw target, wrong use, different operation or superseded lock. | Only current approved inspect target yields exact bytes from offset zero. No path or writable handle exposed; commit alone insufficient. |
| T13 | Alter payload after commit, replace it with equal bytes and different NTFS identity, remove receipt, substitute hard link/reparse leaf or redirect parent before acquisition. | No lease, no adoption/cleanup of foreign file; sentinel outside root unchanged. State/metadata mismatch cannot be bypassed with a valid signature. |
| T14 | Hold incompatible writer open at acquisition; during successful lease have another process attempt write, delete, rename and replace; read remaining bytes before disposal. | Incompatible writer blocks acquisition; ordinary conflicting opens fail during lease, reader sees original bytes. After disposal a change is possible and a new lease detects it. Test ancestry and leaf separately. |
| T15 | Cancel during hashing, abort reader, concurrent read-only readers, disposal and use-after-disposal. Seed paths, query and payload secrets. | All guards eventually released; no leaked writable capability, false installation state or secrets in diagnostics. |
| T16 | Pass an archive/script-named inert fixture to each unsupported consumer type. | No extraction, process launch, package activation, installation or shell fallback. Repeat existing recovery tests without changing their meaning. |

**Separately blocked:** production signing custody/bootstrap and revocation distribution, a qualified upstream OVMS attestation, per-model licensing, live Windows chain/timestamp/revocation decisions, App Installer refetch/consent/update registration, Store reuse, actual DLL/image loading, supported-build filesystem behavior, hostile privileged processes and power-loss durability. These require operational evidence, approved Windows VM/real-host qualification where appropriate, or an explicitly narrower threat model. 1C.0 neither passes these gates nor authorizes 1C.1.

### 1C.1 execution evidence (2026-12-03)

Final `dotnet build HermesOvms.slnx --no-restore --no-incremental --tl:off`: build succeeded, 0 warnings, 0 errors, 1.30 seconds. `dotnet run --project tests/unit --no-build`: **73 passed, 0 failed** (55 prior tests, T01-T16 plus two additional checks). Installed .NET 10 Windows Desktop reference pack/runtime 10.0.15; SDK telemetry and first-run certificate generation disabled. No external package feeds, deployments, artifact downloads, certificate-store changes or real publisher decisions.

| Actual runner output (1C.1 cases) |
|---|
| PASS T01 authorized detached CMS pins exact public key and target |
| PASS T02 detached bytes, signature swaps, attached and missing CMS |
| PASS T03 unauthorized same-name signer, denied pin, weak key, algorithm and multiple signers |
| PASS T04 signed malformed, ambiguous, wrong audience and oversized inputs |
| PASS T05 validity interval, fixed clock and exclusive expiry |
| PASS T06 exact bootstrap, idempotent replay, equivocation and corrupt floor |
| PASS T07 monotonic floor across restart, removal and target downgrade |
| PASS T08 rotation, concurrent floor acceptance and interrupted publication |
| PASS T09 Hermes synthetic identity and channel policy fail closed |
| PASS T10 OVMS source and evidence never imply upstream signature |
| PASS T11 models require complete pinned data set and reviewed permissions |
| PASS T12 only a current issued target and matching committed operation give bounded reads |
| PASS T13 tampering, equal-byte substitution, missing receipt, hard link and reparse paths denied |
| PASS T14 incompatible writers and subprocess write/delete/rename/replace/ancestor moves denied |
| PASS T15 cancellation during actual hashing and inspection releases handles |
| PASS T16 execution extraction and installation refused for archive-named fixture |
| PASS signed digest cannot authorize a different committed artifact |
| PASS signed model LFS pointer rejected even when its own hash matches |

The restart test launches a fresh process against the accepted floor; sharing tests launch separate processes against a live lease. Floor fault injection interrupts before rename, not a simulated power cut. No pending publication returns an approval. Public fixture identity/policy decisions are not evidence of real-world signer authorization, license rights or safe deployment.