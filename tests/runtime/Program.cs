using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HermesOvms.RuntimeManager;

if (args.Length != 0) return await Fixture.Child(args);
return await Cases.Run();

internal static class Fixture
{
    internal const string Secret = "PRIVATE-TRANSCRIPT-AND-CREDENTIAL";
    internal static async Task<int> Child(string[] args)
    {
        if (args is ["--idle-worker"]) { Console.ReadLine(); return 0; }
        if (args.Length != 10 || args[0] != "--config_path" || args[2] != "--rest_bind_address" || args[3] != "127.0.0.1" ||
            args[4] != "--rest_port" || args[6] != "--grpc_bind_address" || args[7] != "127.0.0.1" || args[8] != "--port") return 81;
        var path = args[1];
        if (File.Exists(path + ".launch") && (Environment.CurrentDirectory != Path.GetDirectoryName(Environment.ProcessPath) ||
            Environment.GetEnvironmentVariable("PATH") != Environment.SystemDirectory ||
            Environment.GetEnvironmentVariable("SystemRoot") != Path.GetDirectoryName(Environment.SystemDirectory) ||
            Environment.GetEnvironmentVariable("HERMES_FIXTURE_PARENT_ONLY") != null)) return 83;
        string alias = Path.GetFileNameWithoutExtension(path);
        Console.WriteLine(Secret); Console.Error.WriteLine(Secret);
        await File.AppendAllTextAsync(path + ".pids", Environment.ProcessId + "\n");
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
}

internal sealed class ExactApproval(ServiceDefinition definition) : IRuntimeApproval
{
    public bool Allows(ServiceDefinition requested) => requested == definition && requested.Executable == Environment.ProcessPath;
}

internal static class Cases
{
    private static readonly string root = Path.Combine(Path.GetTempPath(), "runtime fixture " + Guid.NewGuid().ToString("N"));
    private static readonly HashSet<int> ports = [];
    private static readonly RuntimeLog log = new();
    private static int sequence;
    private static readonly CancellationToken none = CancellationToken.None;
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
    internal static async Task<int> Run()
    {
        Directory.CreateDirectory(root); int passed = 0;
        try
        {
            foreach (var test in new Func<Task>[] { ExplicitLaunchEnvironment, IdleWorkerRevocation, ReadyAndStop, Deadline, EarlyExits, Cancel, Collision, Independent, SubstitutedListener, Policy, SequentialProvisioning })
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