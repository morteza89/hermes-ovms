using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void BootstrapperCases()
    {
        Check("fake handoff followed by matching registration is blocked, not verified or installed", async () =>
        {
            using var rig = new Rig();
            rig.Launcher.Effect = () => rig.Registry.Add(rig.Pin, owner: rig.Pin.DescriptorUri,
                policyUpdate: rig.Pin.DescriptorUri, policyUpdateCheckHours: rig.Pin.UpdateCheckHours, ownershipPolicyKnown: true);
            Require((await rig.Bootstrapper.AssessAsync(default)).Kind == PlanKind.PreviewReadyToAcquire);
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            Require(verified.Prompt.SourceHost == Host && verified.Prompt.Publisher == Publisher && verified.Prompt.BundleBytes == rig.Pin.BundleSize && verified.Prompt.Provenance == PinProvenance.ReviewedEvidenceUnsigned);
            var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
            Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified } && result.Package!.FullName == rig.Pin.FullName);
            Require(rig.Launcher.Opens == 1 && rig.Launcher.Content!.SequenceEqual(rig.DescriptorBytes) && rig.Launcher.Path!.StartsWith(rig.Root, StringComparison.OrdinalIgnoreCase));
            Require(rig.Launcher.Path!.EndsWith(".appinstaller", StringComparison.Ordinal));
        });
        Check("fake handoff without a registration is not reported as installed", async () =>
        {
            using var rig = new Rig();
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
            Require(result is { Status: InstallStatus.PreviewLaunched, Package: null } && rig.Launcher.Opens == 1);
        });
        Check("an observed registration under a foreign update owner is blocked, not accepted", async () =>
        {
            using var rig = new Rig();
            rig.Launcher.Effect = () => rig.Registry.Add(rig.Pin, owner: new Uri("https://example.test/x.appinstaller"));
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
            Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.UpdateOwnerUnverified });
        });
        Check("an exact existing fake registration is blocked: no launch, no staging, no further network", async () =>
        {
            using var rig = new Rig();
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            var calls = rig.Network.Calls;
            rig.Registry.Add(rig.Pin, owner: rig.Pin.DescriptorUri, ownershipPolicyKnown: true);
            var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
            Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified } && rig.Launcher.Opens == 0 && rig.Network.Calls == calls && !Directory.Exists(rig.Root));
        });
        Check("a different registered version is not upgraded or replaced", async () =>
        {
            using var rig = new Rig();
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            rig.Registry.Add(rig.Pin, "2026.1.1.0");
            var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
            Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.DifferentPackageRegistered } && rig.Launcher.Opens == 0);
        });
        Check("consent must match the verified facts; otherwise nothing is staged or launched", async () =>
        {
            using var rig = new Rig();
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            var result = await rig.Bootstrapper.InstallAsync(verified, new InstallConsent(new string('0', 64)), default);
            Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.ConsentMismatch } && rig.Launcher.Opens == 0 && !Directory.Exists(rig.Root));
        });
        Check("a descriptor verified for one pin cannot be installed through a different pin", async () =>
        {
            using var a = new Rig();
            using var b = new Rig(pin: PinFor(a.DescriptorBytes, Body(2048, 4)));
            var verified = await a.Bootstrapper.AcquireDescriptorAsync(default);
            var result = await b.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
            Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.PinNotReleaseAuthorized } && b.Launcher.Opens == 0);
        });
        Check("a tampered descriptor from the origin is rejected before staging or launch", async () =>
        {
            using var rig = new Rig();
            var tampered = rig.DescriptorBytes.ToArray(); tampered[^5] ^= 1;
            rig.ServedDescriptor = tampered;
            Rejects(Rejection.DescriptorDigestMismatch, () => rig.Bootstrapper.AcquireDescriptorAsync(default));
            var shorter = rig.DescriptorBytes[..^1];
            rig.ServedDescriptor = shorter;
            Rejects(Rejection.SizeMismatch, () => rig.Bootstrapper.AcquireDescriptorAsync(default));
            Require(rig.Launcher.Opens == 0 && !Directory.Exists(rig.Root));
            await Task.CompletedTask;
        });
        Check("a launcher failure is reported and leaves no installation claim", async () =>
        {
            using var rig = new Rig();
            rig.Launcher.Fail = true;
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            Require((await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default)) is { Status: InstallStatus.Blocked, Reason: Rejection.LauncherFailed });
        });
        Check("elevated hosts and Store installs are blocked before staging", async () =>
        {
            using var elevated = new Rig(host: GoodHost with { Elevated = true });
            var verified = await elevated.Bootstrapper.AcquireDescriptorAsync(default);
            Require((await elevated.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default)).Reason == Rejection.ElevatedHost && elevated.Launcher.Opens == 0 && !Directory.Exists(elevated.Root));
            using var store = new Rig();
            store.Registry.Packages["NousResearchInc.HermesAgent_sznbd6dv1j3v4"] = [new("NousResearchInc.HermesAgent_1.0.0.0_x64__sznbd6dv1j3v4", "NousResearchInc.HermesAgent", new(1, 0, 0, 0), "x64", "sznbd6dv1j3v4", null, null)];
            var v2 = await store.Bootstrapper.AcquireDescriptorAsync(default);
            Require((await store.Bootstrapper.InstallAsync(v2, v2.Prompt.Accept(), default)).Reason == Rejection.StorePackagePresent && store.Launcher.Opens == 0);
        });
        Check("reviewed descriptor fixture admits preview acquisition and fake handoff only with opt-in", async () =>
        {
            using var denied = new Rig(pin: HermesDesktopPin.ReviewedStable, descriptor: LiveDescriptor, options: Rig.Fast with { AllowReviewedEvidencePin = false });
            Rejects(Rejection.PinNotReleaseAuthorized, () => denied.Bootstrapper.AcquireDescriptorAsync(default));
            Require(denied.Network.Calls == 0 && denied.Launcher.Opens == 0);
            using var allowed = new Rig(pin: HermesDesktopPin.ReviewedStable, descriptor: LiveDescriptor, options: Rig.Fast with { AllowReviewedEvidencePin = true });
            var v2 = await allowed.Bootstrapper.AcquireDescriptorAsync(default);
            Require((await allowed.Bootstrapper.InstallAsync(v2, v2.Prompt.Accept(), default)).Status == InstallStatus.PreviewLaunched && allowed.Launcher.Opens == 1);
        });
        Check("bundle preflight denies caller pins and rejects small substituted content without large downloads", async () =>
        {
            using var rig = new Rig();
            Rejects(Rejection.SizeMismatch, () => rig.Bootstrapper.PreflightBundleAsync(null, default));
            using var forged = new Rig(pin: PinFor(Bytes(DescriptorText()), Body(10, 1)));
            Rejects(Rejection.PinNotReleaseAuthorized, () => forged.Bootstrapper.PreflightBundleAsync(null, default));
            Require(forged.Network.Calls == 0);
            Require(rig.Launcher.Opens == 0 && !Directory.Exists(rig.Root));
            await Task.CompletedTask;
        });
        Check("forged authority is denied before acquisition, even with preview opt-in", async () =>
        {
            using var rig = new Rig(pin: PinFor(Bytes(DescriptorText()), Body(10, 1)));
            Rejects(Rejection.PinNotReleaseAuthorized, () => rig.Bootstrapper.AcquireDescriptorAsync(default));
            Require(rig.Network.Calls == 0 && rig.Launcher.Opens == 0 && !Directory.Exists(rig.Root));
            await Task.CompletedTask;
        });
        Check("registry changes during staging prevent launch", async () =>
        {
            foreach (var owner in new Uri?[] { null, new("https://example.test/foreign.appinstaller"), HermesDesktopPin.ReviewedStable.DescriptorUri })
            {
                using var rig = new Rig();
                var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
                rig.Registry.OnQuery = family =>
                {
                    if (Directory.Exists(rig.Root) && family == rig.Pin.FamilyName && !rig.Registry.Packages.ContainsKey(family)) rig.Registry.Add(rig.Pin, owner: owner);
                };
                var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
                Require(rig.Launcher.Opens == 0);
                Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.UpdateOwnerUnverified, Owner: OwnerStatus.Unverified });
            }
        });
        Check("registry failures before launch and during observation never count as absent", async () =>
        {
            foreach (var afterLaunch in new[] { false, true })
            {
                using var rig = new Rig();
                var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
                rig.Registry.OnQuery = _ =>
                {
                    if (afterLaunch ? rig.Launcher.Opens > 0 : Directory.Exists(rig.Root)) throw new IOException("query unavailable");
                };
                var result = await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default);
                Require(result is { Status: InstallStatus.Blocked, Reason: Rejection.RegistryUnavailable, Package: null });
                Require(rig.Launcher.Opens == (afterLaunch ? 1 : 0));
            }
        });
        Check("missing observed update ownership is blocked rather than reported installed", async () =>
        {
            using var rig = new Rig();
            rig.Launcher.Effect = () => rig.Registry.Add(rig.Pin);
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            Require((await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default)) is { Status: InstallStatus.Blocked, Reason: Rejection.UpdateOwnerUnverified });
        });
        Check("cancellation before acquisition makes no network request", async () =>
        {
            using var rig = new Rig(); using var source = new CancellationTokenSource(); source.Cancel();
            try { await rig.Bootstrapper.AcquireDescriptorAsync(source.Token); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { Require(rig.Network.Calls == 0 && rig.Launcher.Opens == 0); }
        });
        Check("cancellation during the pre-launch recheck prevents launch", async () =>
        {
            using var rig = new Rig(); using var source = new CancellationTokenSource();
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            rig.Registry.OnQuery = _ => { if (Directory.Exists(rig.Root)) source.Cancel(); };
            try { await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), source.Token); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { Require(rig.Launcher.Opens == 0); }
            Directory.Delete(rig.Root, true);
        });
        Check("cancellation during observation does not report installation", async () =>
        {
            using var rig = new Rig(); using var source = new CancellationTokenSource();
            rig.Launcher.Effect = source.Cancel;
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            try { await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), source.Token); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { Require(rig.Launcher.Opens == 1); }
            Directory.Delete(rig.Root, true);
        });
        Check("real shell handoff fails closed without verified handler authority", async () =>
        {
            using var rig = new Rig();
            rig.Bootstrapper = new(rig.Pin, rig.Transport, rig.Registry, new FakeHost(GoodHost), new ShellAppInstallerLauncher(), rig.Root, Rig.Fast);
            var verified = await rig.Bootstrapper.AcquireDescriptorAsync(default);
            Require((await rig.Bootstrapper.InstallAsync(verified, verified.Prompt.Accept(), default)) is { Status: InstallStatus.Blocked, Reason: Rejection.HandlerUnverified });
        });
    }
}
