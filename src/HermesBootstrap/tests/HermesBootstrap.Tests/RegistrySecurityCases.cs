using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void RegistrySecurityCases()
    {
        var pin = HermesDesktopPin.ReviewedStable;
        Check("native errors with zero packages are not absence", () =>
        {
            foreach (var status in new[] { 5, 87, 122, 15700 })
            {
                var registry = new Win32PackageRegistry((string family, ref uint count, IntPtr pointers, ref uint length, IntPtr buffer) => status);
                Rejects(Rejection.RegistryUnavailable, () => registry.FindByFamilyAsync(pin.FamilyName, default));
            }
        });
        Check("native enumeration races fail closed before reading buffers", () =>
        {
            foreach (var status in new[] { 0, 122, 5 })
            {
                var registry = new Win32PackageRegistry((string family, ref uint count, IntPtr pointers, ref uint length, IntPtr buffer) =>
                {
                    if (pointers == IntPtr.Zero) { count = 1; length = 100; return 122; }
                    count = 2; length = 200; return status;
                });
                Rejects(Rejection.RegistryUnavailable, () => registry.FindByFamilyAsync(pin.FamilyName, default));
            }
        });
        Check("unreadable ownership and duplicate exact registrations block reuse", () =>
        {
            var registry = new FakeRegistry(); registry.Add(pin);
            Require(Assess(pin, registry, allowReviewed: true).Reason == Rejection.UpdateOwnerUnverified);
            registry.Add(pin, owner: pin.DescriptorUri);
            Require(Assess(pin, registry, allowReviewed: true).Reason == Rejection.DifferentPackageRegistered);
        });
        Check("registry exceptions block instead of indicating no installation", async () =>
        {
            foreach (var error in new Exception[] { new IOException(), new UnauthorizedAccessException(), new PlatformNotSupportedException() })
            {
                var planner = new HermesDesktopPlanner(pin, new FakeHost(GoodHost), new ThrowingRegistry(error), new() { AllowReviewedEvidencePin = true });
                Require((await planner.AssessAsync(default)).Reason == Rejection.RegistryUnavailable);
            }
        });
        Check("registry cancellation is propagated", async () =>
        {
            using var source = new CancellationTokenSource(); source.Cancel();
            var planner = new HermesDesktopPlanner(pin, new FakeHost(GoodHost), new FakeRegistry(), new() { AllowReviewedEvidencePin = true });
            try { await planner.AssessAsync(source.Token); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { }
        });
        Check("package metadata must independently match the claimed full name", () =>
        {
            var registry = new FakeRegistry(); registry.Add(pin, owner: pin.DescriptorUri);
            var package = registry.Packages[pin.FamilyName][0];
            foreach (var changed in new[] { package with { Name = "Contoso" }, package with { Version = new(1, 0, 0, 0) }, package with { Architecture = "arm64" }, package with { PublisherId = "forged" } })
            {
                registry.Packages[pin.FamilyName] = [changed];
                Require(Assess(pin, registry).Reason == Rejection.DifferentPackageRegistered);
            }
        });
        Check("caller cannot disable the mandatory Store conflict check", async () =>
        {
            var registry = new FakeRegistry();
            registry.Packages["NousResearchInc.HermesAgent_sznbd6dv1j3v4"] = [new("store", "store", new(1, 0, 0, 0), "x64", "store", null, null)];
            var planner = new HermesDesktopPlanner(pin, new FakeHost(GoodHost), registry, new() { AllowReviewedEvidencePin = true, ConflictingFamilies = [] });
            Require((await planner.AssessAsync(default)).Reason == Rejection.StorePackagePresent);
        });
        Check("host probe failures block without querying registrations", async () =>
        {
            var registry = new FakeRegistry();
            var planner = new HermesDesktopPlanner(pin, new ThrowingHost(), registry, new() { AllowReviewedEvidencePin = true });
            Require((await planner.AssessAsync(default)).Reason == Rejection.HostUnavailable && registry.Queries == 0);
        });
        Check("native cancellation between enumeration passes is propagated", () =>
        {
            using var source = new CancellationTokenSource();
            var calls = 0;
            var registry = new Win32PackageRegistry((string family, ref uint count, IntPtr pointers, ref uint length, IntPtr buffer) =>
            { calls++; count = 1; length = 100; source.Cancel(); return 122; });
            try { registry.FindByFamilyAsync(pin.FamilyName, source.Token).GetAwaiter().GetResult(); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { Require(calls == 1); }
        });
        Check("cancellation returned alongside a registry conflict is propagated", async () =>
        {
            using var source = new CancellationTokenSource();
            var registry = new FakeRegistry();
            registry.Packages["NousResearchInc.HermesAgent_sznbd6dv1j3v4"] = [new("store", "store", new(1, 0, 0, 0), "x64", "store", null, null)];
            registry.OnQuery = _ => source.Cancel();
            var planner = new HermesDesktopPlanner(pin, new FakeHost(GoodHost), registry, new() { AllowReviewedEvidencePin = true });
            try { await planner.AssessAsync(source.Token); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { }
        });
    }

    private sealed class ThrowingRegistry(Exception error) : IPackageRegistry
    {
        public Task<IReadOnlyList<RegisteredPackage>> FindByFamilyAsync(string familyName, CancellationToken cancellation) => throw error;
    }

    private sealed class ThrowingHost : IHostProbe
    {
        public HostFacts Read() => throw new UnauthorizedAccessException();
    }
}