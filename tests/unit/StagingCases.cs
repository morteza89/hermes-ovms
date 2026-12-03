using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using HermesOvms.Installer;

internal static partial class Tests
{
    [SupportedOSPlatform("windows")]
    private sealed class StageFixture : IDisposable
    {
        public readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory();
        public readonly StringWriter Output = new();
        public readonly Responses Transport;
        public Func<int, HttpResponseMessage> Respond = _ => Body();
        public readonly ArtifactDownloader Downloader;
        public readonly ArtifactStager Stager;
        public string Final => Path.Combine(Directory.FullName, $"kit-fixture-{Sample.Sha256}.blob");
        public StageFixture(TimeSpan timeout)
        {
            Transport = new Responses(attempt => Respond(attempt));
            var log = new JsonDiagnostics(TextWriter.Synchronized(Output));
            Downloader = new ArtifactDownloader(1024, timeout, log, attempts: 2, transport: Transport);
            Stager = new(Directory.FullName, Downloader, log);
        }
        public Task<string> Stage(Artifact? artifact = null, CancellationToken token = default) => Stager.StageAsync(artifact ?? Sample, token);
        public void Empty() => Require(Directory.GetFileSystemInfos().Length == 0);
        public void Dispose() { Downloader.Dispose(); Directory.Delete(true); Output.Dispose(); }
    }

    private static async Task<TError> Fails<TError>(Func<Task> operation) where TError : Exception
    {
        try { await operation(); } catch (TError expected) { return expected; }
        throw new InvalidOperationException("Expected failure did not occur.");
    }

    private sealed class Chunks(Func<int, CancellationToken, Task<byte[]>> next) : Stream
    {
        private int reads;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var bytes = await next(++reads, token);
            bytes.AsMemory().CopyTo(buffer);
            return bytes.Length;
        }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage StreamBody(Func<int, CancellationToken, Task<byte[]>> next) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new Chunks(next)) };

    [SupportedOSPlatform("windows")]
    private static void StagingCases()
    {
        static void Case(string name, Func<StageFixture, Task> test, int timeoutMs = 10000) => Check(name, () =>
        {
            using var fixture = new StageFixture(TimeSpan.FromMilliseconds(timeoutMs));
            test(fixture).GetAwaiter().GetResult();
        });
        Case("wrong digest never promoted", async fixture =>
        {
            await Fails<InvalidDataException>(() => fixture.Stage(Sample with { Sha256 = new string('0', 64) }));
            fixture.Empty();
        });
        Case("truncated unknown-length body rejected", async fixture =>
        {
            fixture.Respond = _ => StreamBody((read, _) => Task.FromResult(read == 1 ? "ab"u8.ToArray() : []));
            await Fails<InvalidDataException>(() => fixture.Stage());
            fixture.Empty();
        });
        Case("permanent HTTP error not retried", async fixture =>
        {
            fixture.Respond = _ => new(HttpStatusCode.NotFound);
            Require((await Fails<HttpRequestException>(() => fixture.Stage())).StatusCode == HttpStatusCode.NotFound && fixture.Transport.Count == 1);
            fixture.Empty();
        });
        Case("transient retry limit reported", async fixture =>
        {
            fixture.Respond = _ => new(HttpStatusCode.TooManyRequests);
            Require((await Fails<HttpRequestException>(() => fixture.Stage())).Message.Contains("exhausted") && fixture.Transport.Count == 2);
            fixture.Empty();
        });
        Case("mid-body network failure restarts with empty output", async fixture =>
        {
            fixture.Respond = attempt => attempt == 1 ? StreamBody((read, _) => read == 1 ? Task.FromResult("x"u8.ToArray()) : throw new IOException()) : Body();
            Require((await File.ReadAllBytesAsync(await fixture.Stage())).SequenceEqual("abc"u8.ToArray()) && fixture.Transport.Count == 2);
        });
        Case("cancellation after partial write cleans staging and allows retry", async fixture =>
        {
            using var cancellation = new CancellationTokenSource();
            fixture.Respond = _ => StreamBody((read, token) =>
            {
                if (read == 1) return Task.FromResult("a"u8.ToArray());
                cancellation.Cancel(); token.ThrowIfCancellationRequested(); return Task.FromResult(Array.Empty<byte>());
            });
            await Fails<OperationCanceledException>(() => fixture.Stage(token: cancellation.Token));
            fixture.Empty();
            fixture.Respond = _ => Body();
            Require(File.Exists(await fixture.Stage()));
        });
        Case("deadline covers stalled response body", async fixture =>
        {
            fixture.Respond = _ => StreamBody(async (read, token) =>
            {
                if (read == 1) return "a"u8.ToArray();
                await Task.Delay(Timeout.Infinite, token); return [];
            });
            await Fails<TimeoutException>(() => fixture.Stage());
            fixture.Empty();
        }, timeoutMs: 300);
        Case("unowned destination preserved", async fixture =>
        {
            await File.WriteAllTextAsync(fixture.Final, "xyz");
            await Fails<InvalidDataException>(() => fixture.Stage());
            Require(await File.ReadAllTextAsync(fixture.Final) == "xyz" && fixture.Transport.Count == 0);
        });
        Case("unsafe identifiers and noncanonical roots rejected before HTTP", async fixture =>
        {
            foreach (var id in new[] { "../escape", @"..\escape", @"C:\absolute", "x:stream", "file. ", "x/y", "" })
                await Fails<InvalidDataException>(() => fixture.Stage(Sample with { Id = id }));
            foreach (var root in new[] { "relative", fixture.Directory.FullName + @"\..", @"\\server\share", fixture.Directory.FullName + ":stream" })
                await Fails<InvalidDataException>(() => new ArtifactStager(root, fixture.Downloader, new JsonDiagnostics(TextWriter.Null)).StageAsync(Sample, default));
            Require(fixture.Transport.Count == 0); fixture.Empty();
        });
        Case("junction ancestor rejected without touching target", async fixture =>
        {
            var target = fixture.Directory.CreateSubdirectory("target").CreateSubdirectory("nested");
            var link = Path.Combine(fixture.Directory.FullName, "alias");
            var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J alias target")
                { WorkingDirectory = fixture.Directory.FullName, UseShellExecute = false, RedirectStandardOutput = true };
            using var process = Process.Start(command)!;
            await process.WaitForExitAsync(); Require(process.ExitCode == 0);
            try
            {
                await Fails<IOException>(() => new ArtifactStager(Path.Combine(link, "nested"), fixture.Downloader, new JsonDiagnostics(TextWriter.Null)).StageAsync(Sample, default));
                Require(target.GetFileSystemInfos().Length == 0 && fixture.Transport.Count == 0);
            }
            finally { Directory.Delete(link); }
        });
        Case("existing verified content rehashed and reused without HTTP", async fixture =>
        {
            var path = await fixture.Stage();
            Require(await fixture.Stage() == path && fixture.Transport.Count == 1);
            await File.WriteAllTextAsync(path, "abd");
            await Fails<InvalidDataException>(() => fixture.Stage());
            Require(fixture.Transport.Count == 1);
        });
        Case("writable-by-others storage rejected before HTTP", async fixture =>
        {
            var original = fixture.Directory.GetAccessControl();
            var writable = fixture.Directory.GetAccessControl();
            writable.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Write, AccessControlType.Allow));
            fixture.Directory.SetAccessControl(writable);
            try
            {
                await Fails<UnauthorizedAccessException>(() => fixture.Stage());
                Require(fixture.Transport.Count == 0); fixture.Empty();
            }
            finally { fixture.Directory.SetAccessControl(original); }
        });
        Case("crash remnant ignored and not deleted on retry", async fixture =>
        {
            var stale = Path.Combine(fixture.Directory.FullName, "stage-00000000000000000000000000000000.part");
            await File.WriteAllTextAsync(stale, "partial");
            Require(await File.ReadAllTextAsync(await fixture.Stage()) == "abc" && await File.ReadAllTextAsync(stale) == "partial");
        });
        Case("overlapping transfers publish one verified artifact", async fixture =>
        {
            var bothReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int entered = 0;
            fixture.Respond = _ => StreamBody(async (read, token) =>
            {
                if (read != 1) return [];
                if (Interlocked.Increment(ref entered) == 2) bothReading.TrySetResult();
                await bothReading.Task.WaitAsync(token); return "abc"u8.ToArray();
            });
            var paths = await Task.WhenAll(fixture.Stage(), fixture.Stage());
            Require(paths[0] == paths[1] && fixture.Directory.GetFiles().Length == 1 && await File.ReadAllTextAsync(paths[0]) == "abc");
        });
        Case("diagnostics omit query, credentials, exception and payload", async fixture =>
        {
            fixture.Respond = _ => throw new HttpRequestException("seeded-password seeded-payload");
            await Fails<HttpRequestException>(() => fixture.Stage());
            Require(fixture.Output.ToString().Trim() == "{\"eventId\":\"StageFailed\",\"success\":false,\"category\":\"other\"}");
        });
        Case("redirects and insecure initial URLs rejected", async fixture =>
        {
            foreach (var location in new[] { "http://example.invalid/plain", "https://elsewhere.invalid/file", "https://example.invalid/same" })
            {
                fixture.Respond = _ => new(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri(location) } };
                Require((await Fails<HttpRequestException>(() => fixture.Stage())).StatusCode == HttpStatusCode.TemporaryRedirect);
            }
            await Fails<InvalidDataException>(() => fixture.Stage(Sample with { Url = new Uri("http://example.invalid/start") }));
            Require(fixture.Transport.Count == 3); fixture.Empty();
        });
        Case("oversize rejected before HTTP or at first excess chunk", async fixture =>
        {
            await Fails<InvalidDataException>(() => fixture.Stage(Sample with { SizeBytes = 1025 }));
            Require(fixture.Transport.Count == 0);
            fixture.Respond = _ => StreamBody((read, _) => Task.FromResult(read switch { 1 => new byte[1024], 2 => new byte[1], _ => throw new InvalidOperationException() }));
            await Fails<InvalidDataException>(() => fixture.Stage(Sample with { SizeBytes = 1024 }));
            fixture.Empty();
        });
        Case("script-named fixture stored as inert bytes only", async fixture =>
        {
            var marker = Path.Combine(fixture.Directory.FullName, "executed");
            var bytes = Encoding.ASCII.GetBytes($"@echo off\r\necho ran > \"{marker}\"\r\n");
            fixture.Respond = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            var final = await fixture.Stage(Sample with { Url = new Uri("https://example.invalid/fixture.cmd"), SizeBytes = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
            Require(Path.GetExtension(final) == ".blob" && !File.Exists(marker) && fixture.Directory.GetFiles().Length == 1 && (await File.ReadAllBytesAsync(final)).SequenceEqual(bytes));
        });
    }
}