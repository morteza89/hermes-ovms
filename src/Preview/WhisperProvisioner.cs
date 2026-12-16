using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

internal static class WhisperProvisioner
{
    private const string Alias = "whisper-large-v3-int4-ov";
    private const int Attempts = 3;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(15);
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "huggingface.co", "cdn-lfs.huggingface.co", "cdn-lfs-us-1.hf.co", "us.aws.cdn.hf.co",
        "cas-bridge.xethub.hf.co", "transfer.xethub.hf.co"
    };

    internal sealed record Dependencies(HttpMessageHandler Handler,
        Func<string, string, CancellationToken, Task> GenerateGraph,
        IReadOnlyList<PinnedModelMember> Members,
        string GraphSha256);

    internal static async Task EnsureAsync(string root, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Installation root must be absolute.", nameof(root));
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string relative = Path.GetRelativePath(localAppData, Path.GetFullPath(root));
        if (relative == "." || Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Installation root must be a directory under LocalApplicationData.", nameof(root));
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            Credentials = null, AutomaticDecompression = DecompressionMethods.None
        };
        await EnsureAsync(root, token, new(handler, GenerateGraphAsync, WhisperProvisioningManifest.Members, WhisperProvisioningManifest.GraphSha256));
    }

    internal static async Task EnsureAsync(string root, CancellationToken token, Dependencies dependencies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Installation root must be absolute.", nameof(root));
        token.ThrowIfCancellationRequested();
        root = Path.GetFullPath(root);
        CheckPath(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Installation root does not exist: " + root);
        string models = Path.Combine(root, "ovms-models");
        CheckPath(models);
        Directory.CreateDirectory(models);
        CheckPath(models);
        string model = Path.Combine(models, Alias);
        string config = Path.Combine(models, "whisper.json");
        CheckPath(model);
        CheckPath(config);
        if (Directory.Exists(config)) throw new IOException("Whisper configuration path is a directory; preserve it and choose or repair the configuration before provisioning: " + config);
        if (File.Exists(config)) ValidateConfig(root);

        string stage = Path.Combine(models, ".whisper-stage-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(stage) || File.Exists(stage)) throw new IOException("Provisioning staging path already exists.");
        Directory.CreateDirectory(stage);
        try
        {
            string stagedModel = Path.Combine(stage, "model");
            Directory.CreateDirectory(stagedModel);
            using var client = new HttpClient(dependencies.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            bool existing = Directory.Exists(model);
            if (existing)
            {
                await VerifySnapshotAsync(model, dependencies.Members, token);
            }
            else
            {
                if (File.Exists(model)) throw new IOException("Model path already exists and is not a directory: " + model);
                foreach (var member in dependencies.Members)
                    await DownloadAsync(client, stagedModel, Alias, WhisperProvisioningManifest.Revision, member, token);
                await VerifySnapshotAsync(stagedModel, dependencies.Members, token);
            }

            string graph = Path.Combine(model, "graph.pbtxt");
            CheckPath(graph);
            if (!File.Exists(graph))
            {
                if (Directory.Exists(graph)) throw new IOException("Graph path is already a directory: " + graph);
                if (existing)
                {
                    foreach (var member in dependencies.Members)
                    {
                        token.ThrowIfCancellationRequested();
                        File.Copy(Path.Combine(model, member.Name), Path.Combine(stagedModel, member.Name), false);
                    }
                    await VerifySnapshotAsync(stagedModel, dependencies.Members, token);
                }
                string executable = Path.Combine(root, "ovms-deployment-v1", "ovms", "ovms.exe");
                CheckPath(executable);
                await dependencies.GenerateGraph(executable, stagedModel, token);
                string stagedGraph = Path.Combine(stagedModel, "graph.pbtxt");
                CheckPath(stagedGraph);
                if (!File.Exists(stagedGraph) || new FileInfo(stagedGraph).Length == 0)
                    throw new IOException("OVMS did not generate a graph.pbtxt file.");
                await VerifyGraphAsync(stagedGraph, dependencies.GraphSha256, token);
                await VerifySnapshotAsync(stagedModel, dependencies.Members, token);
                if (existing) File.Move(stagedGraph, graph, false);
            }
            else await VerifyGraphAsync(graph, dependencies.GraphSha256, token);
            if (!existing) Directory.Move(stagedModel, model);

            if (!File.Exists(config))
            {
                string stagedConfig = Path.Combine(stage, "whisper-config.json");
                await using (var stream = new FileStream(stagedConfig, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                    await JsonSerializer.SerializeAsync(stream, new { model_config_list = Array.Empty<object>(), mediapipe_config_list = new[] { new { name = Alias, base_path = model } } }, cancellationToken: token);
                try { File.Move(stagedConfig, config, false); }
                catch (IOException) when (File.Exists(config)) { ValidateConfig(root); }
            }
            ValidateConfig(root);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }

    private static void ValidateConfig(string root)
    {
        try
        {
            var selection = WhisperModelSelection.Resolve(root, Alias);
            using var document = JsonDocument.Parse(File.ReadAllBytes(selection.ConfigPath));
            string expected = Path.GetFullPath(Path.Combine(root, "ovms-models", Alias));
            foreach (string listName in new[] { "model_config_list", "mediapipe_config_list" })
            {
                if (!document.RootElement.TryGetProperty(listName, out var list)) continue;
                foreach (var item in list.EnumerateArray())
                {
                    var config = listName == "model_config_list" ? item.GetProperty("config") : item;
                    if (config.GetProperty("name").GetString() != Alias) continue;
                    string path = Path.GetFullPath(config.GetProperty("base_path").GetString()!, Path.Combine(root, "ovms-models"));
                    if (!string.Equals(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Whisper alias does not point to the verified snapshot directory.");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        { throw new IOException("Existing ovms-models/whisper.json does not contain one safe int4 alias. Preserve it and choose or repair the configuration before provisioning.", exception); }
    }

    internal static async Task VerifySnapshotAsync(string directory, IReadOnlyList<PinnedModelMember> members, CancellationToken token)
    {
        foreach (var member in members)
        {
            string path = Path.Combine(directory, member.Name);
            CheckPath(path);
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                if (stream.Length != member.Size || !Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(member.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Model member does not match the pinned snapshot: " + path);
            }
            catch (FileNotFoundException exception)
            { throw new InvalidDataException("Model member is missing; existing data was preserved: " + path, exception); }
        }
    }

    internal static async Task VerifyGraphAsync(string path, string expected, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (!Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Model graph does not match the reviewed OVMS graph; existing data was preserved.");
    }

    internal static async Task DownloadAsync(HttpClient client, string stage, string alias, string revision, PinnedModelMember member, CancellationToken token, TimeSpan? timeout = null, Action<long, long>? progress = null, TimeSpan? idleTimeout = null)
    {
        string path = Path.Combine(stage, member.Name);
        if (OfflineInputFiles.ImportDirectory() is { } import)
        {
            string source = Path.Combine(import, alias, member.Name);
            CheckPath(source);
            await OfflineInputFiles.CopyVerifiedAsync(source, path, member.Size, member.Sha256, token);
            return;
        }
        Exception? last = null;
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout ?? AttemptTimeout);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            try
            {
                var uri = new Uri($"https://huggingface.co/OpenVINO/{alias}/resolve/{revision}/{Uri.EscapeDataString(member.Name)}");
                if (idleTimeout.HasValue) idle.CancelAfter(idleTimeout.Value);
                using var response = await GetAsync(client, uri, idle.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != member.Size)
                    throw new InvalidDataException("Unexpected download size for " + member.Name);
                await using var input = await response.Content.ReadAsStreamAsync(idle.Token);
                await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[81920];
                long total = 0;
                long reported = 0;
                int count;
                while (true)
                {
                    if (idleTimeout.HasValue) idle.CancelAfter(idleTimeout.Value);
                    count = await input.ReadAsync(buffer, idle.Token);
                    if (count == 0) break;
                    total += count;
                    if (total > member.Size) throw new InvalidDataException("Download exceeds expected size for " + member.Name);
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
                    if (progress != null && total - reported >= (512L << 20)) { reported = total; progress(total, member.Size); }
                }
                if (total != member.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(member.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Download does not match pinned snapshot: " + member.Name);
                return;
            }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                last = exception;
            }
        }
        token.ThrowIfCancellationRequested();
        throw new IOException($"Could not download verified model member {member.Name} after {Attempts} attempts.", last);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !AllowedHosts.Contains(uri.IdnHost))
                throw new InvalidDataException("Download redirect is not an approved HTTPS Hugging Face endpoint.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location == null || redirects == 5) throw new IOException("Invalid or excessive model download redirects.");
            uri = new Uri(uri, location);
        }
        throw new IOException("Excessive model download redirects.");
    }

    private static async Task GenerateGraphAsync(string executable, string directory, CancellationToken token)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("Installed OVMS executable not found.", executable);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        foreach (string argument in new[] { "--configure", "--model_path", directory, "--task", "speech2text", "--target_device", "GPU" })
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

    internal static void CheckPath(string path)
    {
        string full = Path.GetFullPath(path);
        string current = Path.GetPathRoot(full)!;
        foreach (string part in full[current.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (part.Length == 0) continue;
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked provisioning paths are not supported: " + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}