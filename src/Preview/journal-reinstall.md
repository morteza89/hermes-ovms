# Reinstall evidence and operator gates (2026-12-04)

**4B OPEN. Do not retry on the incident root.** The bug is reproducible without the laptop artifacts. A reproducible explanation of the metadata is not proof of ownership of an individual file. No OVMS process or inference request is needed for any step before the separate launch gate.

## What changed on disk

1. The installer opened `transaction-<id>.json.next` with `CreateNew`, measured volume/index/creation FILETIME with `GetFileInformationByHandle`, created and flushed its operation/role/full-identity ADS, wrote the checksummed snapshot, flushed it (`Flush(true)`) and closed it. Payloads were similarly receipted at their operation-specific `.part` names and verified before publication.
2. The old publisher used `File.Move` without replacement for the first snapshot and payload, with replacement for subsequent snapshots. Reopening the journal for the next transition compared the current handle identity to the ADS. Flush/close was not the final metadata boundary. A rename to a recently retired NTFS name can inherit **that name's creation time**, even with an open source handle. No timestamp conversion occurs in the ownership comparison.
3. Rollback reaccepted the signed release, verified the committed journal operation, verified and deleted the signed blob by handle, then deleted the receipted journal by handle. It retained the replay floor. Immediate reinstall created a **new operation**, but reused previously retired destination names. The laptop stopped on the first `Planned` journal reread during transition to `Downloading`, before payload transfer.
4. New publication uses `NtSetInformationFile(FileLinkInformation)` on the locked receipted staging object. The first publication cannot replace an existing destination; subsequent snapshots replace the existing journal entry. The destination denotes the **same filesystem object**, not a copy or rename. Under the source lock, the publisher checks the second name's full handle identity and exactly two links, retires only the source name by handle, then ordinary reads require one link, the proper ADS and the snapshot or artifact validation. New journal bytes were flushed before publication and are reread before advancing. No timestamp/ADS is repaired or restamped.
5. On process exit in the two-name interval, recovery requires the exact two reserved names, matching handle identities, link count, role and operation receipt, and consistent journal content or verified payload hash/length. A failed check is not permission to remove either name. Power-loss durability of the underlying storage/controller is not qualified by process-exit tests.

### Controlled before/after

Same NTFS volume `3A3003EB`, independent temporary files, 402-byte `Planned` snapshots. Values below are **raw hex Windows FILETIME**, not rounded wall clock values.

| Publication | File index before = after | Retired name time | Before publication (ADS) | After (handle) |
|---|---|---|---|---|
| Old rename | `000D0000003C9B10` | `01DD8432230BFBFC` | `01DD8432231236DA` | `01DD8432230BFBFC` |
| New link | `00270000003C9B22` | `01DD84322314A065` | `01DD8432231BCF5A` | `01DD8432231BCF5A` |

The legacy signed-cache lifecycle also failed on a 3-byte payload: index `00230000003C9AB5`, ADS `01DD84313E3A0F33`, published `01DD84313E08E6F4`. This is why the fix applies to **both** receipt-bearing moves. The controlled journal reproduction establishes NTFS filename tunneling, not object substitution, API precision loss or a stale operation, as a sufficient cause. No pre-rename handle trace exists for the historical incident to exclude independent modification retrospectively.

### Physical evidence: read only

Volume `3A3003EB`, one link each. Both ADS name operation `1bf89d7c-5949-45cc-bfee-eaa47b5989be`. Journal is `Planned`, payload identity null, signed expected OVMS length 147065554. Actual evidence:

| Object | Bytes | File index | ADS FILETIME / UTC | Observed FILETIME / UTC |
|---|---:|---|---|---|
| Journal | 411 | `006600000001C3EC` | `134408907313225898` / `20:45:31.3225898Z` | `134408905580130431` / `20:42:38.0130431Z` |
| Partial | 0 | `003C00000003993E` | `134408907313393643` / `20:45:31.3393643Z` | same |

Journal SHA-256 `CD79F02107B63B9EC427C572E3E1676694CE26C424E107C77DE8CC3E45FF405F`; partial `E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855`. Both existing Hermes configurations still match the [physical baseline](../../experiments/4B.2/README.md).

## Regression results

Old publisher: 96 pass / 1 fail with repeated signed-cache lifecycle. Fixed Foundation: **107 pass / 0 fail**. Release preview self-test: **7 pass / 0 fail** (one session check plus install/repair/verify and removal checks over three inert-tree cycles). Synthetic inputs/transport; actual NTFS, ADS, journal publication and subprocess terminations. Not another full-size physical reinstall.

| Gate | Disposable result |
|---|---|
| Fresh signed install, repair/reuse, remove and reinstall three times | Pass; same operation IDs on repair, new operation IDs on reinstall, old removal receipt denied. Floor and unrelated bytes retained. |
| Interrupted rollback | Pass; held last journal stops removal after earlier targets retired; retry completes under original receipt. |
| Interrupted journal write/publication | Pass; torn initial snapshot blocked; torn later pending handled; child exits after initial link, replacement link and payload link resume the original operation. |
| Integrity and ownership | Pass; changed FILETIME, different file index with matching FILETIME, wrong operation ADS, malformed journal, modified blob, zero/truncated verified partial, unowned pending/partial/destination refused. |
| Isolation | Pass; competing manager denied, unsafe private-root ACL denied, stale generation and operation refused. This is not a per-file ACL attestation or a hostile same-user security boundary. |
| Isolated Hermes configuration and tree | Pass; new enrollment, provider/plugin, both selections, same tree receipt on repair, verified held inventory and owned removal. |

## Next physical commands

Unelevated PowerShell, repository root. Read-only inspection is safe; `plan` reports readiness, does **not** resolve this incident. There is **no authorized reconcile command**.

```powershell
Set-Location -LiteralPath 'C:\Projects\hermes-ovms'
$setup = (Get-Item -LiteralPath '.\src\Preview\bin\Release\net10.0-windows\HermesOvms.Preview.exe' -ErrorAction Stop).FullName
.\src\Preview\Inspect-FailedTransaction.ps1
& $setup plan
```

**Proposed recovery for separate review, not approved or implemented:** stop all preview operations; have the operator explicitly authorize evidentiary quarantine of these two disputed objects, not a finding of installer ownership. A reviewed tool would exclusively lock the preview operation, recheck root/home identities, release floor and cleared installation state, compare both objects' full handle identity, contents, ADS, link count, owner and ACL to an independently approved inventory, then retain them in a separate private, collision-free evidence location. Specify interruption handling, preserve streams/security, verify retained evidence and floor continuity, and confirm the two reserved names are free before releasing the lock. Stop on any difference. Until this procedure has independent review, a qualified implementation and explicit approval, **leave both objects in place**. Do not delete, restamp, adopt, clear state, reset the floor, or use a wildcard workaround.

**Only after approved disposition and a fresh `INSTALL READY` verdict**, run in the same shell. Compare the full enrollment, tree, isolated-home identity and all 46 operation IDs before and after repair, not just console messages:

```powershell
$root = Join-Path $env:LOCALAPPDATA 'HermesOvms-DeveloperPreview-2026.5.0-v1'
$statePath = Join-Path $root 'preview-state.json'
function Get-ReuseEvidence {
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    $ops = @($state.Cache.Operations.PSObject.Properties | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" })
    if ($ops.Count -ne 46 -or !$state.Tree -or !$state.Enrollment -or !$state.HomeId -or $state.Removing) { throw 'Incomplete preview receipt' }
    [ordered]@{Home=$state.HomeId; Enrollment=$state.Enrollment; Tree=$state.Tree; Operations=$ops} | ConvertTo-Json -Compress -Depth 20
}
& $setup install --developer-preview; if ($LASTEXITCODE) { throw 'Install stopped' }
& $setup verify-installed --developer-preview; if ($LASTEXITCODE) { throw 'Installed verification failed' }
$before = Get-ReuseEvidence
& $setup repair --developer-preview; if ($LASTEXITCODE) { throw 'Repair stopped' }
if ((Get-ReuseEvidence) -cne $before) { throw 'Repair changed installation receipts' }
& $setup verify-installed --developer-preview; if ($LASTEXITCODE) { throw 'Isolated home/plugin verification failed' }
```

**Separate later approval only**: `& $setup run-llm --developer-preview --approve-launch`. Stop it before considering `& $setup run-whisper --developer-preview --approve-launch`. The [launch contract](README.md) still checks signed tree, GPU/driver, resources, fixed loopback ports and child PID ownership. No prompt, tool invocation, audio submission or Whisper worker enrollment is authorized by this incident runbook.