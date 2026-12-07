using System.Runtime.Versioning;

namespace HermesOvms.Installer;

public sealed record CommittedArtifact(Guid Operation, string Path);
public sealed class TransactionBusyException() : IOException("Another manager holds the transaction lock.");

[SupportedOSPlatform("windows")]
public sealed class InstallationTransaction(string ownedDirectory, ArtifactDownloader downloader, IDiagnostics diagnostics,
    Action<TransactionBoundary, OperationPhase>? fault = null)
{
    private readonly ArtifactVerifier verifier = new();

    public Task<CommittedArtifact> ReconcileAsync(Artifact artifact, CancellationToken cancellation = default) => Task.Run(() =>
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            downloader.Validate(artifact); OperationJournal.ValidateIdentity(artifact);
            using var storage = new PrivateStageDirectory(ownedDirectory);
            var name = ReleaseGuard.Name(storage.RootIdentity);
            ReleaseGuard.RejectReentry(name);
            using var mutex = new Mutex(false, name);
            try { if (!mutex.WaitOne(0)) throw new TransactionBusyException(); }
            catch (AbandonedMutexException) { }
            try { return RunAsync(storage.Root, artifact, cancellation).GetAwaiter().GetResult(); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) { diagnostics.Write(DiagnosticEvent.TransactionStopped, error); throw; }
    });

    private async Task<CommittedArtifact> RunAsync(string root, Artifact artifact, CancellationToken token)
    {
        var journal = new JournalStorage(root, artifact, fault);
        try { journal.Load(); }
        catch (InvalidDataException error) { diagnostics.Write(DiagnosticEvent.TransactionJournalRejected, error); throw; }
        var digest = artifact.Sha256.ToLowerInvariant();
        if (journal.Current == null) journal.Save(new(1, Guid.NewGuid(), artifact.Id, artifact.Version, digest, artifact.SizeBytes,
            OperationJournal.Destination(artifact.Id, digest), OperationPhase.Planned, null));
        var record = journal.Current!;
        var temporary = Path.Combine(root, $"transaction-{record.Operation:N}.part");
        var final = Path.Combine(root, record.Destination);
        var role = "payload-" + record.Id;
        void Set(OperationPhase phase, string? identity) => journal.Save(record = record with { Phase = phase, FileIdentity = identity });
        InvalidDataException Conflict(DiagnosticEvent reason = DiagnosticEvent.TransactionOwnershipConflict)
        {
            var failure = new InvalidDataException("Transaction recovery requires intervention; files preserved.");
            diagnostics.Write(reason, failure);
            if (record.Phase != OperationPhase.RecoveryRequired) Set(OperationPhase.RecoveryRequired, record.FileIdentity);
            return failure;
        }
        FileStream OpenOwned(string path)
        {
            var file = File.OpenRead(path);
            try { TransactionFiles.RequireOwner(file, record.Operation, role, record.FileIdentity); return file; }
            catch (InvalidDataException) { file.Dispose(); throw Conflict(); }
            catch { file.Dispose(); throw; }
        }
        async Task VerifyOwned(FileStream file)
        {
            if (file.Length != record.Size || !await verifier.VerifyAsync(artifact, file, token)) throw Conflict(DiagnosticEvent.TransactionIntegrityMismatch);
        }

        token.ThrowIfCancellationRequested();
        if (record.Phase == OperationPhase.RecoveryRequired) throw Conflict();
        if (record.Phase is OperationPhase.Planned or OperationPhase.Downloading or OperationPhase.Cancelled or OperationPhase.Failed)
        {
            if (TransactionFiles.Present(final)) throw Conflict();
            if (TransactionFiles.Present(temporary))
            {
                try { TransactionFiles.DeleteOwned(temporary, record.Operation, role, record.FileIdentity); }
                catch (InvalidDataException) { throw Conflict(); }
            }
            if (record.Phase != OperationPhase.Planned) Set(OperationPhase.Planned, null);
            using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous);
            var identity = TransactionFiles.MarkNew(file, record.Operation, role);
            fault?.Invoke(TransactionBoundary.AfterFileCreation, record.Phase);
            Set(OperationPhase.Downloading, identity);
            try
            {
                await downloader.DownloadAsync(artifact, file, token);
                file.Position = 0;
                if (!await verifier.VerifyAsync(artifact, file, token)) throw new InvalidDataException("Downloaded artifact failed verification.");
                file.Flush(true);
            }
            catch (OperationCanceledException) { Set(OperationPhase.Cancelled, identity); throw; }
            catch (Exception) { Set(OperationPhase.Failed, identity); throw; }
            Set(OperationPhase.Verified, identity);
        }
        token.ThrowIfCancellationRequested();
        if (record.Phase == OperationPhase.Verified)
        {
            var hasTemp = TransactionFiles.Present(temporary);
            var hasFinal = TransactionFiles.Present(final);
            if (hasTemp && hasFinal && TransactionFiles.HasPublicationPair(temporary))
            {
                TransactionFiles.Publish(temporary, final, record.Operation, role, record.FileIdentity, false, resume: true,
                    validatePair: file => VerifyOwned(file).GetAwaiter().GetResult());
                hasTemp = false;
            }
            if (hasTemp == hasFinal) throw Conflict();
            if (hasTemp)
            {
                using (var file = OpenOwned(temporary)) await VerifyOwned(file);
                token.ThrowIfCancellationRequested();
                TransactionFiles.Publish(temporary, final, record.Operation, role, record.FileIdentity, false,
                    afterLink: () => fault?.Invoke(TransactionBoundary.AfterPayloadLink, record.Phase));
                fault?.Invoke(TransactionBoundary.AfterRename, record.Phase);
            }
        }
        if (record.Phase is not (OperationPhase.Verified or OperationPhase.Staged or OperationPhase.Committed) || TransactionFiles.Present(temporary) || !TransactionFiles.Present(final)) throw Conflict();
        using var candidate = OpenOwned(final);
        await VerifyOwned(candidate);
        token.ThrowIfCancellationRequested();
        if (record.Phase == OperationPhase.Verified) Set(OperationPhase.Staged, record.FileIdentity);
        if (record.Phase != OperationPhase.Committed) Set(OperationPhase.Committed, record.FileIdentity);
        diagnostics.Write(DiagnosticEvent.TransactionValidated);
        return new(record.Operation, final);
    }
}