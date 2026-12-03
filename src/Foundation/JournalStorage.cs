using System.Runtime.Versioning;

namespace HermesOvms.Installer;

[SupportedOSPlatform("windows")]
internal sealed class JournalStorage(string root, Artifact artifact, Action<TransactionBoundary, OperationPhase>? fault)
{
    private readonly string path = Path.Combine(root, $"transaction-{artifact.Id}.json");
    private string Pending => path + ".next";
    private string Role => "journal-" + artifact.Id;
    internal OperationRecord? Current { get; private set; }

    private OperationRecord Read(string source)
    {
        using var file = File.OpenRead(source);
        var record = OperationJournal.Read(file, artifact);
        TransactionFiles.RequireOwner(file, record.Operation, Role);
        return record;
    }

    internal void Load()
    {
        Current = TransactionFiles.Present(path) ? Read(path) : null;
        if (!TransactionFiles.Present(Pending)) return;
        if (Current == null)
        {
            var first = Read(Pending);
            if (first.Phase != OperationPhase.Planned) throw new InvalidDataException("Missing prior journal.");
            File.Move(Pending, path); Current = first;
        }
        else
        {
            TransactionFiles.DeleteOwned(Pending, Current.Operation, Role);
        }
    }

    internal void Save(OperationRecord next)
    {
        var permitted = (Current?.Phase, next.Phase) switch
        {
            (null, OperationPhase.Planned) => true,
            (OperationPhase.Planned, OperationPhase.Downloading) => true,
            (OperationPhase.Downloading, OperationPhase.Verified or OperationPhase.Failed or OperationPhase.Cancelled) => true,
            (OperationPhase.Downloading or OperationPhase.Failed or OperationPhase.Cancelled, OperationPhase.Planned) => true,
            (OperationPhase.Verified, OperationPhase.Staged) or (OperationPhase.Staged, OperationPhase.Committed) => true,
            (not null and not OperationPhase.RecoveryRequired, OperationPhase.RecoveryRequired) => true,
            _ => false
        };
        if (!permitted || (Current != null && Current.Operation != next.Operation)) throw new InvalidOperationException("Invalid journal transition.");
        if (Current == null ? TransactionFiles.Present(path) : !TransactionFiles.Present(path) || Read(path) != Current)
            throw new InvalidDataException("Journal changed unexpectedly.");
        var bytes = OperationJournal.Encode(next);
        using (var file = new FileStream(Pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            TransactionFiles.MarkNew(file, next.Operation, Role);
            file.Write(bytes.AsSpan(0, bytes.Length / 2));
            fault?.Invoke(TransactionBoundary.DuringJournalWrite, next.Phase);
            file.Write(bytes.AsSpan(bytes.Length / 2)); file.Flush(true);
        }
        fault?.Invoke(TransactionBoundary.BeforeJournalPublish, next.Phase);
        File.Move(Pending, path, overwrite: Current != null);
        Current = next;
        fault?.Invoke(TransactionBoundary.AfterJournalPublish, next.Phase);
    }
}