using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void AuthorityCases()
    {
        Check("caller authority and preview switch cannot authorize arbitrary pins", () =>
        {
            foreach (var provenance in Enum.GetValues<PinProvenance>())
            {
                var pin = PinFor(Bytes(DescriptorText()), Body(10, 1), provenance);
                var registry = new FakeRegistry();
                Require(Assess(pin, registry, allowReviewed: true).Reason == Rejection.PinNotReleaseAuthorized);
                Require(registry.Queries == 0);
            }
        });
        Check("cloned development evidence with forged release authority is denied", () =>
        {
            var pin = HermesDesktopPin.ReviewedStable;
            var forged = HermesDesktopPin.Create(pin.PackageName, pin.Publisher, pin.PackageVersion.ToString(), pin.Architecture,
                pin.DescriptorUri.AbsoluteUri, pin.DescriptorSize, pin.DescriptorSha256,
                pin.BundleUri.AbsoluteUri, pin.BundleSize, pin.BundleSha256,
                pin.UpdateCheckHours, pin.MinimumWindowsBuild, PinProvenance.ReleaseAuthority);
            Require(Assess(forged, new(), allowReviewed: true).Reason == Rejection.PinNotReleaseAuthorized);
            Require(Assess(pin, new(), allowReviewed: false).Reason == Rejection.PinNotReleaseAuthorized);
            Require(Assess(pin, new(), allowReviewed: true).Kind == PlanKind.PreviewReadyToAcquire);
        });
    }
}