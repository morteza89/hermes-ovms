using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void PinCases()
    {
        var live = HermesDesktopPin.ReviewedStable;
        Check("reviewed pin derives the family and full name already used by the integration profile", () =>
        {
            Require(live.FamilyName == "NousResearch.HermesBundled_e60prshbsznhj");
            Require(live.FullName == "NousResearch.HermesBundled_2026.6864.2132.0_x64__e60prshbsznhj");
            Require(PackageIdentity.PublisherId(Publisher) == "e60prshbsznhj");
        });
        Check("reviewed pin is development evidence, not release-authorized", () => Require(live.Provenance == PinProvenance.ReviewedEvidenceUnsigned));
        Check("reviewed pin digest matches the observed 592-byte descriptor", () =>
        {
            Require(LiveDescriptor.Length == 592 && Hash(LiveDescriptor) == live.DescriptorSha256);
            AppInstallerDescriptor.Verify(LiveDescriptor, live);
        });
        string D = SelfUri, B = BundleUri, H = new string('A', 64);
        HermesDesktopPin Make(string? descriptor = null, string? bundle = null, string version = Version, string arch = "x64", long dSize = 592, string? dHash = null,
            long bSize = 1000, string? bHash = null, int hours = 12, int build = 22621, PinProvenance provenance = PinProvenance.ReleaseAuthority, string publisher = Publisher) =>
            HermesDesktopPin.Create("NousResearch.HermesBundled", publisher, version, arch, descriptor ?? D, dSize, dHash ?? H, bundle ?? B, bSize, bHash ?? H, hours, build, provenance);
        Check("valid pin accepted", () => Make());
        Check("pin rejects non-HTTPS, credentials, query, fragment, port and mixed hosts", () =>
        {
            Rejects(Rejection.InvalidPin, () => Make(descriptor: D.Replace("https", "http")));
            Rejects(Rejection.InvalidPin, () => Make(bundle: B.Replace("https://", "https://user:pw@")));
            Rejects(Rejection.InvalidPin, () => Make(bundle: B + "?sig=abc"));
            Rejects(Rejection.InvalidPin, () => Make(descriptor: D + "#x"));
            Rejects(Rejection.InvalidPin, () => Make(descriptor: D.Replace(".com/", ".com:8443/")));
            Rejects(Rejection.InvalidPin, () => Make(bundle: B.Replace("hermes-assets.nousresearch.com", "objects.example.net")));
        });
        Check("pin rejects bad architecture, version, digest, sizes, interval, floor, provenance and publisher", () =>
        {
            Rejects(Rejection.InvalidPin, () => Make(arch: "arm64"));
            Rejects(Rejection.InvalidPin, () => Make(version: "2026.6864.2132"));
            Rejects(Rejection.InvalidPin, () => Make(version: "2026.06864.2132.0"));
            Rejects(Rejection.InvalidPin, () => Make(dHash: "ABC"));
            Rejects(Rejection.InvalidPin, () => Make(bHash: new string('Z', 64)));
            Rejects(Rejection.InvalidPin, () => Make(dSize: 70000));
            Rejects(Rejection.InvalidPin, () => Make(bSize: 0));
            Rejects(Rejection.InvalidPin, () => Make(bSize: HermesDesktopPin.MaximumBundleBytes + 1));
            Rejects(Rejection.InvalidPin, () => Make(hours: 1000));
            Rejects(Rejection.InvalidPin, () => Make(build: 19045));
            Rejects(Rejection.InvalidPin, () => Make(provenance: (PinProvenance)9));
            Rejects(Rejection.InvalidPin, () => Make(publisher: ""));
        });
    }
}
