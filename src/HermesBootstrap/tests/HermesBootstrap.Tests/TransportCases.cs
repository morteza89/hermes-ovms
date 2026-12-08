using System.Net;
using System.Net.Http.Headers;
using HermesOvms.HermesBootstrap;

internal static partial class Tests
{
    private static void TransportCases()
    {
        var body = Body(200_000, 9);
        var uri = new Uri(BundleUri);
        TransferLimits Limits(long? size = null, int deadlineMs = 5000, int stallMs = 5000) => new(size ?? body.Length, TimeSpan.FromMilliseconds(deadlineMs), TimeSpan.FromMilliseconds(stallMs));
        async Task<TransferResult> Run(HttpMessageHandler handler, Uri? target = null, TransferLimits? limits = null, Stream? destination = null, IProgress<long>? progress = null, CancellationToken token = default)
        {
            using var transport = new HttpsAssetTransport(Host, handler);
            return await transport.DownloadAsync(target ?? uri, limits ?? Limits(), destination ?? Stream.Null, progress, token);
        }
        Check("download streams, counts and hashes exactly the pinned bytes", async () =>
        {
            using var sink = new MemoryStream(); long last = 0;
            var stub = new Stub(_ => Ok(body));
            var result = await Run(stub, destination: sink, progress: new SyncProgress(v => last = v));
            Require(result.Bytes == body.Length && result.Sha256 == Hash(body) && sink.ToArray().SequenceEqual(body));
            Require(stub.Last!.Headers.AcceptEncoding.Single().Value == "identity" && stub.Last.Method == HttpMethod.Get);
            Require(last == body.Length);
        });
        Check("non-HTTPS, other host, credentials, query, port and relative URIs never reach the network", async () =>
        {
            var stub = new Stub(_ => Ok(body));
            foreach (var bad in new[] { BundleUri.Replace("https", "http"), BundleUri + "?token=1", BundleUri.Replace(".com/", ".com:8443/"), BundleUri.Replace("https://", "https://u:p@"), BundleUri + "#f" })
                Rejects(Rejection.InsecureUri, () => Run(stub, new Uri(bad)));
            Rejects(Rejection.UntrustedHost, () => Run(stub, new Uri("https://hermes-assets.nousresearch.com.evil.example/x")));
            Rejects(Rejection.UntrustedHost, () => Run(stub, new Uri("https://other.example/x")));
            Rejects(Rejection.InsecureUri, () => Run(stub, new Uri("/relative", UriKind.Relative)));
            Require(stub.Calls == 0);
            await Task.CompletedTask;
        });
        Check("redirects are refused, not followed", () =>
        {
            Rejects(Rejection.RedirectRefused, () => Run(new Stub(_ => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://other.example/x") } })));
            var moved = new Stub(request => { var r = Ok(body); r.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://hermes-assets.nousresearch.com/elsewhere"); return r; });
            Rejects(Rejection.RedirectRefused, () => Run(moved));
        });
        Check("non-200 statuses and partial content are rejected", () =>
        {
            foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.PartialContent, HttpStatusCode.Forbidden, HttpStatusCode.NoContent })
                Rejects(Rejection.HttpStatusRejected, () => Run(new Stub(_ => new(status) { Content = new ByteArrayContent(body) })));
        });
        Check("content encodings and declared length mismatches are rejected", () =>
        {
            Rejects(Rejection.UnexpectedEncoding, () => Run(new Stub(_ => { var r = Ok(body); r.Content.Headers.ContentEncoding.Add("gzip"); return r; })));
            Rejects(Rejection.SizeMismatch, () => Run(new Stub(_ => Ok(body)), limits: Limits(body.Length - 1)));
            Rejects(Rejection.SizeMismatch, () => Run(new Stub(_ => Ok(body)), limits: Limits(body.Length + 1)));
        });
        Check("bodies longer or shorter than the pin are rejected without a declared length", () =>
        {
            HttpResponseMessage Stream(byte[] data) => new(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(data, hang: false)) };
            Rejects(Rejection.SizeMismatch, () => Run(new Stub(_ => Stream(body)), limits: Limits(body.Length - 10)));
            Rejects(Rejection.SizeMismatch, () => Run(new Stub(_ => Stream(body)), limits: Limits(body.Length + 10)));
            Require(Run(new Stub(_ => Stream(body))).GetAwaiter().GetResult().Sha256 == Hash(body));
        });
        Check("stalled and over-deadline transfers fail with timeout", () =>
        {
            HttpResponseMessage Hang() => new(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(body[..1000], hang: true)) };
            Rejects(Rejection.TransferTimedOut, () => Run(new Stub(_ => Hang()), limits: Limits(stallMs: 150)));
            Rejects(Rejection.TransferTimedOut, () => Run(new Stub(_ => Hang()), limits: Limits(deadlineMs: 150)));
        });
        Check("caller cancellation is not reported as a timeout", () =>
        {
            using var source = new CancellationTokenSource(100);
            var stub = new Stub(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(body[..1000], hang: true)) });
            try { Run(stub, token: source.Token).GetAwaiter().GetResult(); throw new InvalidOperationException(); }
            catch (OperationCanceledException) { }
        });
        Check("transport faults map to a transfer failure without leaking details", () =>
            Rejects(Rejection.TransferFailed, () => Run(new FaultingStub())));
        Check("transport requires a plain host name", () =>
        {
            foreach (var bad in new[] { "", "a/b", "host:443" })
                try { new HttpsAssetTransport(bad).Dispose(); throw new InvalidOperationException(); } catch (ArgumentException) { }
        });
    }

    private sealed class SyncProgress(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }

    private sealed class FaultingStub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) => throw new HttpRequestException("secret https://x/?sig=abc");
    }
}
