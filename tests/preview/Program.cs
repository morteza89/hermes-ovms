using System.Text.Json;

string root = Path.Combine(Path.GetTempPath(), "whisper-selection-" + Guid.NewGuid().ToString("N"));
string builtIn = Path.Combine(root, "ovms-deployment-v1", "whisper.json");
string external = Path.Combine(root, "ovms-models", "whisper.json");
string model = Path.Combine(root, "ovms-models", WhisperModelSelection.Int4Alias);
int passed = 0;
try
{
    Directory.CreateDirectory(Path.GetDirectoryName(builtIn)!);
    Directory.CreateDirectory(model);
    void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
    void Check(bool condition) { if (!condition) throw new Exception("Assertion failed."); passed++; }
    void Reject(Action action) { try { action(); } catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException) { passed++; return; } throw new Exception("Expected rejection."); }
    QwenModelCatalog.Ensure(root);
    QwenModelCatalog.Verify(root);
    Check(File.Exists(Path.Combine(root, "ovms-models", "llm.json")));
    var extendedCatalog = JsonSerializer.Serialize(new { model_config_list = new[] {
        new { config = new { name = QwenModelCatalog.SmallAlias, base_path = Path.Combine(root, "ovms-deployment-v1", "llm") } },
        new { config = new { name = QwenModelCatalog.LargeAlias, base_path = Path.Combine(root, "ovms-models", QwenModelCatalog.LargeAlias) } },
        new { config = new { name = "user-model", base_path = "user-model" } }
    } });
    File.WriteAllText(Path.Combine(root, "ovms-models", "llm.json"), extendedCatalog);
    QwenModelCatalog.Ensure(root);
    Check(File.ReadAllText(Path.Combine(root, "ovms-models", "llm.json")) == extendedCatalog);
    File.WriteAllText(Path.Combine(root, "ovms-models", "llm.json"), "{}");
    Reject(() => QwenModelCatalog.Ensure(root));
    Check(File.ReadAllText(Path.Combine(root, "ovms-models", "llm.json")) == "{}");
    Write(builtIn, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.DefaultAlias } } });
    var result = WhisperModelSelection.Resolve(root, WhisperModelSelection.DefaultAlias);
    Check(result.Alias == WhisperModelSelection.DefaultAlias && result.ConfigPath == builtIn);
    Reject(() => WhisperModelSelection.Resolve(root, "unknown"));
    Reject(() => WhisperModelSelection.Resolve("relative", WhisperModelSelection.DefaultAlias));
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    File.WriteAllText(external, "{");
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias, base_path = model } } });
    result = WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias);
    Check(result.Alias == WhisperModelSelection.Int4Alias && result.ConfigPath == external);
    string generated;
    using (var runtime = WhisperModelSelection.PrepareRuntimeConfig(root, result))
    {
        generated = runtime.Path;
        using var config = JsonDocument.Parse(File.ReadAllText(generated));
        Check(config.RootElement.GetProperty("mediapipe_config_list")[0].GetProperty("name").GetString() == WhisperModelSelection.Int4Alias);
        Check(config.RootElement.GetProperty("mediapipe_config_list").GetArrayLength() == 1);
    }
    Check(!File.Exists(generated) && File.Exists(external));
    Write(external, new { model_config_list = new[] { new { config = new { name = WhisperModelSelection.Int4Alias, base_path = WhisperModelSelection.Int4Alias } } } });
    Check(WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias).ConfigPath == external);
    Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias, base_path = Path.Combine(model, "graph") } } });
    Check(WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias).ConfigPath == external);
    Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias, base_path = model }, new { name = WhisperModelSelection.Int4Alias, base_path = model } } });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(external, new { mediapipe_config_list = new[] { new { name = "other", base_path = model } } });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias, base_path = model + "-other" } } });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias, base_path = Path.Combine(model, "..", "outside") } } });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias } } });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(external, new { mediapipe_config_list = "invalid" });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    Write(builtIn, new { });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.DefaultAlias));
    Write(builtIn, new { mediapipe_config_list = new[] { new { name = "other" } } });
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.DefaultAlias));
    File.WriteAllText(builtIn, "[");
    Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.DefaultAlias));
    string link = Path.Combine(model, "linked");
    bool linkCreated = false;
    try { Directory.CreateSymbolicLink(link, root); linkCreated = true; }
    catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
    if (linkCreated)
    {
        Write(external, new { mediapipe_config_list = new[] { new { name = WhisperModelSelection.Int4Alias, base_path = link } } });
        Reject(() => WhisperModelSelection.Resolve(root, WhisperModelSelection.Int4Alias));
    }
    else Console.WriteLine("Link check skipped: directory symlink creation unavailable.");
    Console.WriteLine($"{passed} checks passed.");
}
finally { Directory.Delete(root, true); }