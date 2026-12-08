using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    internal const string Host = "hermes-assets.nousresearch.com";
    internal const string Publisher = "CN=Nous Research Inc., O=Nous Research Inc., L=Austin, S=Texas, C=US";
    internal const string SelfUri = "https://hermes-assets.nousresearch.com/releases/win32/stable/stable.appinstaller";
    internal const string BundleUri = "https://hermes-assets.nousresearch.com/releases/tag/test/HermesBundled-2026.6864.2132.0-win.msixbundle";
    internal const string Ns = "http://schemas.microsoft.com/appx/appinstaller/2017/2";
    internal const string Version = "2026.6864.2132.0";

    // Byte-for-byte the live stable descriptor observed 2026-12-04.
    internal static readonly byte[] LiveDescriptor = Encoding.UTF8.GetBytes(DescriptorText(
        prolog: "<?xml version='1.0' encoding='utf-8'?>\n",
        bundle: "https://hermes-assets.nousresearch.com/releases/tag/rc.3-v0.22.0/HermesBundled-2026.6864.2132.0-win.msixbundle"));

    internal static string DescriptorText(string self = SelfUri, string bundle = BundleUri, string version = Version, string publisher = Publisher,
        string bundleAttributes = "", string rootChildren = "", string updateAttributes = "", string ns = Ns, string prolog = "<?xml version='1.0' encoding='utf-8'?>",
        string update = "<UpdateSettings><OnLaunch HoursBetweenUpdateChecks=\"12\"{U} /></UpdateSettings>") =>
        $"{prolog}<AppInstaller xmlns=\"{ns}\" Uri=\"{self}\" Version=\"{version}\"><MainBundle Name=\"NousResearch.HermesBundled\" Publisher=\"{publisher}\" Version=\"{version}\" Uri=\"{bundle}\"{bundleAttributes} />{rootChildren}{update.Replace("{U}", updateAttributes)}</AppInstaller>";

    internal static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static byte[] Body(int size, byte seed) => Enumerable.Range(0, size).Select(i => (byte)(i * 7 + seed)).ToArray();

    internal static HermesDesktopPin PinFor(byte[] descriptor, byte[] bundle, PinProvenance provenance = PinProvenance.ReleaseAuthority, string publisher = Publisher) =>
        HermesDesktopPin.Create("NousResearch.HermesBundled", publisher, Version, "x64", SelfUri, descriptor.Length, Hash(descriptor),
            BundleUri, bundle.Length, Hash(bundle), 12, 22621, provenance);

    internal static readonly HostFacts GoodHost = new(true, 26100, Architecture.X64, Architecture.X64, false);

    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Requirement failed."); }

    private static void Rejects(Rejection expected, Action action)
    {
        try { action(); }
        catch (BootstrapException error) when (error.Reason == expected) { return; }
        catch (BootstrapException error) { throw new InvalidOperationException($"Expected {expected} but got {error.Reason}."); }
        throw new InvalidOperationException($"Expected {expected} but nothing was thrown.");
    }

    private static void Rejects(Rejection expected, Func<Task> action) => Rejects(expected, () => action().GetAwaiter().GetResult());

    internal sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        public HttpRequestMessage? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Calls++; Last = request;
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    internal static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    // A stream with no length that stops delivering after its prefix, to exercise stall handling and unknown content length.
    internal sealed class SlowStream(byte[] prefix, bool hang) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (position < prefix.Length)
            {
                int count = Math.Min(buffer.Length, prefix.Length - position);
                prefix.AsMemory(position, count).CopyTo(buffer);
                position += count;
                return count;
            }
            if (hang) await Task.Delay(Timeout.Infinite, cancellation);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class FakeRegistry : IPackageRegistry
    {
        public Dictionary<string, List<RegisteredPackage>> Packages = new();
        public int Queries;
        public Action<string>? OnQuery;
        public Task<IReadOnlyList<RegisteredPackage>> FindByFamilyAsync(string familyName, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Queries++;
            OnQuery?.Invoke(familyName);
            return Task.FromResult<IReadOnlyList<RegisteredPackage>>(Packages.TryGetValue(familyName, out var list) ? list.ToArray() : []);
        }
        public void Add(HermesDesktopPin pin, string? version = null, string architecture = "x64", Uri? owner = null,
            Uri? policyUpdate = null, Uri? policyRepair = null, int? policyUpdateCheckHours = null, string? installLocation = "C:\\Program Files\\WindowsApps\\Hermes",
            string signatureKind = "Developer", bool statusOk = true, string status = "Ok", bool statusKnown = true,
            bool isDevelopmentMode = false, bool isFramework = false, bool isResourcePackage = false, bool isOptional = false,
            bool isBundle = false, bool ownershipPolicyKnown = false)
        {
            var parsed = System.Version.Parse(version ?? pin.PackageVersion.ToString());
            var full = PackageIdentity.FullName(pin.PackageName, parsed, architecture, pin.Publisher);
            Packages.TryAdd(pin.FamilyName, []);
            var source = owner;
            var update = policyUpdate;
            var repair = policyRepair;
            var hours = policyUpdateCheckHours;
            Packages[pin.FamilyName].Add(new(full, pin.PackageName, parsed, architecture, PackageIdentity.PublisherId(pin.Publisher),
                installLocation, source, source, update, repair, hours, signatureKind, statusOk, status, statusKnown,
                isDevelopmentMode, isFramework, isResourcePackage, isOptional, isBundle, ownershipPolicyKnown));
        }
    }

    internal sealed class FakeHost(HostFacts facts) : IHostProbe { public HostFacts Read() => facts; }

    internal sealed class FakeLauncher : IAppInstallerLauncher
    {
        public int Opens;
        public string? Path;
        public byte[]? Content;
        public Action? Effect;
        public bool Fail;
        public void Open(StagedDescriptor descriptor)
        {
            Opens++; Path = descriptor.Path; Content = File.ReadAllBytes(descriptor.Path);
            if (Fail) throw new BootstrapException(Rejection.LauncherFailed);
            Effect?.Invoke();
        }
    }

    private sealed class Rig : IDisposable
    {
        public readonly byte[] DescriptorBytes, BundleBytes;
        public readonly HermesDesktopPin Pin;
        public readonly FakeRegistry Registry = new();
        public readonly FakeLauncher Launcher = new();
        public readonly string Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hermes-bootstrap-tests-" + Guid.NewGuid().ToString("N"));
        public readonly Stub Network;
        public readonly HttpsAssetTransport Transport;
        public HermesDesktopBootstrapper Bootstrapper;
        public byte[] ServedDescriptor, ServedBundle;
        public static readonly BootstrapOptions Fast = new() { PollInterval = TimeSpan.FromMilliseconds(10), ObservationTimeout = TimeSpan.FromMilliseconds(200), AllowReviewedEvidencePin = true };

        public Rig(HostFacts? host = null, HermesDesktopPin? pin = null, byte[]? descriptor = null, BootstrapOptions? options = null)
        {
            BundleBytes = Body(2048, 3);
            DescriptorBytes = descriptor ?? LiveDescriptor;
            Pin = pin ?? HermesDesktopPin.ReviewedStable;
            ServedDescriptor = DescriptorBytes; ServedBundle = BundleBytes;
            Network = new Stub(request => Ok(request.RequestUri!.AbsoluteUri == Pin.DescriptorUri.AbsoluteUri ? ServedDescriptor : ServedBundle));
            Transport = new HttpsAssetTransport(Host, Network);
            Bootstrapper = new(Pin, Transport, Registry, new FakeHost(host ?? GoodHost), Launcher, Root, options ?? Fast);
        }

        public void Dispose()
        {
            Transport.Dispose();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (IOException) { }
        }
    }
}
