using HermesOvms.Installer;

internal static partial class Tests
{
    private static readonly Artifact Sample = new("fixture", "1", new Uri("https://example.invalid/artifact?token=seeded-query"), 3,
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");

    private static void ArtifactTests()
    {
        if (OperatingSystem.IsWindows()) { StagingCases(); TransactionCases(); }
        else Check("Windows staging acceptance requires NTFS", () => throw new PlatformNotSupportedException());
        Check("valid HTTP fixture verified and atomically staged on disk", () =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var log = new JsonDiagnostics(TextWriter.Null);
                using var downloader = new ArtifactDownloader(3, TimeSpan.FromSeconds(5), log, transport: new Responses(_ => Body()));
                var final = new ArtifactStager(directory.FullName, downloader, log).StageAsync(Sample, default).GetAwaiter().GetResult();
                Require(File.ReadAllBytes(final).SequenceEqual("abc"u8.ToArray()) && directory.GetFiles().Length == 1);
            }
            finally { directory.Delete(true); }
        });
        Check("HTTP downloader retries transient responses and streams the fixture", () =>
        {
            var transport = new Responses(attempt => attempt == 1 ? new(System.Net.HttpStatusCode.ServiceUnavailable) : Body());
            using var downloader = new ArtifactDownloader(3, TimeSpan.FromSeconds(5), new JsonDiagnostics(TextWriter.Null), transport: transport);
            using var destination = new MemoryStream();
            downloader.DownloadAsync(Sample, destination, default).GetAwaiter().GetResult();
            Require(transport.Count == 2 && destination.ToArray().SequenceEqual("abc"u8.ToArray()));
        });
        Check("stream verifier checks digest and byte count independently", () =>
        {
            bool Verify(Artifact artifact) => new ArtifactVerifier().VerifyAsync(artifact, new MemoryStream("abc"u8.ToArray()), default).GetAwaiter().GetResult();
            Require(Verify(Sample) && !Verify(Sample with { SizeBytes = 2 }) && !Verify(Sample with { SizeBytes = 4 }) && !Verify(Sample with { Sha256 = new string('0', 64) }));
        });
    }

    private static HttpResponseMessage Body() => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent("abc"u8.ToArray()) };

    private sealed class Responses(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int count;
        public int Count => count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
            Task.FromResult(respond(Interlocked.Increment(ref count)));
    }
}