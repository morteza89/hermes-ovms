using System.Text.Json;

internal static class WhisperModelSelection
{
    internal const string DefaultAlias = "whisper-large-v3-turbo-fp16-ov";
    internal const string Int4Alias = "whisper-large-v3-int4-ov";

    internal sealed record Selection(string Alias, string ConfigPath);

    internal sealed class RuntimeConfig(string path, bool temporary) : IDisposable
    {
        internal string Path { get; } = path;
        public void Dispose() { if (temporary) File.Delete(Path); }
    }

    internal static RuntimeConfig PrepareRuntimeConfig(string root, Selection selection)
    {
        if (selection.Alias != Int4Alias) return new(selection.ConfigPath, false);
        string folder = System.IO.Path.Combine(System.IO.Path.GetFullPath(root), "ovms-models");
        string path = System.IO.Path.Combine(folder, ".whisper-chat-" + Guid.NewGuid().ToString("N") + ".json");
        string model = System.IO.Path.Combine(folder, Int4Alias);
        CheckLinks(root, folder);
        bool created = false;
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            JsonSerializer.Serialize(stream, new { model_config_list = Array.Empty<object>(), mediapipe_config_list = new[] { new { name = Int4Alias, base_path = model } } });
            stream.Flush(true);
            return new(path, true);
        }
        catch { if (created) File.Delete(path); throw; }
    }

    internal static Selection Resolve(string root, string alias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Installation root must be absolute.", nameof(root));
        if (alias != DefaultAlias && alias != Int4Alias) throw new ArgumentException("Unknown Whisper model alias.", nameof(alias));

        root = Path.GetFullPath(root);
        string folder = alias == DefaultAlias ? "ovms-deployment-v1" : "ovms-models";
        string configPath = Path.Combine(root, folder, "whisper.json");
        CheckLinks(root, configPath);
        using var stream = File.OpenRead(configPath);
        JsonDocument document;
        try { document = JsonDocument.Parse(stream); }
        catch (JsonException exception) { throw new InvalidDataException("Malformed Whisper configuration.", exception); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Whisper configuration.");
            int matches = 0;
            bool hasList = false;
            foreach (string listName in new[] { "model_config_list", "mediapipe_config_list" })
            {
                if (!document.RootElement.TryGetProperty(listName, out var list)) continue;
                hasList = true;
                if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid Whisper configuration list.");
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Whisper configuration entry.");
                    var config = item;
                    if (listName == "model_config_list" && (!item.TryGetProperty("config", out config) || config.ValueKind != JsonValueKind.Object))
                        throw new InvalidDataException("Invalid Whisper model configuration.");
                    if (!config.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Invalid Whisper model name.");
                    if (name.GetString() != alias) continue;
                    matches++;
                    if (alias != Int4Alias) continue;
                    if (!config.TryGetProperty("base_path", out var basePath) || basePath.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(basePath.GetString()))
                        throw new InvalidDataException("Missing Whisper model base path.");
                    string path = basePath.GetString()!;
                    if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) throw new InvalidDataException("Invalid Whisper model base path.");
                    try { path = Path.GetFullPath(path, Path.Combine(root, folder)); }
                    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                    { throw new InvalidDataException("Invalid Whisper model base path.", exception); }
                    string modelRoot = Path.Combine(root, folder, Int4Alias);
                    string relative = Path.GetRelativePath(modelRoot, path);
                    if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        throw new InvalidDataException("Whisper model base path is outside the model directory.");
                    CheckLinks(root, path);
                }
            }
            if (!hasList) throw new InvalidDataException("Missing Whisper configuration list.");
            if (matches != 1) throw new InvalidDataException("Whisper model is missing or ambiguous.");
        }
        return new Selection(alias, configPath);
    }

    private static void CheckLinks(string root, string path)
    {
        string current = root;
        Check(current);
        foreach (string part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            Check(current);
        }

        static void Check(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked Whisper paths are not supported.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}