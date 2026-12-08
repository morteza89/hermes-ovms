using System.Text.Json;

internal static class QwenModelCatalog
{
    internal const string SmallAlias = "qwen3.5-4b-int4-ov";
    internal const string LargeAlias = "Qwen3.8-27B-int4-ov";

    internal static void Ensure(string root)
    {
        string models = Path.Combine(root, "ovms-models");
        Directory.CreateDirectory(models);
        string path = Path.Combine(models, "llm.json");
        if (!File.Exists(path))
        {
            string temporary = Path.Combine(models, ".llm-catalog-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    JsonSerializer.Serialize(stream, new
                    {
                        model_config_list = new[]
                        {
                            new { config = new { name = SmallAlias, base_path = Path.Combine(root, "ovms-deployment-v1", "llm"), group_name = "qwen4" } },
                            new { config = new { name = LargeAlias, base_path = Path.Combine(models, LargeAlias), group_name = "qwen27" } }
                        }
                    });
                    stream.Flush(true);
                }
                try { File.Move(temporary, path, false); }
                catch (IOException) when (File.Exists(path)) { Verify(root); }
            }
            finally { if (created) File.Delete(temporary); }
        }
        Verify(root);
    }

    internal static void Verify(string root)
    {
        string models = Path.Combine(root, "ovms-models");
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(models, "llm.json")));
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid LLM model catalog.");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SmallAlias] = Path.GetFullPath(Path.Combine(root, "ovms-deployment-v1", "llm")),
            [LargeAlias] = Path.GetFullPath(Path.Combine(models, LargeAlias))
        };
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (string listName in new[] { "model_config_list", "mediapipe_config_list" })
        {
            if (!document.RootElement.TryGetProperty(listName, out var list)) continue;
            if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid LLM model list.");
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid LLM model entry.");
                var config = item;
                if (listName == "model_config_list" && (!item.TryGetProperty("config", out config) || config.ValueKind != JsonValueKind.Object))
                    throw new InvalidDataException("Invalid LLM model entry.");
                if (!config.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) continue;
                string alias = name.GetString()!;
                if (!expected.TryGetValue(alias, out var required)) continue;
                if (!found.Add(alias) || !config.TryGetProperty("base_path", out var basePath) || basePath.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(basePath.GetString()) ||
                    !string.Equals(Path.GetFullPath(basePath.GetString()!, models), required, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Conflicting LLM model catalog entry: " + alias);
            }
        }
        if (found.Count != expected.Count) throw new InvalidDataException("LLM catalog does not contain both default Qwen models; existing catalog was preserved.");
    }
}