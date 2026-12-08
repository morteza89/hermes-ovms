using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace HermesOvms.HermesBootstrap;

public sealed record TransferLimits(long ExpectedBytes, TimeSpan Deadline, TimeSpan StallTimeout)
{
    public static TimeSpan DefaultStall => TimeSpan.FromSeconds(60);
}

public sealed record TransferResult(long Bytes, string Sha256);

public interface IAssetTransport
{
    // Streams exactly limits.ExpectedBytes into destination (use Stream.Null to hash only) and reports the SHA-256 of what arrived.
    Task<TransferResult> DownloadAsync(Uri uri, TransferLimits limits, Stream destination, IProgress<long>? progress, CancellationToken cancellation);
}

public sealed class HttpsAssetTransport : IAssetTransport, IDisposable
{
    private readonly HttpClient client;
    private readonly string host;

    public HttpsAssetTransport(string allowedHost, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(allowedHost) || allowedHost.Contains('/') || allowedHost.Contains(':')) throw new ArgumentException("Invalid host.", nameof(allowedHost));
        host = allowedHost;
        client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
            SslOptions = { EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13 },
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<TransferResult> DownloadAsync(Uri uri, TransferLimits limits, Stream destination, IProgress<long>? progress, CancellationToken cancellation)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 })
            throw new BootstrapException(Rejection.InsecureUri);
        if (!uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) throw new BootstrapException(Rejection.UntrustedHost);
        if (limits.ExpectedBytes < 1 || limits.Deadline <= TimeSpan.Zero || limits.StallTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(limits));
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        total.CancelAfter(limits.Deadline);
        try { return await TransferAsync(uri, limits, destination, progress, total.Token); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new BootstrapException(Rejection.TransferTimedOut); }
        catch (HttpRequestException) { throw new BootstrapException(Rejection.TransferFailed); }
        catch (IOException) { throw new BootstrapException(Rejection.TransferFailed); }
    }

    private async Task<TransferResult> TransferAsync(Uri uri, TransferLimits limits, Stream destination, IProgress<long>? progress, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is >= 300 and < 400) throw new BootstrapException(Rejection.RedirectRefused);
        if (response.StatusCode != HttpStatusCode.OK) throw new BootstrapException(Rejection.HttpStatusRejected);
        if (response.RequestMessage?.RequestUri != uri) throw new BootstrapException(Rejection.RedirectRefused);
        if (response.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new BootstrapException(Rejection.UnexpectedEncoding);
        if (response.Content.Headers.ContentLength is long length && length != limits.ExpectedBytes) throw new BootstrapException(Rejection.SizeMismatch);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long received = 0;
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            stall.CancelAfter(limits.StallTimeout);
            int count = await source.ReadAsync(buffer, stall.Token);
            if (count == 0) break;
            // Reject any chunk that would exceed the pinned size instead of truncating.
            if (count > limits.ExpectedBytes - received) throw new BootstrapException(Rejection.SizeMismatch);
            hash.AppendData(buffer, 0, count);
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
            received += count;
            progress?.Report(received);
        }
        if (received != limits.ExpectedBytes) throw new BootstrapException(Rejection.SizeMismatch);
        return new(received, Convert.ToHexString(hash.GetHashAndReset()));
    }

    public void Dispose() => client.Dispose();
}
