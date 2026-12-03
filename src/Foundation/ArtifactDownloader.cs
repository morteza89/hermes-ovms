using System.Net;

namespace HermesOvms.Installer;

public sealed class ArtifactDownloader : IArtifactDownloader, IDisposable
{
    private sealed class TransientFailure : IOException { }
    private readonly HttpClient client;
    private readonly int attempts;
    private readonly TimeSpan timeout;
    private readonly IDiagnostics diagnostics;
    public long MaximumBytes { get; }

    public ArtifactDownloader(long maximumBytes, TimeSpan timeout, IDiagnostics diagnostics, int attempts = 3, HttpMessageHandler? transport = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (attempts is < 1 or > 5 || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException();
        MaximumBytes = maximumBytes;
        this.timeout = timeout;
        this.attempts = attempts;
        this.diagnostics = diagnostics;
        client = new HttpClient(transport ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal void Validate(Artifact artifact)
    {
        if (artifact.Url is not { IsAbsoluteUri: true, Scheme: "https", Host.Length: > 0, UserInfo.Length: 0, Fragment.Length: 0 } ||
            artifact.SizeBytes <= 0 || artifact.SizeBytes > MaximumBytes || artifact.Sha256 is not { Length: 64 } || !artifact.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid artifact metadata or size limit exceeded.");
    }

    public async Task DownloadAsync(Artifact artifact, Stream destination, CancellationToken cancellation)
    {
        Validate(artifact);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(timeout);
        var token = budget.Token;
        var start = destination.CanSeek && destination.Position == destination.Length ? destination.Position : -1;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try { await TransferAsync(artifact, destination, token); return; }
                catch (TransientFailure)
                {
                    token.ThrowIfCancellationRequested();
                    if (attempt == attempts) throw new HttpRequestException("Transient download attempts exhausted.");
                    if (start < 0) throw new IOException("Cannot safely retry into this destination.");
                    destination.SetLength(start);
                    destination.Position = start;
                    diagnostics.Write(DiagnosticEvent.DownloadRetry);
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), token);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && budget.IsCancellationRequested)
        { throw new TimeoutException("Download deadline exceeded."); }
    }

    private async Task TransferAsync(Artifact artifact, Stream destination, CancellationToken token)
    {
        HttpResponseMessage response;
        try { response = await client.GetAsync(artifact.Url, HttpCompletionOption.ResponseHeadersRead, token); }
        catch (HttpRequestException error) when (error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)
        { throw new TransientFailure(); }
        using (response)
        {
            if ((int)response.StatusCode is 408 or 429 or 500 or 502 or 503 or 504) throw new TransientFailure();
            if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("Artifact response rejected.", null, response.StatusCode);
            if (response.Content.Headers.ContentLength is long length && length != artifact.SizeBytes)
                throw new InvalidDataException("Unexpected content length.");
            using var source = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[64 * 1024];
            var remaining = artifact.SizeBytes;
            while (true)
            {
                int count;
                try { count = await source.ReadAsync(buffer, token); }
                catch (IOException) { throw new TransientFailure(); }
                if (count == 0) break;
                if (count > remaining) throw new InvalidDataException("Response exceeds allowed size.");
                await destination.WriteAsync(buffer.AsMemory(0, count), token);
                remaining -= count;
            }
            if (remaining != 0) throw new InvalidDataException("Incomplete artifact.");
        }
    }

    public void Dispose() => client.Dispose();
}