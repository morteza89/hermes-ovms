# 4B.3 manual fixture review, 2026-12-04

**4B OPEN. Prepared, not executed.** Only read-only preflight and review-build checks have run. The owner separately reports High integrity and enabled Administrators for RID 1001. This does not elevate VS Code or establish the token of the future creating process. No protected fixture currently exists. This is not a production path-policy exception: the `0x1301BF` volume-root ACE is still rejected.

## Inventory

Only `C:\Program Files\HermesOvms-4B3-Test` and the following four direct children may be created. Directories have no content digest: their exact child sets, descriptors, and NTFS identities are checked instead. No logs, receipts, scripts, hard links, reparse points, or named streams belong in the tree.

| Entry | Contents / SHA-256 |
|---|---|
| `.` | Directory; exactly the four entries below |
| `slot` | Empty directory, surrogate directory-entry target |
| `whoami.exe` | Unchanged bytes of `C:\Windows\System32\whoami.exe`; `23240EF9F8B0A9A324110B1C2331DE31DC1B0E08F5359CB707E51A939AF56CD3` |
| `fixture-payload.dll` | Unchanged bytes of `C:\Windows\System32\version.dll`; `CEA99F212AF557A9613150C5509631403ED0F05F5D9A06AC42039BD59B40E39A`. Not a plugin; never explicitly loaded. |
| `serving.json` | ASCII `{"fixture":true,"generation":1}`, no BOM or newline; `696DEA90BD313F0D4B4B319058968FF5D0A07DFA6A76C78B2C52523A4C02207C`. Only installer transition: change `1` to `2` (`C17F733C2FD17C7D1EBFF73EC885533C46E6398F15E163615668F6196C862FA4`) and restore `1` in the same object. No consumer. |

Only negative-test name: `insertion-test.dll` directly below the fixture root. A create-new request must fail with Win32 5, so it is **not** a cleanup allowlist entry. Unexpected success creates at most an empty file; stop, preserve evidence and do not auto-delete it.

The runtime SID `R` is `S-1-5-21-2448627465-857488020-3484701403-1002`. On **each directory**, the initial SDDL is `O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;R)` with `R` substituted. On **each file**, use the same descriptor with all three `OICI` flags removed. Thus owner and primary group are Administrators, the DACL is protected, all three allow ACEs are explicit, and directories propagate the rights for potential children. No inherited, deny, or additional allow ACEs. The runtime mask grants read/execute including synchronization, not write, delete, WRITE_DAC, or WRITE_OWNER. `CreateDirectoryW` receives this descriptor in `SECURITY_ATTRIBUTES`; `CreateFileW` uses the descriptor and `CREATE_NEW`. No create-then-harden step or ACL repair.

At each phase the harness binds fixed NTFS C: to volume GUID `4dc3b715-3356-426e-ac0c-3fe94ae1db3c`, serial `3A3003EB`, and file indices `0005000000000005` (root) and `000300000000121B` (Program Files). It checks directory type, no reparse point, and the pinned owner/group/DACL digests; it opens the two ancestors without delete sharing for that phase. Owners remain SYSTEM and TrustedInstaller respectively. Absence is established by parent enumeration; exclusive creation must independently succeed. For each fixture object a receipt binds name to volume, file index and creation time; files must have one link. This assumes the owner controls the dedicated machine: no concurrent admin, SYSTEM installer, maintenance, or other writer manipulating the fixture. The harness is not designed to defeat a malicious administrator.

## Manual commands

Review [Fixture.cs](Fixture.cs) first. Review-source SHA-256: `48FB75673C450D7E00BC21851114EB6B3A4A2810F291BAD00FCDCCCC40EBF2BD`. Use **64-bit Windows PowerShell 5.1**, trusted consoles and profiles. Do not execute a script from the workspace with elevation. Paste the following loader once in each console; it checks the exact byte array it loads. No path-based assembly load after the hash check, policy bypass, or elevated build. A rebuild, even from the same source, is not implicitly approved. The standard user needs read access to these same review bytes; stop if unavailable, do not change ACLs. Keep the installer console open until cleanup.

```powershell
$ErrorActionPreference = 'Stop'
$dll = 'C:\Projects\hermes-ovms\experiments\4B.3\obj\review-15aeec403f2841ffbd0483dd81ffcfd9\Fixture4B3.dll'
if (-not [Environment]::Is64BitProcess -or ('Fixture4B3' -as [type])) { throw 'Use a fresh x64 console' }
$bytes = [IO.File]::ReadAllBytes($dll)
$hash = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace('-','')
if ($hash -ne 'B4B780DF03780CB9C6EE817222C3B3BA9141528ACB9296E5EEABD174A1B44DE8') { throw 'Unapproved assembly; stop' }
$null = [Reflection.Assembly]::Load($bytes)
```

1. **Installer, read-only gate.** In the owner-controlled elevated `MORTEZA\m67he` console run the block below. In an unelevated repo terminal also record `git status --short` before and after the trial. Preserve console evidence outside the fixture; do not record credentials. No privileged write until the owner accepts this manifest, both console roles, the partial-failure stop rule, and the one fixture-only trial.

```powershell
function Confirm-HermesConfigHashes {
    $pins = @{
        'C:\Users\m67he\AppData\Local\hermes\config.yaml' = '9C9D48B9786917F84F5E3A59A34BEA0635E57A2F0C2AAB54390BAA6C51E53F6D'
        'C:\Projects\hermes-ovms\experiments\2C.1\obj\home-01\config.yaml' = 'AF7E3B4CD7B20E058AE0316C3752DF0105633361856CA910E58BC7B4D6556870'
    }
    foreach ($path in $pins.Keys) {
        $actual = (Get-FileHash -LiteralPath $path -ErrorAction Stop).Hash
        if ($actual -ne $pins[$path]) { throw "Hermes configuration differs: $path" }
        "$actual  $path"
    }
}
Confirm-HermesConfigHashes
[Fixture4B3]::Preflight()
```

2. **Installer, only after review.** Run this one command. It verifies the full `-1001` SID, high integrity, TokenElevation, enabled Administrators, both account name mappings, parent identities and absence again. Capture the `CREATED` receipts and verified descriptors. No retries on collision or partial creation. Do not close this console or reload the assembly.

```powershell
[Fixture4B3]::Create()
```

3. **Runtime, distinct interactive session.** The owner signs into `MORTEZA\m67helocal` normally and opens an unelevated x64 console. Use the same hash-checked loader, then run only the command below. Confirm the full `-1002` SID, medium integrity, TokenElevation false and no Administrators group. Review `whoami /all` privileges and groups for unexpected special access. Match the printed identities to the installer receipts. No automated logon, cached credentials, account changes, or newly granted access.

```powershell
[Fixture4B3]::RuntimeChecks()
```

| Runtime check | Required evidence |
|---|---|
| Actual reads and execution | Read/hash all three files, enumerate directories, verify descriptors, execute the absolute fixture `whoami.exe /user /fo csv /nh`; exit 0 and the actual runtime SID in stdout. |
| Insert | `CREATE_NEW` for the one absent DLL name: Win32 `ERROR_ACCESS_DENIED` (5). |
| Modify/replace files, including generation marker | `OPEN_EXISTING` for write data, append data and DELETE separately on each executable/DLL/JSON: 5 for every request. No truncation or malicious payload. |
| Rename/delete/substitute directory entries | On root and `slot` request DELETE, DELETE_CHILD, add-file, add-subdirectory and write-attributes separately: 5 each. No rename destination in Program Files, junction creation, redirect, or write attempt against an ancestor. |
| Change security | Separate WRITE_DAC and WRITE_OWNER requests on root, `slot` and JSON: 5 each. No actual descriptor change, even on unexpected success. |

These are real filesystem requests for rights needed by the mutations, not simulated ACL calculations. Except for the absent-name create, they stop at acquiring the handle. Report **denied prerequisite access**, not that a rename, DACL rewrite, reparse operation, or forged-generation activation API actually ran. Access success is FAIL; sharing violation (32), missing path (2/3), privilege error (1314), wrong token, unexpected contents, or failed positive control is not a passing denial. Keep raw operation/mask/disposition/error output. On any failure stop normal sequencing and review cleanup eligibility. Do not repeat under another token to obtain a pass.

4. **Original installer console, after runtime exits successfully.** Run the update/rollback command once. It preserves the JSON file ID, verifies both state hashes and restores generation 1 without any runtime writes. This is an in-place fixture byte test, not signed activation, crash recovery, production updater confinement, or a stale-epoch test. An elevated account is not OS-confined to the fixture; only this procedure's mutation targets are bounded.

```powershell
[Fixture4B3]::UpdateAndRollback()
```

5. **Original installer console, cleanup and evidence.** Ensure the runtime command finished and its fixture child exited. Use the process check before and after deletion. If an image path cannot be resolved, or a matching process is alive, stop; do not kill unknown processes. The harness opens all five expected objects with DELETE access, denying write/delete sharing, checks all receipts and exact inventory, descriptors, streams and file digests **before deleting any**. It sets disposition on those same handles, child-first, then checks absence and revalidates the ancestors. No recursive or wildcard removal. Do not substitute `Remove-Item`. Lost installer session, incomplete receipts, unexpected entry/stream/ID/descriptor/hash, or interrupted cleanup means **BLOCKED**: preserve the receipts, list the remainder read-only and seek separate recovery review. Do not adopt objects by name or automatically start again.

```powershell
function Confirm-NoFixtureProcess {
    foreach ($proc in @(Get-CimInstance Win32_Process -Filter "Name='whoami.exe'" -ErrorAction Stop)) {
        if (-not $proc.ExecutablePath -or $proc.ExecutablePath -eq 'C:\Program Files\HermesOvms-4B3-Test\whoami.exe') { throw 'Unresolved or live fixture process' }
    }
}
Confirm-NoFixtureProcess
[Fixture4B3]::Cleanup()
Confirm-NoFixtureProcess
Confirm-HermesConfigHashes
```

Record PASS/FAIL/BLOCKED separately for tokens, created IDs/ACLs, positive reads/execution, each denial, installer byte update/rollback, verified absence, process and configuration preservation. Until the manual run, only preparation/preflight is PASS. No production authorization, loader qualification, manager enrollment, inference, or milestone transition follows from this test.