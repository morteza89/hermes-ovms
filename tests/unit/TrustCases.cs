using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HermesOvms.Installer;

internal static partial class Tests
{
    private static readonly DateTimeOffset Epoch = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = Epoch; public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class TestSigner(int bits) : IDisposable
    {
        private readonly RSA key = RSA.Create(bits);
        private X509Certificate2? cert;
        public string Pin => Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
        public CmsSigner Signer(string hash = "2.16.840.1.101.3.4.2.1") => new(SubjectIdentifierType.IssuerAndSerialNumber,
            cert ??= new CertificateRequest("CN=Offline Fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(Epoch.AddDays(-1), Epoch.AddDays(90)), key)
            { IncludeOption = X509IncludeOption.EndCertOnly, DigestAlgorithm = new Oid(hash) };
        public byte[] Sign(byte[] bytes, bool detached = true, string hash = "2.16.840.1.101.3.4.2.1", TestSigner? additional = null)
        {
            var cms = new SignedCms(new ContentInfo(bytes), detached); cms.ComputeSignature(Signer(hash), silent: true);
            if (additional != null) cms.ComputeSignature(additional.Signer(), silent: true);
            return cms.Encode();
        }
        public void Dispose() { cert?.Dispose(); key.Dispose(); }
    }
    private static readonly SourcePolicy RuntimePolicy = new("ovms", "https://example.invalid/ovms.zip", "", "", "x64", "", "", "", "", "", "", "", true, false);
    private static readonly ReleaseTarget Runtime = new("fixture", "1.0.0", 1, 3, Sample.Sha256, RuntimePolicy);
    private static readonly ReleaseDocument Initial = new(1, "kit", "stable", 1, Epoch, Epoch.AddDays(7), [Runtime]);
    private static byte[] Bytes(ReleaseDocument doc) => JsonSerializer.SerializeToUtf8Bytes(doc);
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private sealed class TrustFixture(TestSigner primary) : IDisposable
    {
        public readonly StageFixture Disk = new(TimeSpan.FromSeconds(10));
        public readonly Clock Time = new();
        public readonly Dictionary<string, SourcePolicy> Catalog = new() { [Runtime.Id] = RuntimePolicy };
        public ReleaseDocument Bootstrap = Initial;
        public ReleaseAuthority Authority(SigningWindow[]? windows = null, Action? fault = null) => new(Disk.Directory.FullName, "kit", "stable", Digest(Bytes(Bootstrap)),
            windows ?? [new(primary.Pin, 1, long.MaxValue)], Catalog, Time) { BeforeFloorPublish = fault };
        public ApprovedTarget Accept(ReleaseAuthority authority, ReleaseDocument? doc = null, TestSigner? signer = null)
        {
            var bytes = Bytes(doc ?? Bootstrap); return authority.Accept(bytes, (signer ?? primary).Sign(bytes))[0];
        }
        public void Dispose() => Disk.Dispose();
    }
    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected rejection.");
    }
    private static void TrustCases()
    {
        using var primary = new TestSigner(3072); using var other = new TestSigner(3072);
        void Case(string name, Action<TrustFixture> test) => Check(name, () => { using var fixture = new TrustFixture(primary); test(fixture); });
        Case("T01 authorized detached CMS pins exact public key and target", fixture =>
        {
            var approved = fixture.Accept(fixture.Authority()); Require(approved.Artifact.Sha256 == Sample.Sha256 && approved.Evidence == "kit-reviewed" && fixture.Disk.Directory.GetFiles("floor-*.json").Length == 1);
        });
        Case("T02 detached bytes, signature swaps, attached and missing CMS", fixture =>
        {
            var auth = fixture.Authority(); var bytes = Bytes(Initial); var signature = primary.Sign(bytes);
            Reject(() => auth.Accept([..bytes, 32], signature)); Reject(() => auth.Accept(bytes, primary.Sign(Bytes(Initial with { Sequence = 2 }))));
            foreach (var invalid in new byte[][] { [], signature[..8], primary.Sign(bytes, detached: false), [..signature, 0] }) Reject(() => auth.Accept(bytes, invalid));
            fixture.Disk.Empty();
        });
        Case("T03 unauthorized same-name signer, denied pin, weak key, algorithm and multiple signers", fixture =>
        {
            var bytes = Bytes(Initial); var auth = fixture.Authority(); using var weak = new TestSigner(2048);
            Reject(() => fixture.Accept(auth, signer: other)); Reject(() => fixture.Accept(fixture.Authority([new(primary.Pin, 1, 9, true)])));
            Reject(() => fixture.Accept(fixture.Authority([new(weak.Pin, 1, 9)]), signer: weak));
            Reject(() => auth.Accept(bytes, primary.Sign(bytes, hash: "2.16.840.1.101.3.4.2.2"))); Reject(() => auth.Accept(bytes, primary.Sign(bytes, additional: other)));
            fixture.Disk.Empty();
        });
        Case("T04 signed malformed, ambiguous, wrong audience and oversized inputs", fixture =>
        {
            var auth = fixture.Authority(); fixture.Accept(auth); var next = Initial with { Sequence = 2 }; var json = Encoding.UTF8.GetString(Bytes(next));
            foreach (var prefix in new[] { "\"Schema\":1,", "\"UntrustedKey\":true," })
            { var bytes = Encoding.UTF8.GetBytes("{" + prefix + json[1..]); Reject(() => auth.Accept(bytes, primary.Sign(bytes))); }
            foreach (var doc in new[] { next with { Channel = "beta" }, next with { Product = "else" }, next with { Schema = 2 }, next with { Targets = [Runtime, Runtime] },
                next with { Targets = [Runtime with { Size = 0, Generation = 2 }] }, next with { Targets = [Runtime with { Digest = "bad", Generation = 2 }] }, next with { Targets = [Runtime with { Policy = RuntimePolicy with { Kind = "exe" } }] } }) Reject(() => fixture.Accept(auth, doc));
            fixture.Catalog[Runtime.Id] = RuntimePolicy with { Source = "https://example.invalid/x?token=seeded" };
            Reject(() => fixture.Accept(fixture.Authority(), next with { Targets = [Runtime with { Generation = 2, Policy = fixture.Catalog[Runtime.Id] }] }));
            Reject(() => auth.Accept(new byte[65537], [])); Reject(() => auth.Accept(Bytes(Initial), new byte[32769])); fixture.Accept(auth);
        });
        Case("T05 validity interval, fixed clock and exclusive expiry", fixture =>
        {
            var auth = fixture.Authority(); fixture.Accept(auth);
            foreach (var doc in new[] { Initial with { Issued = Epoch.AddSeconds(1) }, Initial with { Expires = Epoch }, Initial with { Expires = Epoch.AddDays(31) } }) Reject(() => fixture.Accept(auth, doc));
            fixture.Time.Now = Initial.Expires; Reject(() => fixture.Accept(auth));
        });
        Case("T06 exact bootstrap, idempotent replay, equivocation and corrupt floor", fixture =>
        {
            var auth = fixture.Authority(); Reject(() => fixture.Accept(auth, Initial with { Sequence = 2 })); fixture.Accept(auth); fixture.Accept(auth);
            Reject(() => fixture.Accept(auth, Initial with { Expires = Epoch.AddDays(6) }));
            var floor = fixture.Disk.Directory.GetFiles("floor-*.json").Single(); File.WriteAllText(floor.FullName, "{");
            Reject(() => fixture.Accept(fixture.Authority())); Require(File.ReadAllText(floor.FullName) == "{");
        });
        Case("T07 monotonic floor across restart, removal and target downgrade", fixture =>
        {
            fixture.Catalog["companion"] = RuntimePolicy; var auth = fixture.Authority(); fixture.Accept(auth);
            var newer = Runtime with { Version = "2.0.0", Generation = 2 }; fixture.Accept(auth, Initial with { Sequence = 2, Targets = [newer] });
            var restart = fixture.Authority(); Reject(() => fixture.Accept(restart));
            File.WriteAllBytes(Path.Combine(fixture.Disk.Directory.FullName, "fixture.cms"), primary.Sign(Bytes(Initial)));
            LaunchTrustProbe(fixture.Disk.Directory.FullName, "replay", primary.Pin);
            fixture.Accept(restart, Initial with { Sequence = 3, Targets = [Runtime with { Id = "companion" }] });
            foreach (var downgraded in new[] { Runtime, Runtime with { Generation = 3 }, newer with { Digest = new string('0', 64) } })
                Reject(() => fixture.Accept(restart, Initial with { Sequence = 4, Targets = [downgraded] }));
        });
        Case("T08 rotation, concurrent floor acceptance and interrupted publication", fixture =>
        {
            SigningWindow[] windows = [new(primary.Pin, 1, 1), new(other.Pin, 2, 8)]; var auth = fixture.Authority(windows);
            fixture.Accept(auth); var next = Initial with { Sequence = 2 }; Reject(() => fixture.Accept(auth, next));
            try { fixture.Accept(fixture.Authority(windows, () => throw new EndOfStreamException()), next, other); throw new InvalidOperationException(); } catch (EndOfStreamException) { }
            fixture.Accept(auth); fixture.Accept(auth, next, other);
            Parallel.Invoke(() => { try { fixture.Accept(auth, next with { Sequence = 3 }, other); } catch (InvalidDataException) { } }, () => fixture.Accept(auth, next with { Sequence = 4 }, other));
            Reject(() => fixture.Accept(fixture.Authority(windows), next, other)); Reject(() => fixture.Accept(fixture.Authority([new(other.Pin, 2, 8, true)]), next with { Sequence = 5 }, other));
        });
        Case("T09 Hermes synthetic identity and channel policy fail closed", fixture =>
        {
            var policy = RuntimePolicy with { Kind = "hermes-desktop", Publisher = "Fixture", Package = "Fixture.Desktop", Owner = "AppInstaller", DependencySource = "https://example.invalid/dep" };
            var desktop = Runtime with { Version = "1.2.3.4", Policy = policy }; var store = desktop with { Id = "store", Policy = policy with { Kind = "hermes-store", Owner = "Store", Package = "Fixture.Store" } };
            fixture.Catalog[desktop.Id] = policy; fixture.Catalog[store.Id] = store.Policy; fixture.Bootstrap = Initial with { Targets = [desktop, store] };
            var auth = fixture.Authority(); fixture.Accept(auth);
            foreach (var wrong in new[] { policy with { Owner = "Store" }, policy with { Architecture = "arm64" }, policy with { Package = "Fixture.Store" }, policy with { Publisher = "Other" }, policy with { DependencySource = "https://else.invalid" } })
                Reject(() => fixture.Accept(auth, Initial with { Sequence = 2, Targets = [desktop with { Policy = wrong }] }));
            Reject(() => fixture.Accept(auth, Initial with { Sequence = 2, Targets = [desktop with { Version = "1.2" }] }));
        });
        Case("T10 OVMS source and evidence never imply upstream signature", fixture =>
        {
            var auth = fixture.Authority(); Require(fixture.Accept(auth).Evidence == "kit-reviewed");
            foreach (var wrong in new[] { RuntimePolicy with { Source = "https://else.invalid/ovms.zip" }, RuntimePolicy with { Workflow = "signed-inner-exe" }, RuntimePolicy with { Publisher = "checksum-from-mirror" } })
                Reject(() => fixture.Accept(auth, Initial with { Sequence = 2, Targets = [Runtime with { Policy = wrong }] }));
        });
        Case("T11 models require complete pinned data set and reviewed permissions", fixture =>
        {
            var rule = RuntimePolicy with { Kind = "model", Repository = "org/model", Revision = new string('a', 40), Member = "model.xml", License = "fixture-use-only" };
            var graph = Runtime with { Policy = rule, Version = rule.Revision }; var weights = graph with { Id = "weights", Policy = rule with { Member = "model.bin", Source = "https://example.invalid/bin" } };
            fixture.Catalog[graph.Id] = rule; fixture.Catalog[weights.Id] = weights.Policy; fixture.Bootstrap = Initial with { Targets = [graph, weights] };
            var auth = fixture.Authority(); Require(!fixture.Accept(auth).MayRedistribute);
            foreach (var wrong in new[] { rule with { Revision = "main" }, rule with { Revision = new string('b', 40) }, rule with { Member = "loader.py" }, rule with { License = "" }, rule with { MayRedistribute = true } })
                Reject(() => fixture.Accept(auth, Initial with { Sequence = 2, Targets = [graph with { Policy = wrong }, weights] }));
            Reject(() => fixture.Accept(auth, Initial with { Sequence = 2, Targets = [graph] }));
        });
        LeaseCases(Case);
        ProvisioningCases(primary);
    }
}