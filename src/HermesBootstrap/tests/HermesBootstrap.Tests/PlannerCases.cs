using System.Runtime.InteropServices;
using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static BootstrapAssessment Assess(HermesDesktopPin pin, FakeRegistry registry, HostFacts? host = null, bool allowReviewed = true) =>
        new HermesDesktopPlanner(pin, new FakeHost(host ?? GoodHost), registry, new BootstrapOptions { AllowReviewedEvidencePin = allowReviewed }).AssessAsync(default).GetAwaiter().GetResult();

    private static void PlannerCases()
    {
        var pin = HermesDesktopPin.ReviewedStable;
        Check("unsigned reviewed-evidence pins are blocked unless explicitly allowed, before any registry read", () =>
        {
            var registry = new FakeRegistry();
            var blocked = Assess(HermesDesktopPin.ReviewedStable, registry, allowReviewed: false);
            Require(blocked is { Kind: PlanKind.Blocked, Reason: Rejection.PinNotReleaseAuthorized } && registry.Queries == 0);
            Require(Assess(HermesDesktopPin.ReviewedStable, registry, allowReviewed: true).Kind == PlanKind.PreviewReadyToAcquire);
        });
        Check("host policy blocks old Windows, non-x64, elevation and non-Windows", () =>
        {
            Require(Assess(pin, new(), GoodHost with { WindowsBuild = 22620 }).Reason == Rejection.UnsupportedWindows);
            Require(Assess(pin, new(), GoodHost with { IsWindows = false }).Reason == Rejection.UnsupportedWindows);
            Require(Assess(pin, new(), GoodHost with { OsArchitecture = Architecture.Arm64 }).Reason == Rejection.UnsupportedArchitecture);
            Require(Assess(pin, new(), GoodHost with { ProcessArchitecture = Architecture.Arm64 }).Reason == Rejection.UnsupportedArchitecture);
            Require(Assess(pin, new(), GoodHost with { Elevated = true }).Reason == Rejection.ElevatedHost);
            Require(Assess(pin, new(), GoodHost with { WindowsBuild = 22621 }).Kind == PlanKind.PreviewReadyToAcquire);
        });
        Check("no registration is ready to acquire for preview only", () => Require(Assess(pin, new()) is { Kind: PlanKind.PreviewReadyToAcquire, Existing: null }));
        Check("exact pinned registration is blocked pending audited ownership observation", () =>
        {
            var registry = new FakeRegistry(); registry.Add(pin);
            Require(Assess(pin, registry) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });
        });
        Check("matching URI and caller-asserted policy cannot verify ownership or readiness", () =>
        {
            foreach (var known in new[] { false, true })
            {
                var owned = new FakeRegistry();
                owned.Add(pin, owner: pin.DescriptorUri, policyUpdate: pin.DescriptorUri,
                    policyUpdateCheckHours: pin.UpdateCheckHours, ownershipPolicyKnown: known);
                Require(Assess(pin, owned) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified,
                    Owner: OwnerStatus.Unverified, Existing: not null });
            }
            var foreign = new FakeRegistry(); foreign.Add(pin, owner: new Uri("https://example.test/other.appinstaller"));
            Require(Assess(pin, foreign) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });
        });
        Check("foreign update or repair data and missing source all remain blocked", () =>
        {
            var foreignUpdate = new FakeRegistry();
            foreignUpdate.Add(pin, owner: pin.DescriptorUri, policyUpdate: new Uri("https://example.test/foreign-update.appinstaller"));
            Require(Assess(pin, foreignUpdate) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified });

            var foreignRepair = new FakeRegistry();
            foreignRepair.Add(pin, owner: pin.DescriptorUri, policyRepair: new Uri("https://example.test/repair.appinstaller"));
            Require(Assess(pin, foreignRepair) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified });

            var missingSource = new FakeRegistry();
            missingSource.Add(pin, owner: null);
            Require(Assess(pin, missingSource) is { Kind: PlanKind.Blocked, Reason: Rejection.UpdateOwnerUnverified });
        });
        Check("missing install location fails package metadata checks", () =>
        {
            var registry = new FakeRegistry();
            registry.Add(pin, owner: pin.DescriptorUri, installLocation: null);
            Require(Assess(pin, registry) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });
        });
        Check("a different version, other architecture or extra registration is never replaced", () =>
        {
            foreach (var (version, arch) in new[] { ("2026.6000.1.0", "x64"), ("2027.1.1.0", "x64"), (Version, "arm64") })
            {
                var registry = new FakeRegistry(); registry.Add(pin, version, arch);
                Require(Assess(pin, registry) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered });
            }
            var both = new FakeRegistry(); both.Add(pin); both.Add(pin, "2026.6000.1.0");
            Require(Assess(pin, both).Reason == Rejection.DifferentPackageRegistered);
        });
        Check("an existing Store Hermes registration stays Store-owned and blocks deployment", () =>
        {
            var registry = new FakeRegistry();
            registry.Packages["NousResearchInc.HermesAgent_sznbd6dv1j3v4"] = [new("NousResearchInc.HermesAgent_1.0.0.0_x64__sznbd6dv1j3v4", "NousResearchInc.HermesAgent", new(1, 0, 0, 0), "x64", "sznbd6dv1j3v4", null, null)];
            Require(Assess(pin, registry).Reason == Rejection.StorePackagePresent);
        });
        Check("Win32 registry parses only main-package full names", () =>
        {
            var parsed = Win32PackageRegistry.Describe(pin.FullName);
            Require(parsed is { Name: "NousResearch.HermesBundled", Architecture: "x64", PublisherId: "e60prshbsznhj", UpdateDescriptorUri: null } && parsed.Version == pin.PackageVersion);
            Require(Win32PackageRegistry.Describe("garbage") is null);
            Require(Win32PackageRegistry.Describe("NousResearch.HermesBundled_2026.6864.2132.0_neutral_en-us_e60prshbsznhj") is null);
        });
        Check("Win32 registry returns no packages for an unregistered family", () =>
            Require(new Win32PackageRegistry().FindByFamilyAsync("HermesOvms.NoSuchPackage_0000000000000", default).GetAwaiter().GetResult().Count == 0));
            Check("foreign identity fails even with matching URI and claimed known policy", () =>
            {
                var claimed = new FakeRegistry();
                claimed.Add(pin, owner: pin.DescriptorUri, ownershipPolicyKnown: true);
                var package = claimed.Packages[pin.FamilyName][0];
                foreach (var foreign in new[] { package with { Name = "Contoso.Hermes" }, package with { PublisherId = "aaaaaaaaaaaaa" } })
                {
                    var registry = new FakeRegistry();
                    registry.Packages[pin.FamilyName] = [foreign];
                    Require(Assess(pin, registry) is { Kind: PlanKind.Blocked, Reason: Rejection.DifferentPackageRegistered, Owner: OwnerStatus.NotApplicable });
                }
            });
    }
}
