using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HermesOvms.RuntimeManager;
using Microsoft.Win32.SafeHandles;

if (args.Length != 0) return await Fixture.Child(args);
return await Cases.Run();

internal static class Fixture
{
    internal const string Secret = "PRIVATE-TRANSCRIPT-AND-CREDENTIAL";
    internal static async Task<int> Child(string[] args)
    {
        if (args is ["--idle-worker"]) { Console.ReadLine(); return 0; }
        if (args is ["--hold-in", var home])
        {
            File.WriteAllText(Path.Combine(home, "hold-" + Environment.ProcessId), "");
            await Task.Delay(Timeout.Infinite); return 0;
        }
        if (args is ["--hold"])
        {
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("HERMES_HOME")!, "hold-" + Environment.ProcessId), "");
            await Task.Delay(Timeout.Infinite); return 0;
        }
        if (args is ["--manager-crash-host", var graphConfig, var restPort, var grpcPort, var modelAlias, var readyFile])
            return await CrashHost(graphConfig, int.Parse(restPort), int.Parse(grpcPort), modelAlias, readyFile);
        if (args is ["--enrollment-crash-host", var enrollmentConfig, var enrollmentRest, var enrollmentGrpc, var enrollmentAlias, var enrollmentReady, var enrollmentHome])
            return await CrashHost(enrollmentConfig, int.Parse(enrollmentRest), int.Parse(enrollmentGrpc), enrollmentAlias, enrollmentReady, enrollmentHome);
        if (args is ["--manager-crash-window", var windowConfig, var windowRest, var windowGrpc, var windowAlias, var windowReady])
            return await CrashWindowHost(windowConfig, int.Parse(windowRest), int.Parse(windowGrpc), windowAlias, windowReady);
        if (args is ["--inherit-probe", var probeName, var probeValue]) { Console.Write(Inherited(probeName, probeValue)); return 0; }
        if (args is ["--audio-device-enrollment-probe", var audioHome, var audioCli, var audioWorker]) return await Cases.AudioDeviceProbe(audioHome, audioCli, audioWorker);
        if (args is ["--console-enrollment-host", var consoleMode]) return await Cases.ConsoleEnrollmentHost(consoleMode);
        if (args is ["--console-enrollment-worker", var eventName, var eventValue])
        {
            var consoleHome = Environment.GetEnvironmentVariable("HERMES_HOME")!;
            var processes = new uint[256];
            uint count = GetConsoleProcessList(processes, (uint)processes.Length);
            var output = JsonSerializer.Serialize(new { processes = processes.Take((int)Math.Min(count, (uint)processes.Length)),
                inputConsole = GetConsoleMode(GetStdHandle(-10), out _), outputConsole = GetConsoleMode(GetStdHandle(-11), out _),
                errorConsole = GetConsoleMode(GetStdHandle(-12), out _),
                wroteConsole = WriteConsoleW(GetStdHandle(-11), "console probe", 13, out uint written, IntPtr.Zero) && written == 13,
                inherited = Inherited(eventName, eventValue) });
            File.WriteAllText(Path.Combine(consoleHome, "console-result.tmp"), output);
            File.Move(Path.Combine(consoleHome, "console-result.tmp"), Path.Combine(consoleHome, "console-result"));
            await Task.Delay(Timeout.Infinite); return 0;
        }
        if (args is ["--enrolled-worker"]) return await EnrolledWorker.Run();
        if (args is ["--llm-worker"]) return await LlmWorker.Run();
        if (args.Length != 10 || args[0] != "--config_path" || args[2] != "--rest_bind_address" || args[3] != "127.0.0.1" ||
            args[4] != "--rest_port" || args[6] != "--grpc_bind_address" || args[7] != "127.0.0.1" || args[8] != "--port") return 81;
        var path = args[1];
        if (File.Exists(path + ".launch") && (Environment.CurrentDirectory != Path.GetDirectoryName(Environment.ProcessPath) ||
            Environment.GetEnvironmentVariable("PATH") != Environment.SystemDirectory ||
            Environment.GetEnvironmentVariable("SystemRoot") != Path.GetDirectoryName(Environment.SystemDirectory) ||
            Environment.GetEnvironmentVariable("PYTHONDONTWRITEBYTECODE") != "1" ||
            Environment.GetEnvironmentVariable("HERMES_FIXTURE_PARENT_ONLY") != null)) return 83;
        string alias = Path.GetFileNameWithoutExtension(path);
        if (File.Exists(path + ".inherit") && File.ReadAllText(path + ".inherit").Split(' ') is [var name, var value])
            File.WriteAllText(path + ".inherited", Inherited(name, value).ToString());
        Console.WriteLine(Secret); Console.Error.WriteLine(Secret);
        await File.AppendAllTextAsync(path + ".pids", Environment.ProcessId + "\n");
        if (File.Exists(path + ".spawnhold"))
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--hold-in \"" + Path.GetDirectoryName(path)! + "\"")
                { UseShellExecute = false, CreateNoWindow = true });
        if (File.Exists(path + ".exit")) return 82;
        _ = Task.Run(() =>
        {
            if (Console.In.ReadLine() == null) { File.WriteAllText(path + ".eof", ""); Environment.Exit(0); }
        });
        if (File.Exists(path + ".idle")) await Task.Delay(Timeout.Infinite);
        using var rest = new TcpListener(IPAddress.Loopback, int.Parse(args[5]));
        using var grpc = new TcpListener(IPAddress.Loopback, int.Parse(args[9]));
        rest.Start(); grpc.Start();
        while (true)
        {
            var client = await rest.AcceptTcpClientAsync();
            _ = Reply(client, path, alias);
        }
    }

    private static async Task Reply(TcpClient client, string path, string alias)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            if (await reader.ReadLineAsync() != "GET /v1/models HTTP/1.1") return;
            while (await reader.ReadLineAsync() is { Length: > 0 }) { }
            string id = File.Exists(path + ".unready") ? "unavailable" : alias;
            var body = JsonSerializer.Serialize(new { data = new[] { new { id } }, ignored = Secret });
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
        }
        catch (IOException) { }
    }

    private static async Task<int> CrashHost(string graphConfig, int restPort, int grpcPort, string modelAlias, string readyFile, string? enrollmentHome = null)
    {
        var config = new ServiceDefinition(1, ServiceKind.Whisper, Environment.ProcessPath!, graphConfig, restPort, grpcPort,
            modelAlias, "GPU", TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(500), 0, TimeSpan.FromMilliseconds(180), modelAlias);
        var log = new RuntimeLog();
        await using var manager = new ServiceSupervisor(config, new ExactApproval(config), log);
        await manager.StartAsync(CancellationToken.None);
        await using var enrollment = enrollmentHome == null ? null : await WorkerEnrollment.StartAsync(manager,
            new WorkerLaunch(Environment.ProcessPath!, ["--hold"], Environment.ProcessPath!, enrollmentHome,
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Environment.ProcessPath!))), TimeSpan.FromSeconds(10)),
            CancellationToken.None);
        var observed = manager.ObserveReadyChild(manager.Current!);
        File.WriteAllText(readyFile, observed.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    [DllImport("kernelbase")] private static extern bool CompareObjectHandles(IntPtr first, IntPtr second);
    [DllImport("kernel32", SetLastError = true)] private static extern uint GetConsoleProcessList([Out] uint[] processes, uint length);
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr GetStdHandle(int standardHandle);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WriteConsoleW(IntPtr handle, string text, uint length, out uint written, IntPtr reserved);

    // True only if the parent's handle value names the same kernel object in this process, i.e. it was inherited.
    private static bool Inherited(string name, string value)
    {
        using var opened = EventWaitHandle.OpenExisting(name);
        return CompareObjectHandles(new IntPtr(long.Parse(value, System.Globalization.CultureInfo.InvariantCulture)),
            opened.SafeWaitHandle.DangerousGetHandle());
    }

    // Parks the supervisor after CreateProcess but before resume, i.e. where a post-hoc job assignment would still be pending.
    private static async Task<int> CrashWindowHost(string graphConfig, int restPort, int grpcPort, string modelAlias, string readyFile)
    {
        var config = new ServiceDefinition(1, ServiceKind.Whisper, Environment.ProcessPath!, graphConfig, restPort, grpcPort,
            modelAlias, "GPU", TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(500), 0, TimeSpan.FromMilliseconds(180), modelAlias);
        SupervisorHooks.Set("launchObserved", new Action<int, SafeHandle, SafeHandle>((pid, _, _) =>
        {
            File.WriteAllText(readyFile, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Thread.Sleep(Timeout.Infinite);
        }));
        var manager = new ServiceSupervisor(config, new ExactApproval(config), new RuntimeLog());
        _ = manager.StartAsync(CancellationToken.None);
        await Task.Delay(Timeout.Infinite);
        return 0;
    }
}

internal static class SupervisorHooks
{
    internal static void Set(string field, object? value) =>
        (typeof(ServiceSupervisor).GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("Missing supervisor seam " + field)).SetValue(null, value);
}

// Independent stand-in for the plugin resolver: authenticates the manager from the record before sending any bytes.
internal static class EnrolledWorker
{
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    internal static async Task<int> Run()
    {
        var home = Environment.GetEnvironmentVariable("HERMES_HOME")!;
        var observed = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? "");
        File.WriteAllText(Path.Combine(home, "worker.env"), JsonSerializer.Serialize(observed));
        string result;
        try
        {
            var path = Path.Combine(home, WorkerEnrollment.RecordName);
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20))) while (!File.Exists(path)) await Task.Delay(20, limit.Token);
            using var policy = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            var root = policy.RootElement;
            if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("worker").GetInt32() != Environment.ProcessId) return 91;
            var instance = Guid.ParseExact(root.GetProperty("instance").GetString()!, "N");
            if (File.Exists(Path.Combine(home, "probe-tagged")))
                File.WriteAllText(Path.Combine(home, "tagged.result"), await LlmWorker.ProbeWhisperAsync(root, instance));
            var described = await ExchangeAsync(root, instance);
            using var upload = new TcpClient();
            await upload.ConnectAsync(IPAddress.Loopback, described.Port);
            var approved = await ExchangeAsync(root, instance, described.Generation, ((IPEndPoint)upload.Client.LocalEndPoint!).Port);
            result = $"{approved.Generation:N} {approved.Port} {approved.Alias} {approved.Approved}";
        }
        catch (Exception error) { result = "error " + error.GetType().Name; }
        var temp = Path.Combine(home, "worker.result.tmp");
        File.WriteAllText(temp, result); File.Move(temp, Path.Combine(home, "worker.result"));
        if (File.Exists(Path.Combine(home, "exit-after"))) return 0;
        await Task.Delay(Timeout.Infinite); return 0;
    }

    internal static async Task<NamedPipeClientStream> ConnectAsync(JsonElement policy, Guid instance, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", "HermesOvms-" + instance.ToString("N"), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != policy.GetProperty("pid").GetUInt32())
                throw new InvalidOperationException("Unexpected manager.");
            using var manager = Process.GetProcessById((int)pid);
            var image = manager.MainModule!.FileName;
            if (!GetProcessTimes(manager.SafeHandle, out long created, out _, out _, out _) || created != policy.GetProperty("created").GetInt64() ||
                !string.Equals(image, policy.GetProperty("image").GetString(), StringComparison.OrdinalIgnoreCase) ||
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(image))) != policy.GetProperty("sha256").GetString())
                throw new InvalidOperationException("Unexpected manager.");
            pipe.ReadMode = PipeTransmissionMode.Message;
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    private static async Task<(Guid Generation, int Port, string Alias, bool Approved)> ExchangeAsync(JsonElement policy, Guid instance,
        Guid expected = default, int source = 0)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var pipe = await ConnectAsync(policy, instance, deadline.Token);
        await pipe.WriteAsync((byte[])[1, 1, .. instance.ToByteArray()], deadline.Token);
        var reply = new byte[149];
        int length = await pipe.ReadAsync(reply, deadline.Token);
        if (length is < 22 or > 149 || !pipe.IsMessageComplete || reply[0] != 1 || reply[1] != 1 || reply[20] != length - 21)
            throw new InvalidOperationException("Rejected description.");
        var generation = new Guid(reply.AsSpan(2, 16));
        int port = BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(18));
        var alias = Encoding.ASCII.GetString(reply, 21, length - 21);
        if (source == 0) return (generation, port, alias, false);
        if (generation != expected) throw new InvalidOperationException("Generation changed.");
        byte[] request = [1, 2, .. generation.ToByteArray(), (byte)source, (byte)(source >> 8)];
        await pipe.WriteAsync(request, deadline.Token);
        length = await pipe.ReadAsync(reply, deadline.Token);
        request[1] = 3;
        return (generation, port, alias, length == 20 && pipe.IsMessageComplete && reply.AsSpan(0, 20).SequenceEqual(request));
    }
}

// Stand-in for a future LLM provider client: same manager authentication, tagged frames, payload only after approval.
internal static class LlmWorker
{
    internal static byte[] Hello(Guid instance, byte? tag) =>
        tag is { } kind ? [1, 1, .. instance.ToByteArray(), kind] : [1, 1, .. instance.ToByteArray()];
    internal static byte[] Request(Guid generation, int port, byte? tag) => tag is { } kind
        ? [1, 2, .. generation.ToByteArray(), (byte)port, (byte)(port >> 8), kind] : [1, 2, .. generation.ToByteArray(), (byte)port, (byte)(port >> 8)];

    internal static async Task<(Guid Generation, int Port, string Alias)?> DescribeAsync(NamedPipeClientStream pipe, byte[] hello, CancellationToken token)
    {
        try
        {
            await pipe.WriteAsync(hello, token);
            var reply = new byte[149];
            int length = await pipe.ReadAsync(reply, token);
            if (length == 0) return null;
            if (length is < 22 or > 149 || !pipe.IsMessageComplete || reply[0] != 1 || reply[1] != 1 || reply[20] != length - 21)
                throw new InvalidOperationException("Malformed description.");
            return (new Guid(reply.AsSpan(2, 16)), BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(18)), Encoding.ASCII.GetString(reply, 21, length - 21));
        }
        catch (IOException) { return null; }
    }

    internal static async Task<bool> ApproveAsync(NamedPipeClientStream pipe, byte[] request, CancellationToken token)
    {
        try
        {
            await pipe.WriteAsync(request, token);
            var reply = new byte[64];
            int length = await pipe.ReadAsync(reply, token);
            request[1] = 3;
            return length == request.Length && pipe.IsMessageComplete && reply.AsSpan(0, length).SequenceEqual(request);
        }
        catch (IOException) { return false; }
    }

    private static async Task<TcpClient> Dial(int port, CancellationToken token)
    {
        var client = new TcpClient();
        try { await client.ConnectAsync(IPAddress.Loopback, port, token); return client; }
        catch { client.Dispose(); throw; }
    }
    private static int Local(TcpClient client) => ((IPEndPoint)client.Client.LocalEndPoint!).Port;

    private static async Task<T> Session<T>(JsonElement policy, Guid instance, Func<NamedPipeClientStream, CancellationToken, Task<T>> body)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var pipe = await EnrolledWorker.ConnectAsync(policy, instance, deadline.Token);
        return await body(pipe, deadline.Token);
    }

    // Run by the Whisper fixture worker against its own Whisper pipe.
    internal static async Task<string> ProbeWhisperAsync(JsonElement policy, Guid instance)
    {
        var hello = await Session(policy, instance, async (pipe, token) => await DescribeAsync(pipe, Hello(instance, WorkerPipe.LlmTag), token) == null);
        var approve = await Session(policy, instance, async (pipe, token) =>
        {
            var described = await DescribeAsync(pipe, Hello(instance, null), token) ?? throw new InvalidOperationException("No description.");
            using var upload = await Dial(described.Port, token);
            return await ApproveAsync(pipe, Request(described.Generation, Local(upload), WorkerPipe.LlmTag), token);
        });
        return $"hello={(hello ? "rejected" : "accepted")} approve={approve}";
    }

    internal static async Task<int> Run()
    {
        var home = Environment.GetEnvironmentVariable("HERMES_HOME")!;
        var results = new List<string>();
        try
        {
            var path = Path.Combine(home, WorkerEnrollment.LlmRecordName);
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20))) while (!File.Exists(path)) await Task.Delay(20, limit.Token);
            using var record = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            var policy = record.RootElement;
            if (policy.GetProperty("version").GetInt32() != 1 || policy.GetProperty("service").GetString() != "llm" ||
                policy.GetProperty("worker").GetInt32() != Environment.ProcessId) return 91;
            var instance = Guid.ParseExact(policy.GetProperty("instance").GetString()!, "N");
            const byte tag = WorkerPipe.LlmTag;

            async Task<(Guid Generation, int Port, string Alias)> Describe(NamedPipeClientStream pipe, CancellationToken token) =>
                await DescribeAsync(pipe, Hello(instance, tag), token) ?? throw new InvalidOperationException("No description.");
            async Task<bool> Probe(int port, Func<(Guid Generation, int Port, string Alias), int, byte[]> request) =>
                await Session(policy, instance, async (pipe, token) =>
                {
                    var described = await Describe(pipe, token);
                    using var upload = await Dial(port == 0 ? described.Port : port, token);
                    bool approved = await ApproveAsync(pipe, request(described, Local(upload)), token);
                    if (approved) await upload.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Fixture.Secret), token);
                    return approved;
                });
            string? Setting(string name) => File.Exists(Path.Combine(home, name)) ? File.ReadAllText(Path.Combine(home, name)) : null;

            foreach (var (name, hello) in new[] { ("untagged", Hello(instance, null)), ("wrongtag", Hello(instance, 0x57)) })
                results.Add(name + "=" + (await Session(policy, instance, (pipe, token) => DescribeAsync(pipe, hello, token)) == null ? "rejected" : "accepted"));
            results.Add("untaggedapprove=" + await Probe(0, (described, source) => Request(described.Generation, source, null)));
            results.Add("wrongtagapprove=" + await Probe(0, (described, source) => Request(described.Generation, source, 0x57)));
            results.Add("stalegen=" + await Probe(0, (_, source) => Request(Guid.NewGuid(), source, tag)));
            results.Add("wrongport=" + await Probe(0, (described, source) => Request(described.Generation, source == 65535 ? 65534 : source + 1, tag)));
            if (Setting("foreign-port") is { } foreign) results.Add("foreign=" + await Probe(int.Parse(foreign), (described, source) => Request(described.Generation, source, tag)));
            if (Setting("cross-port") is { } cross) results.Add("cross=" + await Probe(int.Parse(cross), (described, source) => Request(described.Generation, source, tag)));
            results.Add("approved=" + await Session(policy, instance, async (pipe, token) =>
            {
                var described = await Describe(pipe, token);
                using var upload = await Dial(described.Port, token);
                return $"{described.Generation:N} {described.Port} {described.Alias} {await ApproveAsync(pipe, Request(described.Generation, Local(upload), tag), token)}";
            }));
            if (Setting("stale-gate") != null)
            {
                results.Add(await Session(policy, instance, async (pipe, token) =>
                {
                    var described = await Describe(pipe, token);
                    var held = Stopwatch.StartNew();
                    using var upload = await Dial(described.Port, token);
                    var temp = Path.Combine(home, "described.tmp");
                    File.WriteAllText(temp, described.Generation.ToString("N")); File.Move(temp, Path.Combine(home, "described"));
                    while (!File.Exists(Path.Combine(home, "proceed"))) await Task.Delay(10, token);
                    bool approved = await ApproveAsync(pipe, Request(described.Generation, Local(upload), tag), token);
                    return $"expired={approved}\nheld={held.ElapsedMilliseconds}";
                }));
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    var renewed = await Session(policy, instance, async (pipe, token) =>
                    {
                        if (await DescribeAsync(pipe, Hello(instance, tag), token) is not { } described) return null;
                        using var upload = await Dial(described.Port, token);
                        return $"{described.Generation:N} {await ApproveAsync(pipe, Request(described.Generation, Local(upload), tag), token)}";
                    });
                    if (renewed != null) { results.Add("renewed=" + renewed); break; }
                    await Task.Delay(100, limit.Token);
                }
            }
        }
        catch (Exception error) { results.Add("error=" + error.GetType().Name + ": " + error.Message); }
        var output = Path.Combine(home, "llm.result.tmp");
        File.WriteAllLines(output, results); File.Move(output, Path.Combine(home, "llm.result"));
        if (File.Exists(Path.Combine(home, "exit-after"))) return 0;
        await Task.Delay(Timeout.Infinite); return 0;
    }
}

internal sealed class ExactApproval(ServiceDefinition definition) : IRuntimeApproval
{
    public bool Allows(ServiceDefinition requested) => requested == definition && requested.Executable == Environment.ProcessPath;
}

internal sealed class PermitAllApproval : IRuntimeApproval
{
    public bool Allows(ServiceDefinition definition) => true;
}

internal static class Cases
{
    private static readonly string root = Path.Combine(Path.GetTempPath(), "runtime fixture " + Guid.NewGuid().ToString("N"));
    private static readonly HashSet<int> ports = [];
    private static readonly RuntimeLog log = new();
    private static int sequence;
    private static readonly CancellationToken none = CancellationToken.None;
    internal static async Task<int> AudioDeviceProbe(string home, string cli, string workerImage)
    {
        string graph = Path.Combine(home, "fixture.json");
        File.WriteAllText(graph, "{}");
        var definition = new ServiceDefinition(1, ServiceKind.Whisper, Environment.ProcessPath!, graph, Port(), Port(), "fixture", "GPU", TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(500), 0, TimeSpan.FromMilliseconds(100), "audio-probe");
        await using var manager = new ServiceSupervisor(definition, new ExactApproval(definition), log);
        var result = Path.Combine(home, "devices.json");
        var launch = new WorkerLaunch(cli, ["ovms-audio-devices-probe", "--result", result, "--require-enrollment"], workerImage, home, fixturePin, TimeSpan.FromSeconds(30)) { InteractiveConsole = true };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using (var enrollment = await WorkerEnrollment.StartAsync(manager, launch, timeout.Token))
            await enrollment.Completion.WaitAsync(timeout.Token);
        if (!File.Exists(result)) throw new IOException("Hermes did not report audio devices.");
        Console.WriteLine(File.ReadAllText(result));
        return 0;
    }
    private static void Check(bool success) { if (!success) throw new InvalidOperationException("Assertion failed."); }
    private static int Port()
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (ports.Add(port)) return port;
        }
    }
    private static bool PortFree(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try { socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); return true; }
        catch (SocketException) { return false; }
    }

    private static ServiceDefinition Definition(ServiceKind service = ServiceKind.Whisper, int retries = 0)
    {
        var alias = $"{service}-{++sequence}";
        var path = Path.Combine(root, alias + ".json"); File.WriteAllText(path, "{}");
        return new(1, service, Environment.ProcessPath!, path, Port(), Port(), alias, "GPU", TimeSpan.FromSeconds(4),
            TimeSpan.FromMilliseconds(500), retries, TimeSpan.FromMilliseconds(180), alias);
    }
    private static ServiceSupervisor Manager(ServiceDefinition config) => new(config, new ExactApproval(config), log);
    private static async Task Until(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, limit.Token);
    }
    private static async Task Reject(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(8)); } catch (InvalidOperationException) { return; }
        throw new Exception("Expected rejected start.");
    }
    private static bool Reason(ServiceDefinition config, RuntimeReason reason) => log.Snapshot().Any(row =>
        row.Destination == config.LogDestination && row.Event.Reason == reason);
    private static int[] Pids(ServiceDefinition config) => File.ReadAllLines(config.GraphConfig + ".pids").Select(int.Parse).ToArray();
    private static async Task ReadyAndStop()
    {
        var config = Definition(); File.WriteAllText(config.GraphConfig + ".unready", "");
        await using var manager = Manager(config);
        var starting = manager.StartAsync(none);
        await Until(() => File.Exists(config.GraphConfig + ".pids"));
        Check(manager.State == ServiceState.Starting && manager.Current == null);
        File.Delete(config.GraphConfig + ".unready"); await starting;
        Check(manager.Current?.ModelAlias == config.ModelAlias && await manager.IsRunningAsync(none));
        using var child = Process.GetProcessById(Pids(config).Single());
        Check(child.MainModule!.FileName == Environment.ProcessPath);
        var observed=manager.ObserveReadyChild(manager.Current!);
        Check(observed.Pid==child.Id && observed.StartedUtc==child.StartTime.ToUniversalTime() && observed.Image==Environment.ProcessPath);
        await manager.StopAsync(none);
        Check(child.HasExited && manager.State == ServiceState.Stopped && manager.Current == null && File.Exists(config.GraphConfig + ".eof"));
    }
    private static async Task Deadline()
    {
        var config = Definition() with { StartupTimeout = TimeSpan.FromMilliseconds(800) };
        File.WriteAllText(config.GraphConfig + ".unready", ""); await using var manager = Manager(config);
        await Reject(manager.StartAsync(none)); Check(Reason(config, RuntimeReason.Deadline) && !await manager.IsRunningAsync(none));
    }
    private static async Task ExplicitLaunchEnvironment()
    {
        var config = Definition(); File.WriteAllText(config.GraphConfig + ".launch", "");
        var previous = Environment.GetEnvironmentVariable("HERMES_FIXTURE_PARENT_ONLY");
        try
        {
            Environment.SetEnvironmentVariable("HERMES_FIXTURE_PARENT_ONLY", "must not reach child");
            await using var manager = Manager(config); await manager.StartAsync(none);
            using var child = Process.GetProcessById(Pids(config).Single()); Check(child.MainModule!.FileName == config.Executable);
            await manager.StopAsync(none);
        }
        finally { Environment.SetEnvironmentVariable("HERMES_FIXTURE_PARENT_ONLY", previous); }
    }
    private static async Task EarlyExits()
    {
        var config = Definition(retries: 2); File.WriteAllText(config.GraphConfig + ".exit", "");
        await using var manager = Manager(config); var timer = Stopwatch.StartNew(); await Reject(manager.StartAsync(none));
        Check(manager.State == ServiceState.Failed && Pids(config).Length == 3 && Reason(config, RuntimeReason.EarlyExit) &&
            Reason(config, RuntimeReason.Exhausted) && timer.Elapsed >= config.Backoff * 3);
    }
    private static async Task Cancel()
    {
        var config = Definition(); File.WriteAllText(config.GraphConfig + ".unready", ""); await using var manager = Manager(config);
        using var cancel = new CancellationTokenSource(); var starting = manager.StartAsync(cancel.Token);
        await Until(() => File.Exists(config.GraphConfig + ".pids")); cancel.Cancel();
        try { await starting; throw new Exception("Expected cancellation."); } catch (OperationCanceledException) { }
        Check(manager.State == ServiceState.Stopped && !await manager.IsRunningAsync(none));
    }
    private static async Task Independent()
    {
        var llm = Definition(ServiceKind.Llm); var stt = Definition(retries: 1);
        await using var chat = Manager(llm); await using var voice = Manager(stt);
        await Task.WhenAll(chat.StartAsync(none), voice.StartAsync(none));
        var old = voice.Current!; var stable = chat.Current!;
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await socket.ConnectAsync(IPAddress.Loopback, stt.RestPort);
            Check(voice.ApprovesPeer(old, socket) && !chat.ApprovesPeer(stable, socket));
        }
        using (var owned = Process.GetProcessById(Pids(stt).Single())) owned.Kill();
        await Until(() => voice.Current is { } current && current != old);
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await socket.ConnectAsync(IPAddress.Loopback, stt.RestPort);
            Check(!voice.ApprovesPeer(old, socket) && voice.ApprovesPeer(voice.Current!, socket));
        }
        File.WriteAllText(stt.GraphConfig + ".unready", ""); await Until(() => voice.State == ServiceState.Failed);
        Check(chat.Current == stable && voice.Current == null && Reason(stt, RuntimeReason.ProbeFailed));
        await chat.StopAsync(none); Check(voice.State == ServiceState.Failed);
    }
    private static async Task Collision()
    {
        var foreign = Definition(ServiceKind.Llm); await using var owner = Manager(foreign); await owner.StartAsync(none);
        var config = Definition() with { RestPort = foreign.RestPort }; await using var conflict = Manager(config);
        await Reject(conflict.StartAsync(none)); await conflict.StopAsync(none);
        Check(Reason(config, RuntimeReason.PortOccupied) && owner.Current != null && !File.Exists(config.GraphConfig + ".pids"));
    }
    private static async Task Policy()
    {
        var config = Definition();
        foreach (var invalid in new[] { config with { Schema = 2 }, config with { Device = "CPU" }, config with { GrpcPort = config.RestPort } })
        {
            try { await using var unused = Manager(invalid); throw new Exception("Accepted invalid definition."); } catch (ArgumentException) { }
        }
        foreach (var unapproved in new[] { config with { Executable = Path.Combine(root, "never.exe") }, config with { ModelAlias = "unapproved" } })
        {
            await using var manager = new ServiceSupervisor(unapproved, new ExactApproval(config), log);
            await Reject(manager.StartAsync(none)); Check(!await manager.IsRunningAsync(none));
        }
    }
    private static async Task LaunchFailureCleanup()
    {
        var config = Definition() with { Executable = Path.Combine(root, "missing-" + Guid.NewGuid().ToString("N") + ".exe") };
        await using var manager = new ServiceSupervisor(config, new PermitAllApproval(), log);
        await Reject(manager.StartAsync(none));
        Check(manager.State == ServiceState.Failed && !await manager.IsRunningAsync(none) &&
            Reason(config, RuntimeReason.LaunchFailed) && !File.Exists(config.GraphConfig + ".pids") &&
            PortFree(config.RestPort) && PortFree(config.GrpcPort));
    }
    private static async Task IdleWorkerRevocation()
    {
        await using var manager = Manager(Definition());
        using var worker = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--idle-worker") { UseShellExecute=false, RedirectStandardInput=true })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var serving = new WorkerPipe(manager,worker).ServeAsync(deadline.Token);
            Check(!serving.IsCompleted); worker.StandardInput.Close(); await serving.WaitAsync(deadline.Token);
            Check(worker.HasExited && !deadline.IsCancellationRequested);
        }
        finally { if(!worker.HasExited)worker.Kill(); await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    private static async Task SequentialProvisioning()
    {
        var runner=new SequentialRuntime();var chat=Definition(ServiceKind.Llm);var voice=Definition();
        HermesOvms.Installer.ProvisioningResources Enough()=>new(0,12L<<30,12L<<30);
        await Reject(runner.RunAsync(chat,new ExactApproval(chat),log,()=>new(0,1,1),(_,_)=>Task.CompletedTask,none));
        Check(!File.Exists(chat.GraphConfig+".pids"));
        await runner.RunAsync(chat,new ExactApproval(chat),log,Enough,async (manager,token)=>{
            Check(manager.Current?.Service==ServiceKind.Llm);
            await Reject(runner.RunAsync(voice,new ExactApproval(voice),log,Enough,(_,_)=>Task.CompletedTask,token));
            Check(!File.Exists(voice.GraphConfig+".pids"));
        },none);
        await runner.RunAsync(voice,new ExactApproval(voice),log,Enough,(manager,_)=>{Check(manager.Current?.Service==ServiceKind.Whisper);return Task.CompletedTask;},none);
    }
    private static async Task SubstitutedListener()
    {
        var config = Definition() with { StartupTimeout = TimeSpan.FromSeconds(2) };
        File.WriteAllText(config.GraphConfig + ".idle", "");
        await using var manager = Manager(config); var starting = manager.StartAsync(none);
        await Until(() => File.Exists(config.GraphConfig + ".pids"));
        using var foreign = new TcpListener(IPAddress.Loopback, config.RestPort); foreign.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var incoming = await foreign.AcceptTcpClientAsync(deadline.Token);
        var bytes = new byte[1]; Check(await incoming.GetStream().ReadAsync(bytes, deadline.Token) == 0);
        await Reject(starting); Check(manager.Current == null && Reason(config, RuntimeReason.Deadline));
    }
    // Test-only provisioner pin for this fixture build; production pins must come from independent build qualification.
    private static readonly string fixturePin = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Environment.ProcessPath!)));
    private static string Home() { var home = Path.Combine(root, "home-" + ++sequence); Directory.CreateDirectory(home); return home; }
    private static WorkerLaunch Launch(string home, params string[] command) =>
        new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", .. command], Environment.ProcessPath!, home, fixturePin, TimeSpan.FromSeconds(10));
    private static async Task<bool> ForeignDenied(Guid instance, byte? tag = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var pipe = new NamedPipeClientStream(".", "HermesOvms-" + instance.ToString("N"), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(deadline.Token);
        try { await pipe.WriteAsync(LlmWorker.Hello(instance, tag), deadline.Token); return await pipe.ReadAsync(new byte[149], deadline.Token) == 0; }
        catch (IOException) { return true; }
    }
    private static async Task<bool> PipeGone(Guid instance)
    {
        using var pipe = new NamedPipeClientStream(".", "HermesOvms-" + instance.ToString("N"), PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(300); return false; } catch (TimeoutException) { return true; }
    }
    private static async Task HoldersReaped(string home)
    {
        foreach (var path in Directory.GetFiles(home, "hold-*"))
            try { using var held = Process.GetProcessById(int.Parse(Path.GetFileName(path)[5..])); await held.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (ArgumentException) { }
    }
    private static async Task EnrollmentPrerequisites()
    {
        Check(!Environment.ProcessPath!.Any(char.IsWhiteSpace));
        var config = Definition(); await using var manager = Manager(config);
        var home = Home(); var record = Path.Combine(home, WorkerEnrollment.RecordName);
        var hold = Launch(home, Environment.ProcessPath!, "--hold");
        foreach (var invalid in new[] { hold with { ManagerSha256 = "" }, hold with { ManagerSha256 = new string('A', 64) }, hold with { ManagerSha256 = fixturePin[..63] },
            hold with { HermesHome = "home" }, hold with { WorkerImage = Path.Combine(home, "worker") }, hold with { DiscoveryTimeout = TimeSpan.Zero },
            hold with { Launcher = Path.Combine(home, "missing.exe") }, hold with { WorkerImage = Path.Combine(home, "missing-worker.exe") },
            hold with { Arguments = ["\0"] } })
        {
            try { await WorkerEnrollment.StartAsync(manager, invalid, none); throw new Exception("Accepted invalid launch."); } catch (ArgumentException) { }
        }
        Check(!File.Exists(record) && Directory.GetFiles(home, "hold-*").Length == 0);
        async Task Refused(WorkerLaunch launch)
        {
            try { await using var accepted = await WorkerEnrollment.StartAsync(manager, launch, none); throw new Exception("Accepted unsafe enrollment."); }
            catch (InvalidOperationException) { }
        }
        await Refused(hold with { ManagerSha256 = new string('0', 64) });
        File.WriteAllText(record, "{}"); await Refused(hold);
        Check(File.ReadAllText(record) == "{}" && Directory.GetFiles(home, "hold-*").Length == 0); File.Delete(record);
        await Refused(Launch(home, "exit", "3"));
        await Refused(Launch(home, "start", "", "/b", Environment.ProcessPath!, "--hold", "&", Environment.ProcessPath!, "--hold"));
        await HoldersReaped(home);
        Check(!File.Exists(record) && Directory.GetFiles(home, "*.tmp").Length == 0);
    }
    private static async Task EnrolledWorkerLifetime()
    {
        var config = Definition(); await using var manager = Manager(config); await manager.StartAsync(none);
        var home = Home(); var record = Path.Combine(home, WorkerEnrollment.RecordName); var result = Path.Combine(home, "worker.result");
        Process launcher, worker;
        await using (var enrollment = await WorkerEnrollment.StartAsync(manager, Launch(home, Environment.ProcessPath!, "--enrolled-worker"), none))
        {
            launcher = Process.GetProcessById(enrollment.LauncherId); worker = Process.GetProcessById(enrollment.WorkerId);
            Check(launcher.MainModule!.FileName.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) && worker.MainModule!.FileName == Environment.ProcessPath);
            using var policy = JsonDocument.Parse(File.ReadAllBytes(record));
            Check(policy.RootElement.GetProperty("worker").GetInt32() == worker.Id && policy.RootElement.GetProperty("pid").GetInt32() == Environment.ProcessId &&
                policy.RootElement.GetProperty("instance").GetString() == enrollment.Instance.ToString("N"));
            var original = File.ReadAllBytes(record);
            try
            {
                await using var duplicate = await WorkerEnrollment.StartAsync(manager, Launch(home, Environment.ProcessPath!, "--hold"), none);
                throw new Exception("Accepted a second active worker.");
            }
            catch (InvalidOperationException error) { Check(error.Message.Contains("still active")); }
            Check(File.ReadAllBytes(record).SequenceEqual(original) && !worker.HasExited && Directory.GetFiles(home, "*.bak").Length == 0);
            await Until(() => File.Exists(result));
            Check(File.ReadAllText(result) == $"{manager.Current!.Generation:N} {config.RestPort} {config.ModelAlias} True");
            Check(await ForeignDenied(enrollment.Instance) && !enrollment.Completion.IsCompleted);
        }
        using (launcher) using (worker) Check(launcher.HasExited && worker.HasExited && !File.Exists(record) && manager.Current != null);
    }
    private static async Task EnrollmentCrashRecovery()
    {
        var config = Definition();
        var home = Home(); var record = Path.Combine(home, WorkerEnrollment.RecordName);
        var ready = Path.Combine(home, "manager.ready");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "--enrollment-crash-host", config.GraphConfig, config.RestPort.ToString(),
            config.GrpcPort.ToString(), config.ModelAlias, ready, home }) start.ArgumentList.Add(argument);
        using var host = Process.Start(start)!;
        try
        {
            await Until(() => File.Exists(ready));
            var original = File.ReadAllBytes(record);
            using var policy = JsonDocument.Parse(original);
            using var worker = Process.GetProcessById(policy.RootElement.GetProperty("worker").GetInt32());
            using var service = Process.GetProcessById(int.Parse(File.ReadAllText(ready)));
            host.Kill();
            await Task.WhenAll(host.WaitForExitAsync(), worker.WaitForExitAsync(), service.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.ReadAllBytes(record).SequenceEqual(original));

            await using var manager = Manager(config); await manager.StartAsync(none);
            await using (var recovered = await WorkerEnrollment.StartAsync(manager, Launch(home, Environment.ProcessPath!, "--enrolled-worker"), none))
            {
                Check(recovered.RecoveredRecord != null && File.ReadAllBytes(recovered.RecoveredRecord).SequenceEqual(original));
                await Until(() => File.Exists(Path.Combine(home, "worker.result")));
                Check(File.ReadAllText(Path.Combine(home, "worker.result")) == $"{manager.Current!.Generation:N} {config.RestPort} {config.ModelAlias} True");
            }
            Check(!File.Exists(record) && Directory.GetFiles(home, "*.bak").Length == 1);
        }
        finally
        {
            if (!host.HasExited) host.Kill();
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
    private static async Task EnrollmentRecoverySafety()
    {
        using var exited = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
            { UseShellExecute = false, CreateNoWindow = true })!;
        await exited.WaitForExitAsync();
        using var self = Process.GetCurrentProcess();
        foreach (var kind in new[] { ServiceKind.Whisper, ServiceKind.Llm })
        {
            var config = Definition(kind); await using var manager = Manager(config); await manager.StartAsync(none);
            var home = Home(); var record = Path.Combine(home, WorkerEnrollment.RecordNameFor(kind));
            var launch = Launch(home, Environment.ProcessPath!, "--hold");
            byte[] Record(int pid, int worker, long created) => JsonSerializer.SerializeToUtf8Bytes(
                new Dictionary<string, object> { ["version"] = 1, ["pid"] = pid, ["worker"] = worker, ["created"] = created }
                    .Concat(kind == ServiceKind.Llm ? new Dictionary<string, object> { ["service"] = "llm" } : [])
                    .ToDictionary(pair => pair.Key, pair => pair.Value));
            foreach (var active in new[] { Record(Environment.ProcessId, exited.Id, self.StartTime.ToUniversalTime().ToFileTimeUtc()),
                Record(exited.Id, Environment.ProcessId, 1) })
            {
                File.WriteAllBytes(record, active);
                try
                {
                    await using var accepted = await WorkerEnrollment.StartAsync(manager, launch, kind, none);
                    throw new Exception("Recovered an enrollment with an active owner.");
                }
                catch (InvalidOperationException error) { Check(error.Message.Contains("still active")); }
                Check(File.ReadAllBytes(record).SequenceEqual(active) && Directory.GetFiles(home, "*.bak").Length == 0);
            }
            // A reused manager PID is stale only when its creation time differs and the worker is also gone.
            var reused = Record(Environment.ProcessId, exited.Id, 1);
            File.WriteAllBytes(record, reused);
            using (var held = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try
                {
                    await using var accepted = await WorkerEnrollment.StartAsync(manager, launch, kind, none);
                    throw new Exception("Recovered an unreadable enrollment.");
                }
                catch (InvalidOperationException error) { Check(error.Message.Contains("Cannot safely inspect")); }
            }
            Check(File.ReadAllBytes(record).SequenceEqual(reused));
            var first = WorkerEnrollment.StartAsync(manager, launch, kind, none);
            try
            {
                try
                {
                    await using var duplicate = await WorkerEnrollment.StartAsync(manager, launch, kind, none);
                    throw new Exception("Accepted simultaneous enrollment.");
                }
                catch (InvalidOperationException error) { Check(error.Message.Contains("startup lock")); }
            }
            finally
            {
                await using var recovered = await first;
                Check(recovered.RecoveredRecord != null && File.ReadAllBytes(recovered.RecoveredRecord).SequenceEqual(reused));
            }
            Check(!File.Exists(record) && Directory.GetFiles(home, "*.bak").Length == 1 && Directory.GetFiles(home, "hold-*").Length == 1);
        }
    }
    [DllImport("kernel32", SetLastError = true)] private static extern bool AllocConsole();
    [DllImport("kernel32", SetLastError = true)] private static extern bool FreeConsole();
    [DllImport("kernel32", SetLastError = true)] private static extern uint GetConsoleProcessList([Out] uint[] processes, uint length);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetStdHandle(int standardHandle, SafeFileHandle handle);
    internal static async Task<int> ConsoleEnrollmentHost(string mode)
    {
        bool attached = mode != "headless";
        Directory.CreateDirectory(root);
        try
        {
            Check(Console.IsInputRedirected && Console.IsOutputRedirected);
            Check(FreeConsole());
            Check(GetConsoleProcessList(new uint[256], 256) == 0);
            if (attached) Check(AllocConsole());
            using var input = mode == "attached" ? CreateFileW("CONIN$", 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero) : null;
            using var output = mode == "attached" ? CreateFileW("CONOUT$", 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero) : null;
            if (mode == "attached") Check(!input!.IsInvalid && !output!.IsInvalid && SetStdHandle(-10, input) && SetStdHandle(-11, output));
            var config = Definition(); await using var manager = Manager(config);
            var name = @"Local\hermes-enrollment-inherit-" + Guid.NewGuid().ToString("N");
            using var marker = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            Check(SetHandleInformation(marker.SafeWaitHandle, 1, 1));
            var value = marker.SafeWaitHandle.DangerousGetHandle().ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (bool interactive in new[] { false, true })
            {
                var home = Home(); var result = Path.Combine(home, "console-result");
                var launch = Launch(home, Environment.ProcessPath!, "--console-enrollment-worker", name, value);
                Check(!launch.InteractiveConsole);
                Process launcher, worker;
                await using (var enrollment = await WorkerEnrollment.StartAsync(manager, launch with { InteractiveConsole = interactive }, none))
                {
                    launcher = Process.GetProcessById(enrollment.LauncherId);
                    worker = Process.GetProcessById(enrollment.WorkerId);
                    await Until(() => File.Exists(result));
                    using var observed = JsonDocument.Parse(File.ReadAllBytes(result));
                    var data = observed.RootElement;
                    bool sharesConsole = data.GetProperty("processes").EnumerateArray().Any(pid => pid.GetUInt32() == Environment.ProcessId);
                    Check(sharesConsole == (attached && interactive) && !data.GetProperty("inherited").GetBoolean());
                    if (attached && interactive && (!data.GetProperty("inputConsole").GetBoolean() || !data.GetProperty("outputConsole").GetBoolean() ||
                        !data.GetProperty("errorConsole").GetBoolean() || !data.GetProperty("wroteConsole").GetBoolean()))
                        throw new InvalidOperationException("Console handles: " + data.GetRawText());
                    Check(File.Exists(Path.Combine(home, WorkerEnrollment.RecordName)) && !enrollment.Completion.IsCompleted);
                }
                using (launcher) using (worker) Check(launcher.HasExited && worker.HasExited && !File.Exists(Path.Combine(home, WorkerEnrollment.RecordName)));
            }
            return 0;
        }
        finally { if (attached) FreeConsole(); Directory.Delete(root, true); }
    }
    private static async Task EnrollmentConsoleModes()
    {
        foreach (var mode in new[] { "attached", "attached-redirected", "headless" })
        {
            Process? host = null;
            try
            {
                host = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--console-enrollment-host " + mode)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                var output = host.StandardOutput.ReadToEndAsync(); var error = host.StandardError.ReadToEndAsync();
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35));
                if (host.ExitCode != 0) throw new InvalidOperationException($"Console enrollment {mode} failed: {await output} {await error}");
            }
            finally { await Reap(host); }
        }
    }
    private static async Task EnrolledWorkerEnvironment()
    {
        const string sentinel = "HERMES-FIXTURE-PARENT-SECRET-7f3c";
        var untrusted = Path.Combine(root, "untrusted-bin"); Directory.CreateDirectory(untrusted);
        string[] names = ["HERMES_FIXTURE_API_TOKEN", "HTTPS_PROXY", "PATH", "ComSpec"];
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("HERMES_FIXTURE_API_TOKEN", sentinel);
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://user:" + sentinel + "@proxy.invalid:8080");
            Environment.SetEnvironmentVariable("PATH", untrusted + ";" + previous["PATH"]);
            Environment.SetEnvironmentVariable("ComSpec", null);
            var config = Definition(); await using var manager = Manager(config); await manager.StartAsync(none);
            var home = Home(); var result = Path.Combine(home, "worker.result");
            await using (var enrollment = await WorkerEnrollment.StartAsync(manager, Launch(home, Environment.ProcessPath!, "--enrolled-worker"), none))
            {
                await Until(() => File.Exists(result));
                Check(File.ReadAllText(result) == $"{manager.Current!.Generation:N} {config.RestPort} {config.ModelAlias} True");
            }
            var env = new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(Path.Combine(home, "worker.env")))!, StringComparer.OrdinalIgnoreCase);
            var system = Environment.SystemDirectory; var windows = Path.GetDirectoryName(system)!;
            Check(!env.ContainsKey("HERMES_FIXTURE_API_TOKEN") && !env.ContainsKey("HTTPS_PROXY") &&
                !env.Any(pair => pair.Key.Contains(sentinel) || pair.Value.Contains(sentinel)));
            var path = env["PATH"].Split(';');
            Check(!path.Contains(untrusted, StringComparer.OrdinalIgnoreCase) && path.Contains(system, StringComparer.OrdinalIgnoreCase) &&
                !env.Values.Any(value => value.Contains("untrusted-bin", StringComparison.OrdinalIgnoreCase)));
            Check(env["HERMES_HOME"] == home && env["SystemRoot"] == windows && env["WINDIR"] == windows &&
                env["ComSpec"] == Path.Combine(system, "cmd.exe") && env["OS"] == "Windows_NT");
            foreach (var name in new[] { "SystemDrive", "PATHEXT", "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "ProgramData",
                "ProgramFiles", "COMPUTERNAME", "USERNAME", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
                Check(env.TryGetValue(name, out var value) && value.Length > 0);
        }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }
    private static async Task WorkerExitRevokes()
    {
        var config = Definition(); await using var manager = Manager(config); await manager.StartAsync(none);
        var home = Home(); var record = Path.Combine(home, WorkerEnrollment.RecordName);
        File.WriteAllText(Path.Combine(home, "exit-after"), "");
        await using var enrollment = await WorkerEnrollment.StartAsync(manager, Launch(home, Environment.ProcessPath!, "--enrolled-worker"), none);
        await enrollment.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Check(File.ReadAllText(Path.Combine(home, "worker.result")).EndsWith(" True") && !File.Exists(record));
    }
    private static WorkerLaunch LlmLaunch(string home) => Launch(home, Environment.ProcessPath!, "--llm-worker");
    private static Dictionary<string, string> Results(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.FirstOrDefault(line => line.StartsWith("error=")) is { } error) throw new InvalidOperationException("Fixture worker " + error);
        return lines.Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
    }
    private static async Task LlmKindBinding()
    {
        var stt = Definition(); var llm = Definition(ServiceKind.Llm);
        await using var voice = Manager(stt); await using var chat = Manager(llm);
        Check(voice.Service == ServiceKind.Whisper && chat.Service == ServiceKind.Llm);
        var home = Home(); var hold = Launch(home, Environment.ProcessPath!, "--hold");
        foreach (var (manager, kind) in new (ServiceSupervisor, ServiceKind?)[] { (voice, ServiceKind.Llm), (chat, null), (chat, ServiceKind.Whisper), (chat, (ServiceKind)7) })
        {
            try
            {
                await using var accepted = kind is { } explicitKind ? await WorkerEnrollment.StartAsync(manager, hold, explicitKind, none) : await WorkerEnrollment.StartAsync(manager, hold, none);
                throw new Exception("Accepted cross-kind enrollment.");
            }
            catch (ArgumentException) { }
        }
        Check(Directory.GetFiles(home).Length == 0);
        using var self = Process.GetCurrentProcess();
        foreach (var (manager, kind) in new (ServiceSupervisor, ServiceKind?)[] { (chat, null), (voice, ServiceKind.Llm), (chat, ServiceKind.Whisper), (voice, (ServiceKind)7) })
        {
            try { _ = kind is { } explicitKind ? new WorkerPipe(manager, self, explicitKind) : new WorkerPipe(manager, self); throw new Exception("Accepted cross-kind pipe."); }
            catch (ArgumentException) { }
        }
        Check(new WorkerPipe(voice, self).Service == ServiceKind.Whisper && new WorkerPipe(chat, self, ServiceKind.Llm).Service == ServiceKind.Llm);
        Check(WorkerEnrollment.RecordNameFor(ServiceKind.Whisper) == WorkerEnrollment.RecordName &&
            WorkerEnrollment.RecordNameFor(ServiceKind.Llm) == WorkerEnrollment.LlmRecordName && WorkerEnrollment.LlmRecordName != WorkerEnrollment.RecordName);
    }
    private static async Task LlmEnrolledWorker()
    {
        var llm = Definition(ServiceKind.Llm); var stt = Definition();
        await using var chat = Manager(llm); await using var voice = Manager(stt);
        await Task.WhenAll(chat.StartAsync(none), voice.StartAsync(none));
        var whisperGeneration = voice.Current!;
        int foreignPort = Port(); using var foreign = new TcpListener(IPAddress.Loopback, foreignPort); foreign.Start();
        var home = Home(); var record = Path.Combine(home, WorkerEnrollment.LlmRecordName); var result = Path.Combine(home, "llm.result");
        File.WriteAllText(Path.Combine(home, "foreign-port"), foreignPort.ToString());
        File.WriteAllText(Path.Combine(home, "cross-port"), stt.RestPort.ToString());
        // A same-image process outside the job must never be adopted as the worker.
        using var bystander = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--idle-worker") { UseShellExecute = false, RedirectStandardInput = true })!;
        try
        {
            Process launcher, worker; Guid instance;
            await using (var enrollment = await WorkerEnrollment.StartAsync(chat, LlmLaunch(home), ServiceKind.Llm, none))
            {
                instance = enrollment.Instance;
                launcher = Process.GetProcessById(enrollment.LauncherId); worker = Process.GetProcessById(enrollment.WorkerId);
                using var child = Process.GetProcessById(Pids(llm).Single());
                Check(enrollment.Service == ServiceKind.Llm && worker.Id != bystander.Id && worker.Id != Environment.ProcessId && worker.Id != child.Id &&
                    worker.MainModule!.FileName == Environment.ProcessPath && !File.Exists(Path.Combine(home, WorkerEnrollment.RecordName)));
                using (var policy = JsonDocument.Parse(File.ReadAllBytes(record)))
                    Check(policy.RootElement.GetProperty("service").GetString() == "llm" && policy.RootElement.GetProperty("worker").GetInt32() == worker.Id &&
                        policy.RootElement.GetProperty("pid").GetInt32() == Environment.ProcessId && policy.RootElement.GetProperty("instance").GetString() == instance.ToString("N"));
                await Until(() => File.Exists(result));
                var outcome = Results(result);
                Check(outcome["untagged"] == "rejected" && outcome["wrongtag"] == "rejected" && outcome["untaggedapprove"] == "False" &&
                    outcome["wrongtagapprove"] == "False" && outcome["stalegen"] == "False" && outcome["wrongport"] == "False" &&
                    outcome["foreign"] == "False" && outcome["cross"] == "False");
                Check(outcome["approved"] == $"{chat.Current!.Generation:N} {llm.RestPort} {llm.ModelAlias} True");
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                using (var incoming = await foreign.AcceptTcpClientAsync(deadline.Token))
                    Check(await incoming.GetStream().ReadAsync(new byte[64], deadline.Token) == 0);
                Check(await ForeignDenied(instance, WorkerPipe.LlmTag) && await ForeignDenied(instance) && !enrollment.Completion.IsCompleted);
                Check(voice.Current == whisperGeneration);
            }
            using (launcher) using (worker)
                Check(launcher.HasExited && worker.HasExited && !File.Exists(record) && await PipeGone(instance) && chat.Current != null && voice.Current == whisperGeneration);
        }
        finally { if (!bystander.HasExited) bystander.Kill(); await bystander.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    private static async Task LlmStaleGeneration()
    {
        var llm = Definition(ServiceKind.Llm, retries: 1); await using var chat = Manager(llm); await chat.StartAsync(none);
        var home = Home(); File.WriteAllText(Path.Combine(home, "stale-gate"), "");
        await using var enrollment = await WorkerEnrollment.StartAsync(chat, LlmLaunch(home), ServiceKind.Llm, none);
        var old = chat.Current!;
        await Until(() => File.Exists(Path.Combine(home, "described")));
        Check(File.ReadAllText(Path.Combine(home, "described")) == old.Generation.ToString("N"));
        using (var child = Process.GetProcessById(Pids(llm).Single())) child.Kill();
        await Until(() => chat.Current != old);
        File.WriteAllText(Path.Combine(home, "proceed"), "");
        await Until(() => File.Exists(Path.Combine(home, "llm.result")));
        var outcome = Results(Path.Combine(home, "llm.result"));
        Check(outcome["approved"] == $"{old.Generation:N} {llm.RestPort} {llm.ModelAlias} True");
        // Held well under the manager's 2 s exchange deadline, so the rejection came from the generation check.
        Check(outcome["expired"] == "False" && int.Parse(outcome["held"]) < 1500);
        Check(chat.Current is { } renewed && renewed.Generation != old.Generation && outcome["renewed"] == $"{renewed.Generation:N} True");
    }
    private static async Task LlmWorkerExitRevokes()
    {
        var llm = Definition(ServiceKind.Llm); await using var chat = Manager(llm); await chat.StartAsync(none);
        var home = Home(); var record = Path.Combine(home, WorkerEnrollment.LlmRecordName);
        File.WriteAllText(Path.Combine(home, "exit-after"), "");
        await using var enrollment = await WorkerEnrollment.StartAsync(chat, LlmLaunch(home), ServiceKind.Llm, none);
        await enrollment.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Check(Results(Path.Combine(home, "llm.result"))["approved"].EndsWith(" True") && !File.Exists(record) && await PipeGone(enrollment.Instance));
    }
    private static async Task WhisperRejectsLlmFrames()
    {
        var stt = Definition(); var llm = Definition(ServiceKind.Llm);
        await using var voice = Manager(stt); await using var chat = Manager(llm);
        await Task.WhenAll(voice.StartAsync(none), chat.StartAsync(none));
        var home = Home(); File.WriteAllText(Path.Combine(home, "probe-tagged"), "");
        await using var whisper = await WorkerEnrollment.StartAsync(voice, Launch(home, Environment.ProcessPath!, "--enrolled-worker"), none);
        await using var language = await WorkerEnrollment.StartAsync(chat, LlmLaunch(home), ServiceKind.Llm, none);
        await Until(() => File.Exists(Path.Combine(home, "worker.result")) && File.Exists(Path.Combine(home, "llm.result")));
        Check(File.ReadAllText(Path.Combine(home, "tagged.result")) == "hello=rejected approve=False");
        Check(File.ReadAllText(Path.Combine(home, "worker.result")) == $"{voice.Current!.Generation:N} {stt.RestPort} {stt.ModelAlias} True");
        Check(Results(Path.Combine(home, "llm.result"))["approved"] == $"{chat.Current!.Generation:N} {llm.RestPort} {llm.ModelAlias} True");
        using (var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home, WorkerEnrollment.RecordName))))
            Check(whisper.Service == ServiceKind.Whisper && !record.RootElement.TryGetProperty("service", out _) &&
                record.RootElement.GetProperty("instance").GetString() == whisper.Instance.ToString("N") && whisper.Instance != language.Instance);
    }
    private static async Task ManagerCrashReapsDescendants()
    {
        var config = Definition();
        var rootPath = Path.GetDirectoryName(config.GraphConfig)!;
        var ready = Path.Combine(rootPath, "crash-host-" + Guid.NewGuid().ToString("N") + ".ready");
        var before = Directory.GetFiles(rootPath, "hold-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
        File.WriteAllText(config.GraphConfig + ".spawnhold", "");
        Process? host = null, service = null, descendant = null;
        try
        {
            host = Process.Start(new ProcessStartInfo(Environment.ProcessPath!,
                "--manager-crash-host \"" + config.GraphConfig + "\" " + config.RestPort + " " + config.GrpcPort + " " + config.ModelAlias +
                " \"" + ready + "\"") { UseShellExecute = false, CreateNoWindow = true })!;
            await Until(() => File.Exists(ready));
            service = Process.GetProcessById(int.Parse(File.ReadAllText(ready), System.Globalization.CultureInfo.InvariantCulture));
            await Until(() => Directory.GetFiles(rootPath, "hold-*").Any(path => !before.Contains(path)));
            var hold = Directory.GetFiles(rootPath, "hold-*").First(path => !before.Contains(path));
            descendant = Process.GetProcessById(int.Parse(Path.GetFileName(hold)[5..], System.Globalization.CultureInfo.InvariantCulture));
            Check(!service.HasExited && !descendant.HasExited);

            host.Kill();
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(PortFree(config.RestPort) && PortFree(config.GrpcPort));
        }
        finally { await Reap(host, service, descendant); }
    }
    // Owned fixture processes must never outlive a failed assertion or timeout.
    private static async Task Reap(params Process?[] processes)
    {
        foreach (var process in processes)
        {
            if (process is null) continue;
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            finally { process.Dispose(); }
        }
    }
    private static async Task CrashBeforeResumeReapsChild()
    {
        var config = Definition();
        var ready = Path.Combine(root, "crash-window-" + Guid.NewGuid().ToString("N") + ".ready");
        Process? host = null, suspended = null;
        try
        {
            host = Process.Start(new ProcessStartInfo(Environment.ProcessPath!,
                "--manager-crash-window \"" + config.GraphConfig + "\" " + config.RestPort + " " + config.GrpcPort + " " + config.ModelAlias +
                " \"" + ready + "\"") { UseShellExecute = false, CreateNoWindow = true })!;
            await Until(() => File.Exists(ready) && new FileInfo(ready).Length > 0);
            suspended = Process.GetProcessById(int.Parse(File.ReadAllText(ready), System.Globalization.CultureInfo.InvariantCulture));
            Check(!suspended.HasExited && !File.Exists(config.GraphConfig + ".pids"));
            host.Kill();
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await suspended.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(!File.Exists(config.GraphConfig + ".pids"));
        }
        finally { await Reap(host, suspended); }
    }
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true)] private static extern bool IsProcessInJob(SafeHandle process, SafeHandle job, out bool result);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeWaitHandle CreateJobObjectW(IntPtr security, string? name);
    private static async Task HandleInheritanceRestricted()
    {
        var config = Definition();
        var name = @"Local\hermes-runtime-inherit-" + Guid.NewGuid().ToString("N");
        using var marker = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        Check(SetHandleInformation(marker.SafeWaitHandle, 1, 1));
        var value = marker.SafeWaitHandle.DangerousGetHandle().ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Positive control: an unrestricted bInheritHandles launch must see the same event, proving the probe is real.
        using (var control = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--inherit-probe " + name + " " + value)
            { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!)
        {
            try { Check(await control.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "True"); }
            finally { await Reap(control); }
        }
        File.WriteAllText(config.GraphConfig + ".inherit", name + " " + value);
        await using var manager = Manager(config); await manager.StartAsync(none);
        Check(File.ReadAllText(config.GraphConfig + ".inherited") == "False");
        await manager.StopAsync(none);
    }
    private static async Task SimultaneousLaunchEof()
    {
        for (int round = 0; round < 2; round++)
        {
            var configs = Enumerable.Range(0, 4).Select(_ => Definition()).ToArray();
            var managers = configs.Select(Manager).ToArray();
            try
            {
                await Task.WhenAll(managers.Select(manager => manager.StartAsync(none)));
                // Stop one at a time so siblings are alive; a leaked sibling pipe end would block this child's EOF or drain.
                for (int index = 0; index < managers.Length; index++)
                {
                    var timer = Stopwatch.StartNew();
                    await managers[index].StopAsync(none);
                    Check(File.Exists(configs[index].GraphConfig + ".eof") && managers[index].State == ServiceState.Stopped &&
                        timer.Elapsed < TimeSpan.FromMilliseconds(900));
                }
            }
            finally { foreach (var manager in managers) await manager.DisposeAsync(); }
        }
    }
    private static async Task JobMembershipAtCreation()
    {
        var config = Definition();
        using var unrelated = CreateJobObjectW(IntPtr.Zero, null);
        Check(!unrelated.IsInvalid);
        var observed = new List<(int Pid, bool Member, bool Unrelated)>();
        SupervisorHooks.Set("launchObserved", new Action<int, SafeHandle, SafeHandle>((pid, process, job) =>
        {
            Check(IsProcessInJob(process, job, out var member));
            Check(IsProcessInJob(process, unrelated, out var foreign));
            lock (observed) observed.Add((pid, member, foreign));
        }));
        try
        {
            await using var manager = Manager(config); await manager.StartAsync(none);
            Check(observed is [{ Member: true, Unrelated: false } entry] && entry.Pid == Pids(config).Single());
            await manager.StopAsync(none);
        }
        finally { SupervisorHooks.Set("launchObserved", null); }
    }
    private static async Task CleanupFaultsStillCloseJob()
    {
        var config = Definition();
        var before = Directory.GetFiles(root, "hold-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
        File.WriteAllText(config.GraphConfig + ".spawnhold", "");
        var faults = new List<string>();
        Process? service = null, descendant = null;
        // Skipping TerminateJobObject leaves only the kill-on-close job handle to reap the descendant.
        SupervisorHooks.Set("cleanupFault", new Action<string>(stage => { lock (faults) faults.Add(stage); throw new IOException("injected " + stage); }));
        try
        {
            var manager = Manager(config);
            await manager.StartAsync(none);
            service = Process.GetProcessById(Pids(config).Single());
            await Until(() => Directory.GetFiles(root, "hold-*").Any(path => !before.Contains(path)));
            descendant = Process.GetProcessById(int.Parse(Path.GetFileName(Directory.GetFiles(root, "hold-*").First(path => !before.Contains(path)))[5..],
                System.Globalization.CultureInfo.InvariantCulture));
            await manager.StopAsync(none);
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(faults.SequenceEqual(["terminate", "streams"]) && service.HasExited && descendant.HasExited &&
                manager.State == ServiceState.Failed && Reason(config, RuntimeReason.CleanupFailed) && !await manager.IsRunningAsync(none) &&
                manager.Current == null && PortFree(config.RestPort) && PortFree(config.GrpcPort));

            var pids = Pids(config);
            Check(pids.Length == 1 && pids[0] == service.Id);
            var holdsAfterStop = Directory.GetFiles(root, "hold-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(holdsAfterStop.SetEquals(before.Append(Path.Combine(root, "hold-" + descendant.Id))));

            await Reject(manager.StartAsync(none));
            Check(manager.State == ServiceState.Failed && manager.Current == null &&
                Pids(config).SequenceEqual(pids) && PortFree(config.RestPort) && PortFree(config.GrpcPort) &&
                Directory.GetFiles(root, "hold-*").ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(holdsAfterStop));

            await manager.DisposeAsync();
            Check(manager.State == ServiceState.Failed);

            // Validate DisposeAsync finalization when StopAsync throws: lifetime CTS must still be disposed.
            var disposeConfig = Definition();
            var disposeManager = Manager(disposeConfig);
            var childField = typeof(ServiceSupervisor).GetField("child", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("Missing child field");
            var lifetimeField = typeof(ServiceSupervisor).GetField("lifetime", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("Missing lifetime field");
            await disposeManager.StartAsync(none);
            await disposeManager.StopAsync(none);
            var lifetime = (CancellationTokenSource?)lifetimeField.GetValue(disposeManager) ?? throw new InvalidOperationException("Missing lifetime");
            childField.SetValue(disposeManager, Process.GetCurrentProcess());
            try { await disposeManager.DisposeAsync(); throw new Exception("Expected dispose failure."); }
            catch (InvalidOperationException) { }
            finally { childField.SetValue(disposeManager, null); }
            bool disposedLifetime = false;
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { disposedLifetime = true; }
            Check(disposedLifetime);
            await disposeManager.DisposeAsync();
        }
        finally { SupervisorHooks.Set("cleanupFault", null); await Reap(service, descendant); }
    }
    private static async Task RestartGenerationUnaffected()
    {
        var config = Definition(retries: 1);
        await using var manager = Manager(config);
        await manager.StartAsync(none);
        var previous = manager.Current!;
        using (var child = Process.GetProcessById(Pids(config).Single())) child.Kill();
        await Until(() => manager.Current is { } next && next != previous);
        var current = manager.Current!;
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, config.RestPort);
        Check(!manager.ApprovesPeer(previous, socket) && manager.ApprovesPeer(current, socket));
        await manager.StopAsync(none);

        // Explicit start after a successful cleanup remains supported.
        await manager.StartAsync(none);
        Check(manager.Current != null && await manager.IsRunningAsync(none));
        await manager.StopAsync(none);
        Check(manager.State == ServiceState.Stopped && manager.Current == null);
    }
    internal static async Task<int> Run()
    {
        Directory.CreateDirectory(root); int passed = 0;
        try
        {
            foreach (var test in new Func<Task>[] { ExplicitLaunchEnvironment, IdleWorkerRevocation, ReadyAndStop, Deadline, EarlyExits, Cancel, Collision, Independent, SubstitutedListener, Policy, SequentialProvisioning,
                EnrollmentPrerequisites, EnrolledWorkerLifetime, EnrollmentCrashRecovery, EnrollmentRecoverySafety, EnrollmentConsoleModes, EnrolledWorkerEnvironment, WorkerExitRevokes,
                LlmKindBinding, LlmEnrolledWorker, LlmStaleGeneration, LlmWorkerExitRevokes, WhisperRejectsLlmFrames,
                LaunchFailureCleanup, RestartGenerationUnaffected, ManagerCrashReapsDescendants,
                HandleInheritanceRestricted, SimultaneousLaunchEof, JobMembershipAtCreation, CleanupFaultsStillCloseJob, CrashBeforeResumeReapsChild })
            {
                await test(); Console.WriteLine("PASS " + test.Method.Name); passed++;
            }
            Check(!JsonSerializer.Serialize(log.Snapshot().Select(row => new { row.Destination, row.Event })).Contains(Fixture.Secret));
            foreach (var path in Directory.GetFiles(root, "*.pids"))
                foreach (var pid in File.ReadLines(path).Select(int.Parse))
                    try { using var exited = Process.GetProcessById(pid); Check(exited.HasExited); } catch (ArgumentException) { }
            Console.WriteLine($"PASS sanitized diagnostics and child cleanup\n{passed + 1} passed, 0 failed"); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Directory.Delete(root, true); }
    }
}