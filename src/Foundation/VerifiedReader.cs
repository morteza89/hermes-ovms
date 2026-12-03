namespace HermesOvms.Installer;

public enum ArtifactUse { InspectBytes, Execute, Extract, Install }

public sealed class VerifiedReader(ReleaseAuthority authority, IDiagnostics diagnostics)
{
    internal Action? AfterHashChunk { get; init; }
    public Task<VerifiedReadLease> OpenAsync(ApprovedTarget target, Guid operation, ArtifactUse use, CancellationToken token = default) => Task.Run(() =>
    {
        try
        {
            if (use != ArtifactUse.InspectBytes) throw new NotSupportedException("Only byte inspection is supported.");
            token.ThrowIfCancellationRequested();
            using var guard = new ReleaseGuard(authority.Root);
            var root = guard.Directory.Root;
            authority.RequireCurrent(target, root);
            var artifact = target.Artifact;
            var journal = Path.Combine(root, $"transaction-{artifact.Id}.json");
            if (!TransactionFiles.Present(journal) || TransactionFiles.Present(journal + ".next")) throw ReleaseAuthority.Invalid();
            using var snapshot = File.OpenRead(journal);
            var record = OperationJournal.Read(snapshot, artifact);
            TransactionFiles.RequireOwner(snapshot, operation, "journal-" + artifact.Id);
            if (record.Operation != operation || record.Phase != OperationPhase.Committed || record.FileIdentity == null) throw ReleaseAuthority.Invalid();
            var ancestry = new PrivateStageDirectory(root);
            FileStream? file = null;
            try
            {
                file = TransactionFiles.OpenOwnedRead(Path.Combine(root, record.Destination), operation, "payload-" + artifact.Id, record.FileIdentity);
                if (file.Length != artifact.SizeBytes || !new ArtifactVerifier().VerifyAsync(artifact, file, token, AfterHashChunk).GetAwaiter().GetResult()) throw ReleaseAuthority.Invalid();
                file.Position = 0;
                if (target.Claim.Policy.Kind == "model")
                {
                    ReadOnlySpan<byte> prefix = "version https://git-lfs.github.com/spec/v1"u8;
                    Span<byte> head = stackalloc byte[prefix.Length];
                    if (file.Length >= head.Length) { file.ReadExactly(head); if (head.SequenceEqual(prefix)) throw ReleaseAuthority.Invalid(); }
                    file.Position = 0;
                }
                authority.RequireCurrent(target, root); token.ThrowIfCancellationRequested();
                return new VerifiedReadLease(file, ancestry, artifact.SizeBytes, token);
            }
            catch { file?.Dispose(); ancestry.Dispose(); throw; }
        }
        catch (Exception failure) { diagnostics.Write(DiagnosticEvent.InspectionDenied, failure); throw; }
    });
}

public sealed class VerifiedReadLease : IDisposable
{
    private readonly FileStream file;
    private readonly PrivateStageDirectory ancestry;
    private readonly CancellationToken token;
    private readonly CancellationTokenRegistration registration;
    private readonly object gate = new();
    private long remaining;
    private bool closed;
    internal VerifiedReadLease(FileStream file, PrivateStageDirectory ancestry, long size, CancellationToken token)
    {
        this.file = file; this.ancestry = ancestry; remaining = size; this.token = token;
        registration = token.Register(Close);
    }
    public int Read(Span<byte> destination)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(closed, this);
            int count = file.Read(destination[..(int)Math.Min(remaining, destination.Length)]);
            remaining -= count; return count;
        }
    }
    private void Close()
    {
        lock (gate) { if (!closed) { closed = true; try { file.Dispose(); } finally { ancestry.Dispose(); } } }
    }
    public void Dispose() { registration.Dispose(); Close(); }
}