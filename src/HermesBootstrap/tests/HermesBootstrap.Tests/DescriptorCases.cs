using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void DescriptorCases()
    {
        var bundle = Body(10, 1);
        void Malformed(string name, string text) => Check("descriptor rejects " + name, () =>
        {
            var bytes = Bytes(text);
            Rejects(Rejection.DescriptorMalformed, () => AppInstallerDescriptor.Verify(bytes, PinFor(bytes, bundle)));
        });
        Check("descriptor matching pinned digest and identity accepted", () =>
        {
            var bytes = Bytes(DescriptorText());
            var parsed = AppInstallerDescriptor.Verify(bytes, PinFor(bytes, bundle));
            Require(parsed.BundleName == "NousResearch.HermesBundled" && parsed.UpdateCheckHours == 12 && parsed.BundleUri.AbsoluteUri == BundleUri);
        });
        Malformed("external entity declarations", "<?xml version='1.0'?><!DOCTYPE AppInstaller [<!ENTITY x SYSTEM 'file:///c:/windows/win.ini'>]>" + DescriptorText(prolog: ""));
        Malformed("dependency packages", DescriptorText(rootChildren: "<Dependencies><Package Name='Contoso' Publisher='CN=x' Version='1.0.0.0' Uri='https://hermes-assets.nousresearch.com/x.msix' /></Dependencies>"));
        Malformed("optional packages", DescriptorText(rootChildren: "<OptionalPackages />"));
        Malformed("unknown bundle attribute", DescriptorText(bundleAttributes: " ResourceId='x'"));
        Malformed("update-policy options beyond the pinned interval", DescriptorText(updateAttributes: " ShowPrompt=\"false\""));
        Malformed("forced updates", DescriptorText(update: "<UpdateSettings><OnLaunch HoursBetweenUpdateChecks=\"12\" /><ForceUpdateFromAnyVersion>true</ForceUpdateFromAnyVersion></UpdateSettings>"));
        Malformed("missing update settings", DescriptorText(update: ""));
        Malformed("comments", DescriptorText().Replace("<MainBundle", "<!-- x --><MainBundle"));
        Malformed("wrong schema namespace", DescriptorText(ns: "http://schemas.microsoft.com/appx/appinstaller/2018"));
        Malformed("plain-HTTP bundle", DescriptorText(bundle: BundleUri.Replace("https", "http")));
        Malformed("non-numeric update interval", DescriptorText().Replace("\"12\"", "\"-1\""));
        Malformed("truncated XML", DescriptorText()[..80]);
        Check("descriptor rejects empty and oversized input", () =>
        {
            Rejects(Rejection.DescriptorMalformed, () => AppInstallerDescriptor.Parse([]));
            Rejects(Rejection.DescriptorMalformed, () => AppInstallerDescriptor.Parse(new byte[70000]));
        });
        Check("descriptor with changed bytes, size or pin identity is rejected before trust", () =>
        {
            var bytes = Bytes(DescriptorText());
            var pin = PinFor(bytes, bundle);
            var changed = bytes.ToArray(); changed[^3] ^= 1;
            Rejects(Rejection.DescriptorDigestMismatch, () => AppInstallerDescriptor.Verify(changed, pin));
            Rejects(Rejection.SizeMismatch, () => AppInstallerDescriptor.Verify([.. bytes, (byte)' '], pin));
            // Valid and digest-matching, but not what the pin says it is.
            Rejects(Rejection.DescriptorUnexpected, () => AppInstallerDescriptor.Verify(bytes, PinFor(bytes, bundle, publisher: "CN=Impostor")));
            var otherBundle = Bytes(DescriptorText(bundle: BundleUri.Replace("test", "other")));
            Rejects(Rejection.DescriptorUnexpected, () => AppInstallerDescriptor.Verify(otherBundle, PinFor(otherBundle, bundle)));
            var otherVersion = Bytes(DescriptorText(version: "2026.7000.1.0"));
            Rejects(Rejection.DescriptorUnexpected, () => AppInstallerDescriptor.Verify(otherVersion, PinFor(otherVersion, bundle)));
        });
    }
}
