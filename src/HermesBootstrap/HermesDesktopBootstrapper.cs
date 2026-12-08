using System.Security.Cryptography;
using System.Text;

namespace HermesOvms.HermesBootstrap;

// Facts the GUI must show before asking; Windows App Installer still shows its own authoritative consent.
public sealed record ConsentPrompt(string PackageName, string Publisher, string Version, string SourceHost, long BundleBytes,
    int UpdateCheckHours, PinProvenance Provenance, string Digest)
{
    public InstallConsent Accept() => new(Digest);
}

public sealed record InstallConsent(string PromptDigest);

public sealed class VerifiedDescriptor
{
    internal VerifiedDescriptor(byte[] bytes, AppInstallerDescriptor descriptor, ConsentPrompt prompt) { Bytes = bytes; Descriptor = descriptor; Prompt = prompt; }
    internal byte[] Bytes { get; }
    public AppInstallerDescriptor Descriptor { get; }
    public ConsentPrompt Prompt { get; }
}

// Registration success values are retained but never emitted. PreviewLaunched is not proof of installation or usability.
public enum InstallStatus { AlreadyRegistered, Blocked, Launched, Registered, PreviewAlreadyRegistered, PreviewLaunched, PreviewRegistered }

public sealed record InstallResult(InstallStatus Status, Rejection? Reason, RegisteredPackage? Package, OwnerStatus Owner);

public sealed class HermesDesktopBootstrapper
{
    private readonly HermesDesktopPin pin;
    private readonly IAssetTransport transport;
    private readonly IPackageRegistry registry;
    private readonly IAppInstallerLauncher launcher;
    private readonly HermesDesktopPlanner planner;
    private readonly string stageRoot;
    private readonly BootstrapOptions options;
    private readonly TimeProvider clock;

    public HermesDesktopBootstrapper(HermesDesktopPin pin, IAssetTransport transport, IPackageRegistry registry, IHostProbe host,
        IAppInstallerLauncher launcher, string stageRoot, BootstrapOptions? options = null, TimeProvider? clock = null)
    {
        this.pin = pin; this.transport = transport; this.registry = registry; this.launcher = launcher; this.stageRoot = stageRoot;
        this.options = options ?? new BootstrapOptions(); this.clock = clock ?? TimeProvider.System;
        planner = new(pin, host, registry, this.options);
    }

    public Task<BootstrapAssessment> AssessAsync(CancellationToken cancellation) => planner.AssessAsync(cancellation);

    // Downloads the descriptor from the pinned origin and authenticates it against the pinned digest. Nothing is written to disk.
    public async Task<VerifiedDescriptor> AcquireDescriptorAsync(CancellationToken cancellation)
    {
        RequirePreview(cancellation);
        using var buffer = new MemoryStream((int)pin.DescriptorSize);
        await transport.DownloadAsync(pin.DescriptorUri, new(pin.DescriptorSize, options.DescriptorDeadline, options.StallTimeout), buffer, null, cancellation);
        var bytes = buffer.ToArray();
        cancellation.ThrowIfCancellationRequested();
        var descriptor = AppInstallerDescriptor.Verify(bytes, pin);
        return new(bytes, descriptor, Prompt());
    }

    // Optional and expensive (the full bundle is read and discarded). It shows that the origin currently serves the pinned bytes;
    // it does not bind what the Windows broker later fetches and is not proof of installation.
    public async Task PreflightBundleAsync(IProgress<long>? progress, CancellationToken cancellation)
    {
        RequirePreview(cancellation);
        var result = await transport.DownloadAsync(pin.BundleUri, new(pin.BundleSize, options.BundleDeadline, options.StallTimeout), Stream.Null, progress, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (result.Bytes != pin.BundleSize) throw new BootstrapException(Rejection.SizeMismatch);
        if (!result.Sha256.Equals(pin.BundleSha256, StringComparison.OrdinalIgnoreCase)) throw new BootstrapException(Rejection.BundleDigestMismatch);
    }

    public async Task<InstallResult> InstallAsync(VerifiedDescriptor descriptor, InstallConsent consent, CancellationToken cancellation)
    {
        var assessment = await planner.AssessAsync(cancellation);
        if (assessment.Kind == PlanKind.Blocked) return new(InstallStatus.Blocked, assessment.Reason, assessment.Existing, assessment.Owner);
        if (descriptor is null || consent is null || descriptor.Prompt != Prompt() || consent.PromptDigest != descriptor.Prompt.Digest) return Blocked(Rejection.ConsentMismatch);
        try
        {
            AppInstallerDescriptor.Verify(descriptor.Bytes, pin);
            using var staged = await StagedDescriptor.StageAsync(stageRoot, pin, descriptor.Bytes, cancellation);
            var beforeLaunch = await planner.AssessAsync(cancellation);
            if (beforeLaunch.Kind == PlanKind.Blocked) return new(InstallStatus.Blocked, beforeLaunch.Reason, beforeLaunch.Existing, beforeLaunch.Owner);
            cancellation.ThrowIfCancellationRequested();
            launcher.Open(staged);
            return await ObserveAsync(cancellation);
        }
        catch (BootstrapException error) { return Blocked(error.Reason); }
    }

    // Registration blocks until an audited ownership observation contract exists.
    private async Task<InstallResult> ObserveAsync(CancellationToken cancellation)
    {
        var deadline = clock.GetUtcNow() + options.ObservationTimeout;
        while (true)
        {
            var after = await planner.AssessAsync(cancellation);
            if (after.Kind == PlanKind.Blocked) return new(InstallStatus.Blocked, after.Reason, after.Existing, after.Owner);
            if (clock.GetUtcNow() >= deadline) return new(InstallStatus.PreviewLaunched, null, null, OwnerStatus.NotApplicable);
            await Task.Delay(options.PollInterval, clock, cancellation);
        }
    }

    private static InstallResult Blocked(Rejection reason) => new(InstallStatus.Blocked, reason, null, OwnerStatus.NotApplicable);

    private void RequirePreview(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!ReferenceEquals(pin, HermesDesktopPin.ReviewedStable) || !options.AllowReviewedEvidencePin)
            throw new BootstrapException(Rejection.PinNotReleaseAuthorized);
    }

    private ConsentPrompt Prompt()
    {
        var canonical = string.Join('\n', pin.PackageName, pin.Publisher, pin.PackageVersion, pin.DescriptorUri.AbsoluteUri, pin.DescriptorSha256,
            pin.BundleUri.AbsoluteUri, pin.BundleSize, pin.BundleSha256, pin.UpdateCheckHours, pin.Provenance);
        return new(pin.PackageName, pin.Publisher, pin.PackageVersion.ToString(), pin.Host, pin.BundleSize, pin.UpdateCheckHours, pin.Provenance,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
    }
}
