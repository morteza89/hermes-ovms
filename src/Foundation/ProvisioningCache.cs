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

public sealed class ProvisioningCache(ReleaseAuthority authority, ArtifactDownloader downloader, IDiagnostics diagnostics)
{
    public static string InspectRootIdentity(string privateRoot)
    {
        using var root = new PrivateStageDirectory(privateRoot);
        return root.RootIdentity;
    }

    public void RemoveCached(string expectedRootIdentity, byte[] payload, byte[] signature, CachedRelease receipt)
    {
        using var root=new PrivateStageDirectory(authority.Root);
        if(root.RootIdentity!=expectedRootIdentity) throw new InvalidDataException("Private cache directory was replaced.");
        var targets=authority.Accept(payload,signature);
        if(targets[0].Provisioning==null || receipt.LockSha256!=targets[0].LockDigest || !targets.Select(target=>target.Artifact.Id).ToHashSet().SetEquals(receipt.Operations.Keys)) throw ReleaseAuthority.Invalid();
        using var guard=new ReleaseGuard(root.Root);
        foreach(var target in targets)
        {
            authority.RequireCurrent(target,root.Root);
            var artifact=target.Artifact; var operation=receipt.Operations[artifact.Id];
            var journal=Path.Combine(root.Root,$"transaction-{artifact.Id}.json");
            if(TransactionFiles.Present(journal+".next")) throw new IOException("Pending journal preserved.");
            var file=Path.Combine(root.Root,OperationJournal.Destination(artifact.Id,artifact.Sha256.ToLowerInvariant()));
            if(!TransactionFiles.Present(journal)){if(TransactionFiles.Present(file))throw ReleaseAuthority.Invalid();continue;}
            OperationRecord record; string journalIdentity;
            using(var snapshot=File.OpenRead(journal))
            {
                TransactionFiles.RequireOwner(snapshot,operation,"journal-"+artifact.Id);
                journalIdentity=TransactionFiles.Identity(snapshot.SafeFileHandle);
                record=OperationJournal.Read(snapshot,artifact);
                if(record.Phase!=OperationPhase.Committed || record.Operation!=operation || record.FileIdentity==null)throw ReleaseAuthority.Invalid();
            }
            if(TransactionFiles.Present(file))TransactionFiles.DeleteVerified(file,operation,"payload-"+artifact.Id,record.FileIdentity,artifact);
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
        var policy = GpuPolicy.Load(new MemoryStream(VerifiedInput(gpuPolicy, profile.GpuPolicySha256)));
        if (new Prerequisites(inventory, policy).Inspect() != PrerequisiteResult.MatchesConfiguredPolicy) throw new InvalidOperationException("Hardware or driver not approved by supplied policy.");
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