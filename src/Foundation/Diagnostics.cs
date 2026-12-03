using System.Text.Json;

namespace HermesOvms.Installer;

public enum DiagnosticEvent { InventoryRead, ManifestRead, DownloadRetry, ArtifactStaged, ArtifactReused, StageFailed, TransactionStopped, TransactionValidated, TransactionJournalRejected, TransactionOwnershipConflict, TransactionIntegrityMismatch, InspectionDenied }
public interface IDiagnostics { void Write(DiagnosticEvent eventId, Exception? failure = null); }

public sealed class JsonDiagnostics(TextWriter output) : IDiagnostics
{
    public void Write(DiagnosticEvent eventId, Exception? failure = null)
    {
        if (!Enum.IsDefined(eventId)) throw new ArgumentOutOfRangeException(nameof(eventId));
        var category = failure switch
        {
            null => "none",
            TransactionBusyException => "manager_busy",
            InvalidDataException => "invalid_data",
            UnauthorizedAccessException => "access_denied",
            OperationCanceledException => "cancelled",
            _ => "other"
        };
        output.WriteLine(JsonSerializer.Serialize(new { eventId = eventId.ToString(), success = failure is null, category }));
    }
}