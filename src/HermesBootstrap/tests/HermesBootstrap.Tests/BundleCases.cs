using System.IO.Compression;
using HermesOvms.HermesBootstrap;
using Deployment = Windows.Management.Deployment;

internal static partial class Tests
{
    private static void BundleCases()
    {
        var descriptor = Bytes(DescriptorText());
        string NewRoot() => Path.Combine(Path.GetTempPath(), "hermes-bundle-tests-" + Guid.NewGuid().ToString("N"));
        static byte[] Zip(string manifest)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var writer = new StreamWriter(zip.CreateEntry("AppxMetadata/AppxBundleManifest.xml").Open())) writer.Write(manifest);
            return buffer.ToArray();
        }
        static string Manifest(string publisher = Publisher, string version = Version) =>
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Bundle xmlns=\"http://schemas.microsoft.com/appx/2013/bundle\" SchemaVersion=\"5.0\"><Identity Name=\"NousResearch.HermesBundled\" Publisher=\"{publisher}\" Version=\"{version}\" /></Bundle>";
        async Task Stages(Rejection expected, byte[] served, HermesDesktopPin pin, long free = long.MaxValue)
        {
            var root = NewRoot();
            CreatePrivateDirectory(root);
            try
            {
                using var transport = new HttpsAssetTransport(Host, new Stub(_ => Ok(served)));
                Rejects(expected, () => StagedBundle.StageAsync(root, pin, transport, TimeSpan.FromMinutes(1), null, _ => free, default));
                Require(Directory.GetFileSystemEntries(root).Length == 0);
                await Task.CompletedTask;
            }
            finally { Directory.Delete(root, true); }
        }

        Check("the 19041 projection exposes AddPackageByUriAsync(Uri, AddPackageOptions) and no RequestAddPackageByUriAsync or digest option", () =>
        {
            // Compile-time binding only; never invoked.
            Func<Deployment.PackageManager, Uri, Deployment.AddPackageOptions, Windows.Foundation.IAsyncOperationWithProgress<Deployment.DeploymentResult, Deployment.DeploymentProgress>> add =
                (manager, uri, options) => manager.AddPackageByUriAsync(uri, options);
            Require(add.Method.ReturnType.Name.StartsWith("IAsyncOperationWithProgress"));
            Require(typeof(Deployment.PackageManager).GetMethod("RequestAddPackageByUriAsync") is null);
            Require(typeof(Deployment.AddPackageOptions).GetProperty("ExpectedDigests") is null);
            Require(typeof(Deployment.AddPackageOptions).GetProperties().All(property => !property.Name.Contains("AppInstaller")));
        });
        Check("insufficient disk is refused before any download", () =>
            Stages(Rejection.InsufficientDisk, Zip(Manifest()), PinFor(descriptor, Zip(Manifest())), free: Zip(Manifest()).Length));
        Check("served bytes that differ from the pinned digest are refused and removed", () =>
        {
            var expected = Zip(Manifest());
            var served = (byte[])expected.Clone(); served[^1] ^= 1;
            return Stages(Rejection.BundleDigestMismatch, served, PinFor(descriptor, expected));
        });
        Check("a pinned non-bundle file is refused at the manifest check", () => Stages(Rejection.BundleManifestMismatch, Body(64, 3), PinFor(descriptor, Body(64, 3))));
        Check("a bundle manifest naming another publisher is refused", () =>
        {
            var bytes = Zip(Manifest(publisher: "CN=Someone Else"));
            return Stages(Rejection.BundleManifestMismatch, bytes, PinFor(descriptor, bytes));
        });
        Check("an unsigned bundle with the pinned identity is refused by Authenticode verification", () =>
        {
            var bytes = Zip(Manifest());
            return Stages(Rejection.SignatureUntrusted, bytes, PinFor(descriptor, bytes));
        });
    }
}
