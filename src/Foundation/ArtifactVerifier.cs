using System.Security.Cryptography;

namespace HermesOvms.Installer;

public sealed class ArtifactVerifier : IIntegrityVerifier
{
    public Task<bool> VerifyAsync(Artifact artifact, Stream content, CancellationToken cancellation) => VerifyAsync(artifact, content, cancellation, null);

    internal async Task<bool> VerifyAsync(Artifact artifact, Stream content, CancellationToken cancellation, Action? afterChunk)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long remaining = artifact.SizeBytes;
        int count;
        while ((count = await content.ReadAsync(buffer, cancellation)) != 0)
        {
            if (count > remaining) return false;
            hash.AppendData(buffer, 0, count);
            afterChunk?.Invoke(); cancellation.ThrowIfCancellationRequested();
            remaining -= count;
        }
        return remaining == 0 && Convert.ToHexString(hash.GetHashAndReset()).Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}