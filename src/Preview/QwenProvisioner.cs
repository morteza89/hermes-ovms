using System.Diagnostics;
using System.Net;

internal static class QwenProvisioner
{
    internal sealed record Dependencies(HttpMessageHandler Handler,
        Func<string, string, CancellationToken, Task> GenerateGraph,
        IReadOnlyList<PinnedModelMember> Members, string GraphSha256);

    internal static async Task EnsureAsync(string root, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            Credentials = null, AutomaticDecompression = DecompressionMethods.None
        };
        await EnsureAsync(root, token, new(handler, GenerateGraphAsync, QwenProvisioningManifest.Members, QwenProvisioningManifest.GraphSha256));
    }

    internal static async Task EnsureAsync(string root, CancellationToken token, Dependencies dependencies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Installation root must be absolute.", nameof(root));
        root = Path.GetFullPath(root);
        WhisperProvisioner.CheckPath(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Installation root does not exist.");
        string models = Path.Combine(root, "ovms-models");
        WhisperProvisioner.CheckPath(models);
        Directory.CreateDirectory(models);
        WhisperProvisioner.CheckPath(models);
        string model = Path.Combine(models, QwenModelCatalog.LargeAlias);
        string catalog = Path.Combine(models, "llm.json");
        WhisperProvisioner.CheckPath(model);
        WhisperProvisioner.CheckPath(catalog);
        if (File.Exists(catalog)) QwenModelCatalog.Verify(root);
        if (Directory.Exists(catalog)) throw new IOException("LLM catalog path is a directory; existing data was preserved.");

        string stage = Path.Combine(models, ".qwen-stage-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(stage)) throw new IOException("Qwen staging path already exists; existing data was preserved.");
        Directory.CreateDirectory(stage);
        try
        {
            string stagedModel = Path.Combine(stage, "model");
            Directory.CreateDirectory(stagedModel);
            using var client = new HttpClient(dependencies.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            bool existing = Directory.Exists(model);
            if (existing) await WhisperProvisioner.VerifySnapshotAsync(model, dependencies.Members, token);
            else
            {
                if (File.Exists(model)) throw new IOException("Qwen model path is not a directory; existing data was preserved.");
                foreach (var member in dependencies.Members)
                {
                    Console.WriteLine("Downloading Qwen 27B: " + member.Name);
                    await WhisperProvisioner.DownloadAsync(client, stagedModel, QwenModelCatalog.LargeAlias, QwenProvisioningManifest.Revision, member, token,
                        TimeSpan.FromHours(12), (current, total) => Console.WriteLine($"Qwen 27B {member.Name}: {current:N0} / {total:N0} bytes"), TimeSpan.FromMinutes(2));
                }
                await WhisperProvisioner.VerifySnapshotAsync(stagedModel, dependencies.Members, token);
            }

            string graph = Path.Combine(model, "graph.pbtxt");
            WhisperProvisioner.CheckPath(graph);
            if (!File.Exists(graph))
            {
                if (Directory.Exists(graph)) throw new IOException("Qwen graph path is a directory; existing data was preserved.");
                if (existing)
                {
                    foreach (var member in dependencies.Members)
                    {
                        token.ThrowIfCancellationRequested();
                        File.Copy(Path.Combine(model, member.Name), Path.Combine(stagedModel, member.Name), false);
                    }
                    await WhisperProvisioner.VerifySnapshotAsync(stagedModel, dependencies.Members, token);
                }
                string executable = Path.Combine(root, "ovms-deployment-v1", "ovms", "ovms.exe");
                WhisperProvisioner.CheckPath(executable);
                await dependencies.GenerateGraph(executable, stagedModel, token);
                string stagedGraph = Path.Combine(stagedModel, "graph.pbtxt");
                WhisperProvisioner.CheckPath(stagedGraph);
                await WhisperProvisioner.VerifyGraphAsync(stagedGraph, dependencies.GraphSha256, token);
                await WhisperProvisioner.VerifySnapshotAsync(stagedModel, dependencies.Members, token);
                if (existing) File.Move(stagedGraph, graph, false);
            }
            else await WhisperProvisioner.VerifyGraphAsync(graph, dependencies.GraphSha256, token);
            if (!existing) Directory.Move(stagedModel, model);
            QwenModelCatalog.Ensure(root);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    internal static Task VerifyAsync(string root, CancellationToken token) =>
        VerifyAsync(root, token, QwenProvisioningManifest.Members, QwenProvisioningManifest.GraphSha256);

    internal static async Task VerifyAsync(string root, CancellationToken token, IReadOnlyList<PinnedModelMember> members, string graphSha256)
    {
        WhisperProvisioner.CheckPath(root);
        string models = Path.Combine(root, "ovms-models");
        string model = Path.Combine(models, QwenModelCatalog.LargeAlias);
        WhisperProvisioner.CheckPath(model);
        WhisperProvisioner.CheckPath(Path.Combine(models, "llm.json"));
        WhisperProvisioner.CheckPath(Path.Combine(model, "graph.pbtxt"));
        QwenModelCatalog.Verify(root);
        await WhisperProvisioner.VerifySnapshotAsync(model, members, token);
        await WhisperProvisioner.VerifyGraphAsync(Path.Combine(model, "graph.pbtxt"), graphSha256, token);
    }

    private static async Task GenerateGraphAsync(string executable, string directory, CancellationToken token)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("Installed OVMS executable not found.", executable);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        foreach (string argument in new[] { "--configure", "--model_path", directory, "--task", "text_generation", "--target_device", "GPU", "--cache_size", "1", "--max_num_seqs", "1" })
            start.ArgumentList.Add(argument);
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        using var process = Process.Start(start) ?? throw new IOException("Could not start OVMS graph generation.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            finally { await process.WaitForExitAsync(CancellationToken.None); }
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"OVMS graph generation failed with exit code {process.ExitCode}.");
    }
}