using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using HermesOvms.RuntimeManager;

if (args.Length != 1 || !Console.IsInputRedirected) return 2;
string root = Path.GetFullPath("experiments/2B");
var definition = new ServiceDefinition(1, ServiceKind.Whisper, Path.GetFullPath(@"experiments\2C.2\obj\verified-runtime\ovms\ovms.exe"),
    Path.Combine(root, "whisper.json"), 18080, 19000, "whisper-large-v3-turbo-fp16-ov", "GPU", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(4), 0, TimeSpan.FromMilliseconds(100), "trial");
using var self = Process.GetCurrentProcess();
await using var supervisor = new ServiceSupervisor(definition, new TrialApproval(definition), new RuntimeLog());
using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(8));
Process? worker = null;
Task? server = null;
CancellationTokenSource? channel = null;
async Task Revoke()
{
    channel?.Cancel();
    try { if (server != null) await server; } catch (OperationCanceledException) { }
    channel?.Dispose(); channel = null; server = null; worker?.Dispose(); worker = null;
}
try
{
    Console.WriteLine("CONTROL");
    while (await Console.In.ReadLineAsync(lifetime.Token) is { } line)
    {
        if (line == "quit") break;
        if (line == "start") { await supervisor.StartAsync(lifetime.Token); Console.WriteLine("READY " + supervisor.Current!.Generation); }
        else if (line == "stop") { await supervisor.StopAsync(lifetime.Token); Console.WriteLine("STOPPED"); }
        else if (line == "revoke") { await Revoke(); Console.WriteLine("REVOKED"); }
        else if (line.Split(' ') is ["worker", var id, var birth])
        {
            await Revoke(); worker = Process.GetProcessById(int.Parse(id)); _ = worker.SafeHandle;
            if (worker.HasExited || worker.StartTime.ToUniversalTime().ToFileTimeUtc() != long.Parse(birth) ||
                worker.SessionId != self.SessionId || !string.Equals(worker.MainModule!.FileName, args[0], StringComparison.OrdinalIgnoreCase)) return 3;
            var bridge = new WorkerPipe(supervisor, worker); channel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            server = bridge.ServeAsync(channel.Token);
            Console.WriteLine("INSTANCE " + bridge.Instance.ToString("N"));
        }
        else return 4;
    }
}
finally { await Revoke(); }
return 0;

sealed class TrialApproval(ServiceDefinition approved) : IRuntimeApproval
{
    static string Digest(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    public bool Allows(ServiceDefinition candidate) => candidate == approved &&
        Digest(candidate.Executable) == "D5DB76D49A35371B5A36549177DB7B41E220B0BDE68163DA6B18A61466E2BAE6" &&
        Digest(candidate.GraphConfig) == "7E4437D3FD60AE8F2ABBCD4573DADDF6194AE9D853CD2B95C30E66C3E668E49B" &&
        Digest(Path.Combine(Path.GetDirectoryName(candidate.GraphConfig)!, @"obj\v2026.5.0\models\0250c28d68c7c10d6b5cb39707e876c0c66ab6f8\graph.pbtxt")) ==
            "FFE48D46E26CF002C962CAD9589D6DA9F9ADBE312F554AADEC39A9B7BA3ED63C";
}