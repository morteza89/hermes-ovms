using System.Runtime.InteropServices;
using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static int passed, failed, skipped;
    private sealed class SkipException(string why) : Exception(why);
    private static void Check(string name, Action test)
    {
        try { test(); passed++; Console.WriteLine($"PASS {name}"); }
        catch (SkipException skip) { skipped++; Console.WriteLine($"SKIP {name}: {skip.Message}"); }
        catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error.GetType().Name}: {error.Message}"); }
    }
    private static void Check(string name, Func<Task> test) => Check(name, () => test().GetAwaiter().GetResult());

    private static int Main(string[] args)
    {
        // Read-only live query of the current user's registrations; changes nothing.
        if (args is ["--registry-smoke"])
        {
            var pin = HermesDesktopPin.ReviewedStable;
            foreach (var family in new[] { pin.FamilyName, "NousResearchInc.HermesAgent_sznbd6dv1j3v4" })
            {
                var found = new Win32PackageRegistry().FindByFamilyAsync(family, default).GetAwaiter().GetResult();
                Console.WriteLine($"{family}: {found.Count} registered");
                foreach (var package in found)
                {
                    Console.WriteLine($"  fullName={package.FullName}");
                    Console.WriteLine($"  signature={package.SignatureKind} statusOk={package.StatusOk} status={package.Status}");
                    Console.WriteLine($"  install={package.InstallLocation ?? "<none>"}");
                    Console.WriteLine($"  owner={package.UpdateDescriptorUri?.AbsoluteUri ?? "<none>"}");
                }
            }
            var assessment = new HermesDesktopPlanner(pin, new WindowsHostProbe(), new Win32PackageRegistry(), new BootstrapOptions { AllowReviewedEvidencePin = true }).AssessAsync(default).GetAwaiter().GetResult();
            Console.WriteLine($"assessment: {assessment.Kind} {assessment.Reason} owner={assessment.Owner}");
            return 0;
        }
        if (args is ["--authority-tests"])
        {
            AuthorityCases();
            Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
            return failed == 0 ? 0 : 1;
        }
        if (args is ["--registry-tests"])
        {
            RegistrySecurityCases();
            WinRtRegistryCases();
            Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
            return failed == 0 ? 0 : 1;
        }
        if (args is ["--stage-tests"])
        {
            StageCases();
            Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
            return failed == 0 ? 0 : 1;
        }
        // Downloads the real pinned bundle into a private directory under root, verifies it, prints evidence and deletes it. Never deploys.
        if (args is ["--live-bundle-verify", var root])
        {
            var pin = HermesDesktopPin.ReviewedStable;
            using var transport = new HttpsAssetTransport(pin.Host);
            long reported = 0;
            var progress = new Progress<long>(bytes => { if (bytes - reported >= 512L << 20 || bytes == pin.BundleSize) { reported = bytes; Console.WriteLine($"downloaded {bytes}"); } });
            try
            {
                using var staged = StagedBundle.StageAsync(root, pin, transport, TimeSpan.FromHours(3), progress, default).GetAwaiter().GetResult();
                var evidence = staged.Evidence;
                Console.WriteLine($"bytes={evidence.Bytes} sha256={evidence.Sha256}");
                Console.WriteLine($"signer={evidence.SignerSubject} thumbprint={evidence.SignerThumbprint}");
                Console.WriteLine($"manifest={evidence.ManifestName} {evidence.ManifestVersion} {evidence.ManifestPublisher}");
                Console.WriteLine($"held={staged.Path} writable={CanOpenForWrite(staged.Path)}");
            }
            catch (BootstrapException error) { Console.WriteLine($"rejected: {error.Reason}"); return 1; }
            Console.WriteLine($"remaining entries under root: {Directory.GetFileSystemEntries(root).Length}");
            return 0;
        }
        if (args is ["--bundle-tests"])
        {
            BundleCases();
            Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
            return failed == 0 ? 0 : 1;
        }
        if (args is ["--bootstrap-tests"])
        {
            BootstrapperCases();
            Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
            return failed == 0 ? 0 : 1;
        }
        if (args.Length != 0) return 2;
        AuthorityCases();
        RegistrySecurityCases();
        WinRtRegistryCases();
        PinCases();
        DescriptorCases();
        TransportCases();
        PlannerCases();
        StageCases();
        BootstrapperCases();
        BundleCases();
        Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped");
        return failed == 0 ? 0 : 1;
    }

    private static bool CanOpenForWrite(string path)
    {
        try { new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose(); return true; }
        catch (IOException) { return false; }
    }
}
