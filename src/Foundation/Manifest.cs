using System.Text.Json;

namespace HermesOvms.Installer;

public record Artifact(string Id, string Version, Uri Url, long SizeBytes, string Sha256);
public record DependencyManifest(int SchemaVersion, IReadOnlyList<Artifact> Artifacts);
public interface IManifestLoader { DependencyManifest Load(Stream input); }

public sealed class ManifestLoader : IManifestLoader
{
    public DependencyManifest Load(Stream input)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            var version = Field(root, "schemaVersion");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1)
                throw new InvalidDataException("Unsupported schemaVersion; expected 1.");
            ValidateKeys(root, "schemaVersion", "artifacts");
            var entries = Field(root, "artifacts");
            if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                throw new InvalidDataException("artifacts must be a nonempty array.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var artifacts = new List<Artifact>();
            foreach (var entry in entries.EnumerateArray())
            {
                ValidateKeys(entry, "id", "version", "url", "sizeBytes", "sha256");
                var id = Text(entry, "id");
                if (!ids.Add(id)) throw new InvalidDataException("Duplicate artifact id.");
                var revision = Text(entry, "version");
                if (!Uri.TryCreate(Text(entry, "url"), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                    url.Host.Length == 0 || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
                    throw new InvalidDataException("Invalid artifact url; expected absolute HTTPS without user information or fragment.");
                var size = Field(entry, "sizeBytes");
                if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var bytes) || bytes <= 0)
                    throw new InvalidDataException("sizeBytes must be a positive integer.");
                var hash = Text(entry, "sha256");
                if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid sha256.");
                artifacts.Add(new(id, revision, url, bytes, hash));
            }
            return new(schema, artifacts.AsReadOnly());
        }
        catch (JsonException) { throw new InvalidDataException("Invalid manifest JSON."); }
    }

    private static void ValidateKeys(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected manifest object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name)) throw new InvalidDataException("Unknown or duplicate manifest field.");
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : throw new InvalidDataException($"Missing field: {name}.");

    private static string Text(JsonElement element, string name)
    {
        var value = Field(element, name);
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw new InvalidDataException($"Invalid field: {name}.");
    }
}