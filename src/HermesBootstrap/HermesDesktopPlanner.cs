namespace HermesOvms.HermesBootstrap;

public enum PlanKind { AlreadyRegistered, ReadyToAcquire, Blocked, PreviewAlreadyRegistered, PreviewReadyToAcquire }

// Verified is retained for compatibility but never emitted without an audited ownership observation contract.
public enum OwnerStatus { NotApplicable, Unverified, Verified }

public sealed record BootstrapAssessment(PlanKind Kind, Rejection? Reason, RegisteredPackage? Existing, OwnerStatus Owner)
{
    internal static BootstrapAssessment Block(Rejection reason, RegisteredPackage? existing = null) => new(PlanKind.Blocked, reason, existing, OwnerStatus.NotApplicable);
}

public sealed record BootstrapOptions
{
    // Enables only the built-in unsigned development evidence, never production authority.
    public bool AllowReviewedEvidencePin { get; init; }
    // Other Hermes families whose presence blocks a second deployment; the Store package keeps its own update owner.
    public IReadOnlyList<string> ConflictingFamilies { get; init; } = ["NousResearchInc.HermesAgent_sznbd6dv1j3v4"];
    public TimeSpan DescriptorDeadline { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan BundleDeadline { get; init; } = TimeSpan.FromMinutes(45);
    public TimeSpan StallTimeout { get; init; } = TransferLimits.DefaultStall;
    public TimeSpan ObservationTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
}

public sealed class HermesDesktopPlanner(HermesDesktopPin pin, IHostProbe host, IPackageRegistry registry, BootstrapOptions options)
{
    // Read-only: never changes the machine, and never treats an existing registration as something to repair, upgrade or replace.
    public async Task<BootstrapAssessment> AssessAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!ReferenceEquals(pin, HermesDesktopPin.ReviewedStable) || !options.AllowReviewedEvidencePin)
            return BootstrapAssessment.Block(Rejection.PinNotReleaseAuthorized);
        try
        {
            if (HostPolicy.Check(host.Read(), pin) is { } hostReason) return BootstrapAssessment.Block(hostReason);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { return BootstrapAssessment.Block(Rejection.HostUnavailable); }
        try
        {
            foreach (var family in options.ConflictingFamilies.Prepend("NousResearchInc.HermesAgent_sznbd6dv1j3v4").Distinct(StringComparer.Ordinal))
            {
                cancellation.ThrowIfCancellationRequested();
                var conflicts = await registry.FindByFamilyAsync(family, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (conflicts.Count != 0) return BootstrapAssessment.Block(Rejection.StorePackagePresent);
            }
            var existing = await registry.FindByFamilyAsync(pin.FamilyName, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (existing.Count == 0) return new(PlanKind.PreviewReadyToAcquire, null, null, OwnerStatus.NotApplicable);
            if (existing.Count != 1) return BootstrapAssessment.Block(Rejection.DifferentPackageRegistered, existing[0]);
            var match = existing[0];
            if (match.FullName != pin.FullName || match.Name != pin.PackageName || match.Version != pin.PackageVersion ||
                match.Architecture != pin.Architecture || match.PublisherId != PackageIdentity.PublisherId(pin.Publisher))
                return BootstrapAssessment.Block(Rejection.DifferentPackageRegistered, match);
            if (match.IsDevelopmentMode || match.IsFramework || match.IsResourcePackage || match.IsOptional || match.IsBundle)
                return BootstrapAssessment.Block(Rejection.DifferentPackageRegistered, match);
            if (string.Equals(match.SignatureKind, "Store", StringComparison.OrdinalIgnoreCase))
                return BootstrapAssessment.Block(Rejection.StorePackagePresent, match);
            if (!string.Equals(match.SignatureKind, "Developer", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(match.SignatureKind, "Enterprise", StringComparison.OrdinalIgnoreCase))
                return BootstrapAssessment.Block(Rejection.DifferentPackageRegistered, match);
            if (!match.StatusKnown || !match.StatusOk || !string.Equals(match.Status, "Ok", StringComparison.Ordinal))
                return BootstrapAssessment.Block(Rejection.DifferentPackageRegistered, match);
            if (string.IsNullOrWhiteSpace(match.InstallLocation))
                return BootstrapAssessment.Block(Rejection.DifferentPackageRegistered, match);
            return new(PlanKind.Blocked, Rejection.UpdateOwnerUnverified, match, OwnerStatus.Unverified);
        }
        catch (BootstrapException error) { return BootstrapAssessment.Block(error.Reason); }
        catch (Exception error) when (error is not OperationCanceledException)
        { return BootstrapAssessment.Block(Rejection.RegistryUnavailable); }
    }

}
