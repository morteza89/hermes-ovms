using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HermesOvms.Installer;

public sealed record ProvisioningResources(long DiskBytes, long AvailableBytes, long CommitBytes)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInfo
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(out PerformanceInfo information, uint size);

    public static ProvisioningResources Measure(string root)
    {
        if (!GetPerformanceInfo(out var info, (uint)Marshal.SizeOf<PerformanceInfo>())) throw new IOException("Windows memory counters unavailable.");
        checked
        {
            return new(new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace, (long)(info.PhysicalAvailable * info.PageSize),
                (long)((info.CommitLimit - info.CommitTotal) * info.PageSize));
        }
    }
}

public enum ModelView { Publisher, DevelopmentOverlay }
public sealed record CachedRelease(string LockSha256, ModelView RequestedView, IReadOnlyDictionary<string, Guid> Operations);

// A ref struct cannot live across an await, so the thread-affine release mutex is always released by the thread that acquired it.
public ref struct ReleaseRemoval
{
    private readonly RemovalSession? session;
    internal ReleaseRemoval(RemovalSession session) => this.session = session;
    private readonly RemovalSession Session => session ?? throw new InvalidOperationException("No release removal lease.");
    public readonly string LockSha256 => Session.LockDigest;
    // Re-reads the accepted floor under the held mutex before every change; grants no fetch, accept or execute rights.
    public readonly void Mutate(Action change) => Session.Mutate(change);
    public readonly void RemoveCached() => Session.RemoveCached();
    public readonly void Dispose() => session?.Dispose();
}

internal sealed class RemovalSession : IDisposable
{
    private readonly ReleaseAuthority authority;
    private readonly ReleaseGuard guard;
    private readonly RemovalAuthorization removal;
    private readonly CachedRelease? receipt;
    private readonly int thread = Environment.CurrentManagedThreadId;
    private bool disposed;

    internal RemovalSession(ReleaseAuthority authority, string expectedRootIdentity, byte[] payload, byte[] signature, CachedRelease? receipt)
    {
        this.authority = authority; this.receipt = receipt;
        guard = new ReleaseGuard(authority.Root, exclusive: true);
        try
        {
            if (guard.Directory.RootIdentity != expectedRootIdentity) throw new InvalidDataException("Private cache directory was replaced.");
            removal = authority.AuthorizeRemoval(guard, payload, signature);
            if (receipt != null && (!removal.Provisioned || receipt.LockSha256 != removal.LockDigest ||
                !removal.Artifacts.Select(artifact => artifact.Id).ToHashSet().SetEquals(receipt.Operations.Keys))) throw ReleaseAuthority.Invalid();
        }
        catch { guard.Dispose(); throw; }
    }

    internal string LockDigest => removal.LockDigest;

    private void Require()
    {
        if (disposed || Environment.CurrentManagedThreadId != thread) throw new InvalidOperationException("Release removal lease is not held by this thread.");
        authority.RequireRemovable(removal, guard.Directory.Root);
    }

    internal void Mutate(Action change) { Require(); change(); }

    internal void RemoveCached()
    {
        if (receipt == null) throw ReleaseAuthority.Invalid();
        Require();
        ProvisioningCache.RemoveHeld(guard.Directory.Root, removal, receipt);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (Environment.CurrentManagedThreadId != thread) throw new InvalidOperationException("Release mutex must be released by its owning thread.");
        disposed = true; guard.Dispose();
    }
}

public sealed class ProvisioningCache(ReleaseAuthority authority, ArtifactDownloader downloader, IDiagnostics diagnostics)
{
    public static string InspectRootIdentity(string privateRoot)
    {
        using var root = new PrivateStageDirectory(privateRoot);
        return root.RootIdentity;
    }

    public void RemoveCached(string expectedRootIdentity, byte[] payload, byte[] signature, CachedRelease receipt)=>
        RemoveCached(authority,expectedRootIdentity,payload,signature,receipt);

    public static void RemoveCached(ReleaseAuthority authority, string expectedRootIdentity, byte[] payload, byte[] signature, CachedRelease receipt)
    {
        using var removal=BeginRemoval(authority,expectedRootIdentity,payload,signature,receipt);
        removal.RemoveCached();
    }

    // Deletion-only and expiry-tolerant, against the existing accepted floor only; the release mutex stays held until disposal.
    public static ReleaseRemoval BeginRemoval(ReleaseAuthority authority, string expectedRootIdentity, byte[] payload, byte[] signature, CachedRelease? receipt)=>
        new(new RemovalSession(authority,expectedRootIdentity,payload,signature,receipt));

    internal static void RemoveHeld(string root, RemovalAuthorization removal, CachedRelease receipt)
    {
        // Validate every receipt before the first deletion so an invalid one leaves the whole cache untouched.
        var plan=new List<(Artifact Artifact,Guid Operation,string Journal,string File,string FileIdentity,string JournalIdentity)>();
        foreach(var artifact in removal.Artifacts)
        {
            var operation=receipt.Operations[artifact.Id];
            var journal=Path.Combine(root,$"transaction-{artifact.Id}.json");
            if(TransactionFiles.Present(journal+".next")) throw new IOException("Pending journal preserved.");
            var file=Path.Combine(root,OperationJournal.Destination(artifact.Id,artifact.Sha256.ToLowerInvariant()));
            if(!TransactionFiles.Present(journal)){if(TransactionFiles.Present(file))throw ReleaseAuthority.Invalid();continue;}
            using var snapshot=File.OpenRead(journal);
            TransactionFiles.RequireOwner(snapshot,operation,"journal-"+artifact.Id);
            var journalIdentity=TransactionFiles.Identity(snapshot.SafeFileHandle);
            var record=OperationJournal.Read(snapshot,artifact);
            if(record.Phase!=OperationPhase.Committed || record.Operation!=operation || record.FileIdentity==null)throw ReleaseAuthority.Invalid();
            plan.Add((artifact,operation,journal,file,record.FileIdentity,journalIdentity));
        }
        foreach(var (artifact,operation,journal,file,fileIdentity,journalIdentity) in plan)
        {
            if(TransactionFiles.Present(file))TransactionFiles.DeleteVerified(file,operation,"payload-"+artifact.Id,fileIdentity,artifact);
            TransactionFiles.DeleteOwned(journal,operation,"journal-"+artifact.Id,journalIdentity);
        }
    }

    public async Task<CachedRelease> PrepareAsync(string expectedRootIdentity, byte[] payload, byte[] signature, ModelView view,
        byte[] integrationProfile, byte[] gpuPolicy, byte[] overlay, Action<ProvisioningProfile, byte[]> detectHermes,
        CancellationToken cancellation = default) => await PrepareAsync(expectedRootIdentity, payload, signature, view, integrationProfile,
            gpuPolicy, overlay, detectHermes, new WindowsInventory(), ProvisioningResources.Measure, cancellation);

    internal async Task<CachedRelease> PrepareAsync(string expectedRootIdentity, byte[] payload, byte[] signature, ModelView view,
        byte[] integrationProfile, byte[] gpuPolicy, byte[] overlay, Action<ProvisioningProfile, byte[]> detectHermes,
        IMachineInventory inventory, Func<string, ProvisioningResources> measure, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var root = new PrivateStageDirectory(authority.Root);
        if (!StringComparer.Ordinal.Equals(root.RootIdentity, expectedRootIdentity)) throw new InvalidDataException("Private cache directory was replaced.");
        var targets = authority.Accept(payload, signature);
        var profile = targets[0].Provisioning ?? throw new InvalidDataException("Provisioning requires a signed development profile.");
        static byte[] VerifiedInput(byte[] input, string digest)
        {
            if (input.Length is 0 or > 65536) throw ReleaseAuthority.Invalid();
            var copy = input.ToArray();
            if (!Convert.ToHexString(SHA256.HashData(copy)).Equals(digest, StringComparison.OrdinalIgnoreCase)) throw ReleaseAuthority.Invalid();
            return copy;
        }
        if (!Enum.IsDefined(view)) throw ReleaseAuthority.Invalid();
        if (view == ModelView.DevelopmentOverlay) VerifiedInput(overlay, profile.CandidateGenerationSha256);
        if (ProvisioningAdmission.Inspect(profile,inventory,gpuPolicy) != PrerequisiteResult.MatchesConfiguredPolicy) throw new InvalidOperationException("Host not approved by the signed provisioning policy.");
        detectHermes(profile, VerifiedInput(integrationProfile, profile.IntegrationProfileSha256));
        var resources = measure(root.Root);
        if (resources.AvailableBytes < profile.MinimumAvailableBytes || resources.CommitBytes < profile.MinimumCommitBytes ||
            resources.DiskBytes < Math.Max(profile.MinimumDiskBytes, targets.Sum(target => target.Artifact.SizeBytes))) throw new IOException("Insufficient provisioning resources.");
        var operations = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var transaction = new InstallationTransaction(root.Root, downloader, diagnostics);
        var reader = new VerifiedReader(authority, diagnostics);
        foreach (var target in targets)
        {
            using (var guard = new ReleaseGuard(root.Root)) authority.RequireCurrent(target, root.Root);
            var committed = await transaction.ReconcileAsync(target.Artifact, cancellation);
            using var lease = await reader.OpenAsync(target, committed.Operation, ArtifactUse.InspectBytes, cancellation);
            operations.Add(target.Artifact.Id, committed.Operation);
        }
        using (var guard = new ReleaseGuard(root.Root)) authority.RequireCurrent(targets[0], root.Root);
        return new(targets[0].LockDigest, view, operations.AsReadOnly());
    }
}