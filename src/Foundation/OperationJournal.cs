using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HermesOvms.Installer;

public enum OperationPhase { Planned, Downloading, Verified, Staged, Committed, Failed, Cancelled, RecoveryRequired }
public enum TransactionBoundary { DuringJournalWrite, BeforeJournalPublish, AfterJournalPublish, AfterFileCreation, AfterRename, AfterJournalLink, AfterPayloadLink }
public interface IAuthenticatedReleaseMetadata
{
    Task<DependencyManifest> LoadAuthenticatedAsync(CancellationToken cancellation);
}

internal sealed record OperationRecord(int Schema, Guid Operation, string Id, string Version, string Digest,
    long Size, string Destination, OperationPhase Phase, string? FileIdentity);

internal static class OperationJournal
{
    private sealed record Snapshot(OperationRecord Record, string Checksum);
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter<OperationPhase>(allowIntegerValues: false) }
    };

    internal static string Destination(string id, string digest) => $"kit-{id}-{digest}.blob";
    internal static void ValidateIdentity(Artifact artifact)
    {
        if (artifact.Id is not { Length: > 0 and <= 80 } || !artifact.Id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
            artifact.Version is not { Length: > 0 and <= 80 } || !artifact.Version.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '+'))
            throw new InvalidDataException("Invalid release identity.");
    }

    private static string Checksum(OperationRecord record) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record, Options)));
    internal static byte[] Encode(OperationRecord record) => JsonSerializer.SerializeToUtf8Bytes(new Snapshot(record, Checksum(record)), Options);

    internal static OperationRecord Read(Stream stream, Artifact expected)
    {
        if (stream.Length is < 1 or > 4096) throw new InvalidDataException("Invalid journal length.");
        Snapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<Snapshot>(stream, Options); }
        catch (JsonException) { throw new InvalidDataException("Malformed transaction journal."); }
        var record = snapshot?.Record;
        if (record == null || record.Schema != 1) throw new InvalidDataException("Unsupported transaction schema.");
        if (record.Operation == Guid.Empty || record.Id != expected.Id || record.Version != expected.Version || record.Size != expected.SizeBytes ||
            record.Digest != expected.Sha256.ToLowerInvariant() || record.Destination != Destination(expected.Id, record.Digest) ||
            (record.FileIdentity != null && (record.FileIdentity.Length != 40 || !record.FileIdentity.All(Uri.IsHexDigit))) ||
            (record.Phase is OperationPhase.Downloading or OperationPhase.Verified or OperationPhase.Staged or OperationPhase.Committed && record.FileIdentity == null) ||
            (record.Phase == OperationPhase.Planned && record.FileIdentity != null) || snapshot!.Checksum != Checksum(record))
            throw new InvalidDataException("Journal conflicts with the expected operation.");
        return record;
    }
}