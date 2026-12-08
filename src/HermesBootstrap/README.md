# Hermes Desktop Bootstrap Security Boundary

This component is fail-closed and currently has no production installation path.
`PinProvenance.ReleaseAuthority` is a compatibility value, not evidence of authority.
There is no independent signed-release verifier in this directory, so production
admission is denied. Legacy production success enum values remain available for
source compatibility but are never returned by the planner or bootstrapper.
`OwnerStatus.Verified`, `PreviewAlreadyRegistered`, and `PreviewRegistered` are
also compatibility values only and are never emitted.

The only admitted pin is the exact built-in `HermesDesktopPin.ReviewedStable`
instance, with `AllowReviewedEvidencePin` explicitly enabled. Caller-created or
cloned pins are denied regardless of their provenance enum or preview switch.
The existing descriptor, bundle, identity, hashes, Windows floor, and update
interval are unchanged. Admission and results are explicitly named `Preview*`;
the consent prompt retains `ReviewedEvidenceUnsigned`. This is development
evidence, not publisher confirmation of stable-feed intent or production trust.

## Ownership And Platform Failures

- The Store Hermes family always blocks deployment, even if the caller clears
  the configurable conflict list. Existing packages are never updated, repaired,
  replaced, removed, or re-enrolled by this component.
- Existing matching registrations return `Blocked` / `UpdateOwnerUnverified`
  with `OwnerStatus.Unverified`, even if a fake registry asserts known policy
  and matching URIs. Foreign identity, ambiguous registrations, and foreign
  policy data remain blocked. No reuse is qualified.
- The WinRT adapter reads identity, status, package flags, and the App Installer
  source `Uri` only. That URI is observation data, not verified ownership. Policy
  update/repair URIs and interval are left unknown, and `OwnershipPolicyKnown`
  is false. Misleading policy reflection has been removed: newer SDK APIs are
  `UpdateUris` / `RepairUris`, not `UpdateUri` / `RepairUri`. The existing
  `net10.0-windows10.0.19041.0` projection is unchanged; retargeting alone would
  not supply a real audited ownership observation contract.
- The pin retains the exact descriptor's update interval, but no longer derives
  installed-policy expectations from it. Source, update, repair, and interval
  expectations for registered packages have not been independently observed.
- Development-mode registrations and non-main package types (framework,
  resource, optional, bundle) are rejected for the pinned main package.
- Accepted signatures are limited to Developer and Enterprise. Store, System,
  Unsigned, and unrecognized signatures are rejected.
- Native status errors, malformed enumeration results, and changes between
  sizing and enumeration are failures, not evidence that a package is absent.
  Unrecognized/resource entries fail closed rather than being silently dropped.
- Host/registry errors block assessment. Registry state and cancellation are
  rechecked after staging and immediately before handoff. Observation failures
  block rather than returning a successful installation claim.

## Staging And Handoff

Staging creates private Windows ACLs on new directories and refuses permissive
existing ACLs without repairing them. It holds non-delete-sharing handles on all
path ancestors and on the final verified file, rejects reparse directories/files
and multiply linked files, and never overwrites a conflicting descriptor.
All handles are released on failure or cancellation; temporary-file deletion is
best effort if Windows denies cleanup.

`ShellAppInstallerLauncher` still rejects with `HandlerUnverified` and remains
the fail-closed default for tests and hosts that do not explicitly opt in.
`ProtocolAppInstallerLauncher` provides an explicit `ms-appinstaller:` Windows
API handoff path that requires visible system consent UI; it first verifies that
the Microsoft App Installer package family is present for the current user.
No elevation, fallback installer, or direct package deployment is used.

## Direct Package Deployment (2026-12-06)

Observed by reflection and compile-time binding against
`net10.0-windows10.0.19041.0` (`Microsoft.Windows.SDK.NET 10.0.19041.38`):

- `PackageManager.AddPackageByUriAsync(Uri packageUri, AddPackageOptions options)`
  returns `IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress>`.
- `RequestAddPackageByUriAsync` does not exist. The consent variants are
  `RequestAddPackageAsync(Uri, IEnumerable<Uri>, DeploymentOptions, PackageVolume,
  IEnumerable<string>, IEnumerable<Uri>[, IEnumerable<Uri>])` and
  `RequestAddPackageByAppInstallerFileAsync(Uri, AddPackageByAppInstallerOptions, PackageVolume)`.
- `AddPackageOptions` has no expected-digest member and no App Installer
  source member; the platform cannot be told which bundle bytes to accept.
- Capabilities: a packaged caller needs the restricted `packageManagement`
  capability for `AddPackage*`. Setup is unpackaged full trust, so no manifest
  capability applies; per-user sideload policy governs instead.

Conclusion: a direct local add cannot preserve ownership. A Developer-signed
sideload never becomes Store-owned (Store family `NousResearchInc.HermesAgent`
is a different identity), and a by-URI add records no App Installer source, so
the descriptor's update owner is lost. Digest binding is local only:
`StagedBundle` hashes, reads the bundle manifest identity, and runs
`WinVerifyTrust` through one held read-only handle with no write/delete sharing,
then requires the signer subject to equal the pinned publisher DN. Whether
`AppXSvc` opens a file under such a handle, and that it reads the same bytes,
is not observed. `StagedBundle` therefore never deploys. Run
`-- --live-bundle-verify <private-root>` to stage, verify and delete the real
bundle, and `-- --bundle-tests` for the offline cases.

## Hard Limits

- A registry recheck is not atomic with a future Windows handoff; external
  registration changes can occur afterward. This component performs no rollback
  or ownership reassignment. The real handoff is currently disabled.
- Descriptor integrity does not bind the bundle that a Windows broker would
  later fetch. Optional bundle preflight hashes an earlier response only; it
  cannot prove what Windows installs or validate package signing by itself.
- ACLs and sharing locks are not isolation from administrators, SYSTEM, or
  malicious code running as the same user. Dependency injection is a host-code
  boundary, not a sandbox for hostile transports, registries, or launchers.
- Caller cancellation propagates. Once a future verified launcher hands off,
  cancellation can stop observation but cannot retract Windows UI or installation.
- No GUI, release verification integration, audited Windows ownership contract,
  installer qualification, or changes to Hermes/core are included. Real ownership
  observation and production readiness remain unproven.

## Focused Tests

Run the HermesBootstrap harness as a separate manual step. Standard solution
builds and `src/Setup/Tests/HermesOvms.Setup.Tests.csproj` verification do not
execute this harness.

Run from the repository root using the existing SDK:

```powershell
& "$env:LOCALAPPDATA\Temp\hermes-ovms-dotnet-sdk-10.0.404\dotnet.exe" run --project src/HermesBootstrap/tests/HermesBootstrap.Tests/HermesBootstrap.Tests.csproj
```

If `%TEMP%`/`%TMP%` ACLs are permissive, create a private ACL-hardened temp
directory first and set `TEMP`/`TMP` for the test command. The complete suite
passed 91 tests with no failures or skips on Windows using SDK 10.0.404, locked
restore, private ACL-hardened `TEMP`/`TMP`, and artifacts under that private temp
directory.
`--authority-tests`, `--registry-tests`, `--stage-tests`, and `--bootstrap-tests`
select focused groups, for example `dotnet run --project <csproj> -- --stage-tests`.
Stage fixtures create their own private ACLs and do not depend on temp ACLs. Tests use fake HTTP responses and launchers, small fixture
bytes, private temporary staging directories, and read-only native registry queries.
Synthetic source tests verify propagation and rejection only; they do not prove
the real WinRT adapter can verify installed ownership. Fake handoffs and fake
registrations cannot produce verified ownership, reuse, or installation success.
They do not install packages, launch App Installer, fetch live artifacts, or
download the multi-gigabyte bundle.

## Changed Files

Production sources: `HermesDesktopPin.cs`, `HermesDesktopPlanner.cs`,
`HermesDesktopBootstrapper.cs`, `PackageRegistry.cs`, `StagedDescriptor.cs`,
`AppInstallerLauncher.cs`, `AppInstallerDescriptor.cs`, and `Rejection.cs`.

Tests: `AuthorityCases.cs`, `RegistrySecurityCases.cs`, `PlannerCases.cs`,
`BootstrapperCases.cs`, `StageCases.cs`, `WinRtRegistryCases.cs`, `Fixtures.cs`, and `Program.cs` under
`tests/HermesBootstrap.Tests`. The existing project files and remaining tests
were retained; unrelated working-tree changes were not edited.