using System.Runtime.Versioning;

namespace HermesOvms.Installer;

[SupportedOSPlatform("windows")]
public sealed class ArtifactStager(string ownedDirectory, ArtifactDownloader downloader, IDiagnostics diagnostics)
{
    private readonly IIntegrityVerifier verifier = new ArtifactVerifier();

    public async Task<string> StageAsync(Artifact artifact, CancellationToken cancellation)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            downloader.Validate(artifact);
            if (artifact.Id is not { Length: > 0 and <= 80 } || !artifact.Id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
                throw new InvalidDataException("Unsafe artifact identifier.");
            using var storage = new PrivateStageDirectory(ownedDirectory);
            var final = Path.Combine(storage.Root, $"kit-{artifact.Id}-{artifact.Sha256.ToLowerInvariant()}.blob");
            if (await ReuseAsync(final, artifact, cancellation)) return final;
            var temporary = Path.Combine(storage.Root, $"stage-{Guid.NewGuid():N}.part");
            var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous);
            bool promoted = false;
            try
            {
                using (file)
                {
                    await downloader.DownloadAsync(artifact, file, cancellation);
                    file.Position = 0;
                    if (!await verifier.VerifyAsync(artifact, file, cancellation)) throw new InvalidDataException("Artifact verification failed.");
                    file.Flush(true);
                }
                cancellation.ThrowIfCancellationRequested();
                try { File.Move(temporary, final, overwrite: false); }
                catch (IOException) when (File.Exists(final))
                {
                    if (await ReuseAsync(final, artifact, cancellation)) return final;
                    throw;
                }
                promoted = true;
                diagnostics.Write(DiagnosticEvent.ArtifactStaged);
                return final;
            }
            finally { if (!promoted) File.Delete(temporary); }
        }
        catch (Exception failure) { diagnostics.Write(DiagnosticEvent.StageFailed, failure); throw; }
    }

    private async Task<bool> ReuseAsync(string path, Artifact artifact, CancellationToken cancellation)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Unsafe existing destination.");
        using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (existing.Length != artifact.SizeBytes || !await verifier.VerifyAsync(artifact, existing, cancellation))
            throw new InvalidDataException("Existing destination differs; preserved without replacement.");
        cancellation.ThrowIfCancellationRequested();
        diagnostics.Write(DiagnosticEvent.ArtifactReused);
        return true;
    }
}