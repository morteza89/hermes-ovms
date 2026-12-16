using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args.Length == 0)
{
    await Tests.RunAsync();
    return 0;
}

if (args.Length != 2 || args[0] is not ("--live" or "--live-qwen") || !Path.IsPathFullyQualified(args[1]))
{
    Console.Error.WriteLine("Usage: WhisperProvisioningTests [--live|--live-qwen <absolute-root>]");
    return 2;
}

if (args[0] == "--live-qwen")
{
    await QwenProvisioner.EnsureAsync(args[1], default);
    await QwenProvisioner.VerifyAsync(args[1], default);
}
else await WhisperProvisioner.EnsureAsync(args[1], default);
string graphPath = Path.Combine(args[1], "ovms-models", args[0] == "--live-qwen" ? QwenModelCatalog.LargeAlias : "whisper-large-v3-int4-ov", "graph.pbtxt");
using (var graph = File.OpenRead(graphPath))
    Console.WriteLine("GRAPH_SHA256 " + Convert.ToHexString(SHA256.HashData(graph)));
Console.WriteLine("PASS live " + args[1]);
return 0;

internal static class Tests
{
    private const string Alias = "whisper-large-v3-int4-ov";
    private static readonly byte[] Data = Encoding.UTF8.GetBytes("verified model");
    private static readonly PinnedModelMember[] Members = [new("model.bin", Data.Length, Convert.ToHexString(SHA256.HashData(Data)))];

    internal static async Task RunAsync()
    {
        foreach (var test in new Func<string, Task>[] { InstallAndReuse, OfflineImport, ExistingGraphGeneration, ExistingConfig, TamperedSnapshot, TamperedGraph, InvalidConfig, WrongConfigPath, BadRedirect, BadDownload, Retry, StalledDownload, Cancelled, FailedGraph, QwenInstallAndReuse, QwenTamperedSnapshot, QwenConflictPreserved, QwenBadGraph })
        {
            string root = Path.Combine(Path.GetTempPath(), "whisper-provisioning-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try { await test(root); Console.WriteLine("PASS " + test.Method.Name); }
            finally { Directory.Delete(root, true); }
        }
    }

    private static WhisperProvisioner.Dependencies Setup(FakeHttp http, Func<string, string, CancellationToken, Task>? graph = null) =>
        new(http, graph ?? ((_, directory, token) => File.WriteAllTextAsync(Path.Combine(directory, "graph.pbtxt"), "graph", token)), Members, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("graph"))));

    private static string Model(string root) => Path.Combine(root, "ovms-models", Alias);
    private static string Config(string root) => Path.Combine(root, "ovms-models", "whisper.json");
    private static string QwenModel(string root) => Path.Combine(root, "ovms-models", QwenModelCatalog.LargeAlias);
    private static string QwenGraphHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("graph")));
    private static QwenProvisioner.Dependencies QwenSetup(FakeHttp http, Func<string, string, CancellationToken, Task>? graph = null) =>
        new(http, graph ?? ((_, directory, token) => File.WriteAllTextAsync(Path.Combine(directory, "graph.pbtxt"), "graph", token)), Members, QwenGraphHash);
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Fails(Func<Task> action)
    {
        try { await action(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException) { return; }
        throw new Exception("Expected an IOException.");
    }

    private static async Task InstallAndReuse(string root)
    {
        var http = new FakeHttp(request => request.RequestUri!.Host == "huggingface.co"
            ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://us.aws.cdn.hf.co/file") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        int graphs = 0;
        var dependencies = Setup(http, async (_, directory, token) => { graphs++; await File.WriteAllTextAsync(Path.Combine(directory, "graph.pbtxt"), "graph", token); });
        await WhisperProvisioner.EnsureAsync(root, default, dependencies);
        Check(File.ReadAllBytes(Path.Combine(Model(root), "model.bin")).SequenceEqual(Data), "Model bytes differ.");
        using (var document = JsonDocument.Parse(File.ReadAllText(Config(root))))
            Check(document.RootElement.GetProperty("mediapipe_config_list")[0].GetProperty("base_path").GetString() == Model(root), "Wrong configuration path.");
        string config = File.ReadAllText(Config(root));
        await WhisperProvisioner.EnsureAsync(root, default, dependencies);
        Check(http.Count == 2 && graphs == 1 && File.ReadAllText(Config(root)) == config, "Reuse changed existing data or repeated work.");
        Check(!Directory.EnumerateDirectories(Path.Combine(root, "ovms-models"), ".whisper-stage-*").Any(), "Staging directory leaked.");
    }

    private static async Task OfflineImport(string root)
    {
        var before=Environment.GetEnvironmentVariable("HERMES_OVMS_IMPORT");
        var import=Directory.CreateDirectory(Path.Combine(root,"import"));
        var source=Directory.CreateDirectory(Path.Combine(import.FullName,Alias));
        var stage=Directory.CreateDirectory(Path.Combine(root,"stage"));
        File.WriteAllBytes(Path.Combine(source.FullName,"model.bin"),Data);
        var http=new FakeHttp(_=>throw new Exception("Offline imports must not fall back to the network."));
        using var client=new HttpClient(http);
        try
        {
            Environment.SetEnvironmentVariable("HERMES_OVMS_IMPORT",import.FullName);
            await WhisperProvisioner.DownloadAsync(client,stage.FullName,Alias,"fixture",Members[0],default);
            Check(File.ReadAllBytes(Path.Combine(stage.FullName,"model.bin")).SequenceEqual(Data),"Offline bytes differ.");
            File.Delete(Path.Combine(stage.FullName,"model.bin"));
            File.WriteAllBytes(Path.Combine(source.FullName,"model.bin"),new byte[Data.Length]);
            await Fails(()=>WhisperProvisioner.DownloadAsync(client,stage.FullName,Alias,"fixture",Members[0],default));
            Check(http.Count==0,"Bad offline input fell back to network.");
        }
        finally{Environment.SetEnvironmentVariable("HERMES_OVMS_IMPORT",before);}
    }

    private static async Task QwenInstallAndReuse(string root)
    {
        var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        var dependencies = QwenSetup(http);
        await QwenProvisioner.EnsureAsync(root, default, dependencies);
        await QwenProvisioner.VerifyAsync(root, default, Members, QwenGraphHash);
        Check(File.ReadAllBytes(Path.Combine(QwenModel(root), "model.bin")).SequenceEqual(Data), "Qwen model bytes differ.");
        string catalog = File.ReadAllText(Path.Combine(root, "ovms-models", "llm.json"));
        await QwenProvisioner.EnsureAsync(root, default, dependencies);
        Check(http.Count == 1 && File.ReadAllText(Path.Combine(root, "ovms-models", "llm.json")) == catalog, "Qwen reuse changed data or downloaded again.");
    }

    private static async Task QwenTamperedSnapshot(string root)
    {
        Directory.CreateDirectory(QwenModel(root));
        string file = Path.Combine(QwenModel(root), "model.bin");
        File.WriteAllText(file, "modified");
        await Fails(() => QwenProvisioner.EnsureAsync(root, default, QwenSetup(new FakeHttp(_ => throw new Exception("Unexpected network request.")))));
        Check(File.ReadAllText(file) == "modified", "Changed Qwen model was overwritten.");
    }

    private static async Task QwenConflictPreserved(string root)
    {
        string models = Path.Combine(root, "ovms-models");
        Directory.CreateDirectory(models);
        string catalog = Path.Combine(models, "llm.json");
        File.WriteAllText(catalog, "{}");
        await Fails(() => QwenProvisioner.EnsureAsync(root, default, QwenSetup(new FakeHttp(_ => throw new Exception("Unexpected network request.")))));
        Check(File.ReadAllText(catalog) == "{}" && !Directory.Exists(QwenModel(root)), "Existing catalog was changed.");
    }

    private static async Task QwenBadGraph(string root)
    {
        var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        await Fails(() => QwenProvisioner.EnsureAsync(root, default, QwenSetup(http, (_, directory, token) => File.WriteAllTextAsync(Path.Combine(directory, "graph.pbtxt"), "wrong", token))));
        Check(!Directory.Exists(QwenModel(root)) && !File.Exists(Path.Combine(root, "ovms-models", "llm.json")), "Invalid Qwen graph was published.");
    }

    private static async Task ExistingGraphGeneration(string root)
    {
        Directory.CreateDirectory(Model(root));
        File.WriteAllBytes(Path.Combine(Model(root), "model.bin"), Data);
        var http = new FakeHttp(_ => throw new Exception("Unexpected network request."));
        await WhisperProvisioner.EnsureAsync(root, default, Setup(http));
        Check(File.ReadAllText(Path.Combine(Model(root), "graph.pbtxt")) == "graph", "Graph missing.");
        Check(http.Count == 0, "Existing snapshot was downloaded again.");
    }

    private static async Task TamperedSnapshot(string root)
    {
        Directory.CreateDirectory(Model(root));
        string file = Path.Combine(Model(root), "model.bin");
        File.WriteAllText(file, "tampered");
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(new FakeHttp(_ => throw new Exception("Unexpected request.")))));
        Check(File.ReadAllText(file) == "tampered" && !File.Exists(Config(root)), "Tampered data changed.");
    }

    private static async Task TamperedGraph(string root)
    {
        Directory.CreateDirectory(Model(root));
        File.WriteAllBytes(Path.Combine(Model(root), "model.bin"), Data);
        string graph = Path.Combine(Model(root), "graph.pbtxt");
        File.WriteAllText(graph, "user graph");
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(new FakeHttp(_ => throw new Exception("Unexpected request.")))));
        Check(File.ReadAllText(graph) == "user graph" && !File.Exists(Config(root)), "Changed graph was modified or accepted.");
    }

    private static async Task ExistingConfig(string root)
    {
        Directory.CreateDirectory(Model(root));
        File.WriteAllBytes(Path.Combine(Model(root), "model.bin"), Data);
        File.WriteAllText(Path.Combine(Model(root), "graph.pbtxt"), "graph");
        string config = JsonSerializer.Serialize(new { model_config_list = new[] { new { config = new { name = Alias, base_path = Model(root) } } } });
        File.WriteAllText(Config(root), config);
        await WhisperProvisioner.EnsureAsync(root, default, Setup(new FakeHttp(_ => throw new Exception("Unexpected request.")), (_, _, _) => throw new Exception("Unexpected graph generation.")));
        Check(File.ReadAllText(Config(root)) == config && File.ReadAllText(Path.Combine(Model(root), "graph.pbtxt")) == "graph", "Existing configuration or graph changed.");
    }

    private static async Task InvalidConfig(string root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config(root))!);
        File.WriteAllText(Config(root), "{\"other\":true}");
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(new FakeHttp(_ => throw new Exception("Unexpected request.")))));
        Check(File.ReadAllText(Config(root)) == "{\"other\":true}" && !Directory.Exists(Model(root)), "Invalid config changed.");
    }

    private static async Task BadRedirect(string root)
    {
        var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://attacker.example/file") } });
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(http)));
        Check(http.Count <= 3 && !Directory.Exists(Model(root)), "Unapproved redirect was followed or model published.");
    }

    private static async Task WrongConfigPath(string root)
    {
        Directory.CreateDirectory(Model(root));
        string config = JsonSerializer.Serialize(new { mediapipe_config_list = new[] { new { name = Alias, base_path = Path.Combine(Model(root), "other") } } });
        File.WriteAllText(Config(root), config);
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(new FakeHttp(_ => throw new Exception("Unexpected request.")))));
        Check(File.ReadAllText(Config(root)) == config, "Config with wrong base path changed.");
    }

    private static async Task BadDownload(string root)
    {
        var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("wrong bytes")) });
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(http)));
        Check(http.Count == 3 && !Directory.Exists(Model(root)), "Invalid download was published or retries unbounded.");
    }

    private static async Task Cancelled(string root)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try { await WhisperProvisioner.EnsureAsync(root, cancellation.Token, Setup(new FakeHttp(_ => throw new Exception("Unexpected request.")))); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Cancellation was not propagated.");
    }

    private static async Task Retry(string root)
    {
        int requests = 0;
        var http = new FakeHttp(_ => ++requests == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        await WhisperProvisioner.EnsureAsync(root, default, Setup(http));
        Check(requests == 2 && File.Exists(Config(root)), "A transient failure did not recover.");
    }

    private static async Task StalledDownload(string root)
    {
        using var handler = new StallOnceHttp();
        using var client = new HttpClient(handler);
        await WhisperProvisioner.DownloadAsync(client, root, Alias, "revision", Members[0], default, TimeSpan.FromSeconds(5), idleTimeout: TimeSpan.FromMilliseconds(50));
        Check(handler.Count == 2 && File.ReadAllBytes(Path.Combine(root, "model.bin")).SequenceEqual(Data), "A stalled download did not retry successfully.");
    }

    private static async Task FailedGraph(string root)
    {
        var http = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        await Fails(() => WhisperProvisioner.EnsureAsync(root, default, Setup(http, (_, _, _) => throw new IOException("graph failure"))));
        Check(!Directory.Exists(Model(root)) && !File.Exists(Config(root)), "Failed graph generation published a model.");
        Check(!Directory.EnumerateDirectories(Path.Combine(root, "ovms-models"), ".whisper-stage-*").Any(), "Failed staging directory leaked.");
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Count++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StallOnceHttp : HttpMessageHandler
    {
        internal int Count { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            if (Count == 1) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) };
        }
    }
}