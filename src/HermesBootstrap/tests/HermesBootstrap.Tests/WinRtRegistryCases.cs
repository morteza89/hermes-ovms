using System.Runtime.InteropServices;
using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void WinRtRegistryCases()
    {
        var pin = HermesDesktopPin.ReviewedStable;

        Check("synthetic source metadata is propagated but does not prove WinRT ownership", () =>
        {
            var source = new FakeSource(
            [
                new PackageObservation(pin.FamilyName, pin.FullName, pin.PackageName, pin.PackageVersion, pin.Architecture,
                    PackageIdentity.PublisherId(pin.Publisher), "C:\\Program Files\\WindowsApps\\Hermes", pin.DescriptorUri,
                    pin.DescriptorUri, pin.DescriptorUri, null, pin.UpdateCheckHours,
                    "Developer", true, "Ok", true, false, false, false, false, false, true)
            ]);
            var found = new Win32PackageRegistry(source).FindByFamilyAsync(pin.FamilyName, default).GetAwaiter().GetResult();
            Require(found.Count == 1);
            var package = found[0];
            Require(package.FullName == pin.FullName);
            Require(package.SignatureKind == "Developer");
            Require(package.StatusOk);
            Require(package.Status == "Ok");
            Require(package.StatusKnown);
            Require(!package.IsDevelopmentMode && !package.IsFramework && !package.IsResourcePackage && !package.IsOptional && !package.IsBundle);
            Require(package.OwnershipPolicyKnown);
            Require(package.UpdateDescriptorUri?.AbsoluteUri == pin.DescriptorUri.AbsoluteUri);
            Require(package.PolicySourceUri?.AbsoluteUri == pin.DescriptorUri.AbsoluteUri);
            Require(package.PolicyUpdateUri?.AbsoluteUri == pin.DescriptorUri.AbsoluteUri);
            Require(package.PolicyRepairUri is null);
            Require(package.PolicyUpdateCheckHours == pin.UpdateCheckHours);
            Require(package.InstallLocation == "C:\\Program Files\\WindowsApps\\Hermes");
            var registry = new FakeRegistry();
            registry.Packages[pin.FamilyName] = found.ToList();
            Require(Assess(pin, registry) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });
        });

        Check("family name validation uses observed family and allows case-only differences", () =>
        {
            var source = new FakeSource(
            [
                new PackageObservation(pin.FamilyName.ToUpperInvariant(), pin.FullName, pin.PackageName, pin.PackageVersion, pin.Architecture,
                    PackageIdentity.PublisherId(pin.Publisher), null, pin.DescriptorUri,
                    pin.DescriptorUri, pin.DescriptorUri, null, pin.UpdateCheckHours,
                    "Developer", true, "Ok", true, false, false, false, false, false, true)
            ]);
            var found = new Win32PackageRegistry(source).FindByFamilyAsync(pin.FamilyName, default).GetAwaiter().GetResult();
            Require(found.Count == 1);

            var mismatched = new FakeSource(
            [
                new PackageObservation("Contoso.Hermes_aaaaaaaaaaaaa", pin.FullName, pin.PackageName, pin.PackageVersion, pin.Architecture,
                    PackageIdentity.PublisherId(pin.Publisher), null, pin.DescriptorUri,
                    pin.DescriptorUri, pin.DescriptorUri, null, pin.UpdateCheckHours,
                    "Developer", true, "Ok", true, false, false, false, false, false, true)
            ]);
            Rejects(Rejection.RegistryUnavailable, () => new Win32PackageRegistry(mismatched).FindByFamilyAsync(pin.FamilyName, default));
        });

        Check("winrt source failures are treated as registry unavailable", () =>
        {
            foreach (var error in new Exception[] { new UnauthorizedAccessException(), new InvalidOperationException(), new COMException() })
            {
                var registry = new Win32PackageRegistry(new ThrowingSource(error));
                Rejects(Rejection.RegistryUnavailable, () => registry.FindByFamilyAsync(pin.FamilyName, default));
            }
        });

        Check("package manager construction failures are treated as registry unavailable", () =>
        {
            var source = new Win32PackageRegistry.WinRtPackageSource(() => throw new UnauthorizedAccessException());
            Rejects(Rejection.RegistryUnavailable, () => new Win32PackageRegistry(source).FindByFamilyAsync(pin.FamilyName, default));
        });

        Check("store, unrecognized signatures, unknown policy and unhealthy status block reuse", () =>
        {
            var store = new FakeRegistry();
            store.Add(pin, owner: pin.DescriptorUri, signatureKind: "Store", statusOk: true, status: "Ok");
            Require(Assess(pin, store) is { Kind: PlanKind.Blocked, Reason: Rejection.StorePackagePresent });

            var unknown = new FakeRegistry();
            unknown.Add(pin, owner: pin.DescriptorUri, signatureKind: "Unsigned", statusOk: true, status: "Ok");
            Require(Assess(pin, unknown) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });

            var system = new FakeRegistry();
            system.Add(pin, owner: pin.DescriptorUri, signatureKind: "System", statusOk: true, status: "Ok");
            Require(Assess(pin, system) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });

            var unhealthy = new FakeRegistry();
            unhealthy.Add(pin, owner: pin.DescriptorUri, signatureKind: "Developer", statusOk: false, status: "Tampered");
            Require(Assess(pin, unhealthy) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });

            var unknownHealth = new FakeRegistry();
            unknownHealth.Add(pin, owner: pin.DescriptorUri, signatureKind: "Developer", statusOk: true, status: "Ok", statusKnown: false);
            Require(Assess(pin, unknownHealth) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });

            var unknownPolicy = new FakeRegistry();
            unknownPolicy.Add(pin, owner: pin.DescriptorUri, signatureKind: "Developer", statusOk: true, status: "Ok", ownershipPolicyKnown: false);
            Require(Assess(pin, unknownPolicy) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified });
        });

        Check("healthy target and foreign policy data cannot establish ownership", () =>
        {
            var healthy = new FakeRegistry();
            healthy.Add(pin, owner: pin.DescriptorUri);
            Require(Assess(pin, healthy) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });

            var foreignUpdate = new FakeRegistry();
            foreignUpdate.Add(pin, owner: pin.DescriptorUri, policyUpdate: new Uri("https://example.test/foreign-update.appinstaller"));
            Require(Assess(pin, foreignUpdate) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });

            var foreignRepair = new FakeRegistry();
            foreignRepair.Add(pin, owner: pin.DescriptorUri, policyRepair: new Uri("https://example.test/foreign-repair.appinstaller"));
            Require(Assess(pin, foreignRepair) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });
        });

        Check("neither null nor explicit repair data supplies an audited policy expectation", () =>
        {
            var nullRepair = new FakeRegistry();
            nullRepair.Add(pin, owner: pin.DescriptorUri, policyRepair: null);
            Require(Assess(pin, nullRepair) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });

            var explicitRepair = new FakeRegistry();
            explicitRepair.Add(pin, owner: pin.DescriptorUri, policyRepair: new Uri("https://hermes-assets.nousresearch.com/repair.appinstaller"));
            Require(Assess(pin, explicitRepair) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });
        });

        Check("development-mode and non-main package flags block reuse", () =>
        {
            var developerMode = new FakeRegistry();
            developerMode.Add(pin, owner: pin.DescriptorUri, isDevelopmentMode: true);
            Require(Assess(pin, developerMode) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });

            foreach (var apply in new Action<FakeRegistry>[]
            {
                store => store.Add(pin, owner: pin.DescriptorUri, isFramework: true),
                store => store.Add(pin, owner: pin.DescriptorUri, isResourcePackage: true),
                store => store.Add(pin, owner: pin.DescriptorUri, isOptional: true),
                store => store.Add(pin, owner: pin.DescriptorUri, isBundle: true)
            })
            {
                var registry = new FakeRegistry();
                apply(registry);
                Require(Assess(pin, registry) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });
            }
        });
    }

    private sealed class FakeSource(IReadOnlyList<PackageObservation> packages) : IWindowsPackageSource
    {
        public IReadOnlyList<PackageObservation> FindByFamily(string familyName, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return packages;
        }
    }

    private sealed class ThrowingSource(Exception error) : IWindowsPackageSource
    {
        public IReadOnlyList<PackageObservation> FindByFamily(string familyName, CancellationToken cancellation) => throw error;
    }
}
