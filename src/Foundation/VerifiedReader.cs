namespace HermesOvms.Installer;

public enum ArtifactUse { InspectBytes, Execute, Extract, Install }

public sealed class VerifiedReader(ReleaseAuthority authority, IDiagnostics diagnostics)
{
    public async Task ReadForDevelopmentDeploymentAsync(ApprovedTarget target, Guid operation,Action<Stream> populate,CancellationToken token=default)
    {
        if(target.Provisioning==null || target.Claim.Policy.Kind is not ("ovms" or "model"))throw ReleaseAuthority.Invalid();
        using var lease=await OpenAsync(target,operation,ArtifactUse.InspectBytes,token);
        lease.Consume(populate);
    }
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
    internal void Consume(Action<Stream> populate)
    {
        lock(gate){token.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(closed,this);using var view=new DeploymentInput(file,token);populate(view);token.ThrowIfCancellationRequested();}
    }
    private sealed class DeploymentInput(Stream source,CancellationToken token):Stream
    {
        private bool disposed;
        private void Ready(){ObjectDisposedException.ThrowIf(disposed,this);token.ThrowIfCancellationRequested();}
        public override bool CanRead=>!disposed;
        public override bool CanSeek=>!disposed;
        public override bool CanWrite=>false;
        public override long Length {get {Ready();return source.Length;}}
        public override long Position {get{Ready();return source.Position;}set=>Seek(value,SeekOrigin.Begin);}
        public override int Read(byte[] buffer,int offset,int count){Ready();return source.Read(buffer,offset,count);}
        public override int Read(Span<byte> buffer){Ready();return source.Read(buffer);}
        public override long Seek(long offset,SeekOrigin origin)
        {
            Ready();long position=checked(offset+(origin switch{SeekOrigin.Begin=>0,SeekOrigin.Current=>source.Position,SeekOrigin.End=>source.Length,_=>throw new ArgumentOutOfRangeException(nameof(origin))}));
            if(position<0||position>source.Length)throw new IOException("Seek outside verified input.");return source.Position=position;
        }
        public override void Flush()=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){disposed=true;base.Dispose(disposing);}
    }
    private void Close()
    {
        lock (gate) { if (!closed) { closed = true; try { file.Dispose(); } finally { ancestry.Dispose(); } } }
    }
    public void Dispose() { registration.Dispose(); Close(); }
}