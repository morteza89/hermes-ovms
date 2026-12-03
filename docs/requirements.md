# Hermes-OVMS Integration Kit: requirements

Status: direction approved conditionally. Foundation through 1B.2 has offline test evidence only. A transaction may report a usable blob only after reconciling its journal, proving file ownership, and verifying size and SHA-256 against the expected metadata. A journal entry, filename or matching digest alone is insufficient. Neither the journal checksum nor the artifact digest authenticates a release. Hermes installation and first launch remain a deferred release blocker pending an approved disposable Windows VM; do not repeat deployment tests on the physical host. No release configuration has been qualified.

| Requirement | Acceptance evidence |
|---|---|
| Native per-user setup; no manual PowerShell or hidden script bootstrap | Trace a fresh install and first launch. Report upstream updater behavior separately. |
| Install or reuse supported official Hermes and OVMS | Verify package identity, provenance, update owner and usable version; verify pinned OVMS archive and models before use. |
| Windows x64, Intel GPU first | Proposed floor: serviced Windows 11 x64, build 22621 or newer (Hermes Desktop minimum, **not** our validated support matrix). Record exact builds, driver, GPU and memory tested. No CPU/NPU fallback. |
| Hermes uses local models for chat and voice without manual endpoint setup | Complete a real tool round trip and transcribe a known recording through the actual Hermes input surface. |
| No silent external inference | Verify destinations, including auxiliary prompt routes, proxies, redirects, failures and missing settings. Explicitly invoked external tools are a separate trust decision. |
| Preserve users' installations, settings and other providers | Preview changes; record ownership; never overwrite unrelated settings, credentials or later edits. No removal of reused apps or shared models. |
| Reliable install, diagnosis, repair, upgrade and removal | Idempotent operations, cancellation, bounded waits, redacted diagnostics, crash recovery and a tested rollback. |
| Suitable for upstream evaluation | Reproducible locks, source evidence, package and model license review, signed artifacts, independent unit, VM and real GPU results. |

Open scope decisions: whether user consent via App Installer is sufficient, whether the no-PowerShell requirement extends to third-party updates, first supported Hermes input surface, exact release/driver/model matrix, and target memory budget. Streaming voice is not required for the initial recorded-file route.