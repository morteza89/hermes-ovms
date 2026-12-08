using System.Diagnostics;
using System.Text.RegularExpressions;

namespace HermesOvms.RuntimeManager;

public enum ServiceKind { Llm, Whisper }
public enum ServiceState { Stopped, Starting, Ready, Degraded, Failed, Stopping }
public enum RuntimeReason { Requested, ProbeAccepted, PortOccupied, LaunchFailed, EarlyExit, LostProcess, ProbeFailed, Deadline, Retry, Exhausted, Reaped, CleanupFailed }
public sealed record RuntimeEvent(ServiceKind Service, ServiceState State, RuntimeReason Reason, int Attempt);

public sealed record ServiceDefinition(int Schema, ServiceKind Service, string Executable, string GraphConfig,
    int RestPort, int GrpcPort, string ModelAlias, string Device, TimeSpan StartupTimeout, TimeSpan ProbeTimeout,
    int Restarts, TimeSpan Backoff, string LogDestination)
{
    internal void Validate()
    {
        static bool LocalPath(string path) => Path.IsPathFullyQualified(path) &&
            Regex.IsMatch(path, @"\A[A-Za-z]:\\") && string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase);
        if (Schema != 1 || !Enum.IsDefined(Service) || Device != "GPU" || !LocalPath(Executable) ||
            !Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !LocalPath(GraphConfig) ||
            !GraphConfig.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            RestPort is < 1024 or > 65535 || GrpcPort is < 1024 or > 65535 || RestPort == GrpcPort ||
            !Regex.IsMatch(ModelAlias, @"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,127}\z") ||
            !Regex.IsMatch(LogDestination, @"\A[A-Za-z0-9_-]{1,48}\z") ||
            StartupTimeout <= TimeSpan.Zero || StartupTimeout > TimeSpan.FromMinutes(10) ||
            ProbeTimeout <= TimeSpan.Zero || ProbeTimeout > StartupTimeout || Restarts is < 0 or > 5 ||
            Backoff < TimeSpan.FromMilliseconds(10) || Backoff > TimeSpan.FromSeconds(10))
            throw new ArgumentException("Rejected runtime service definition.");
    }

    internal ProcessStartInfo LaunchInfo()
    {
        var info = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Executable)!, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        var system = Environment.SystemDirectory;
        if (!Environment.Is64BitProcess || !Path.IsPathFullyQualified(system) || Path.GetDirectoryName(system) is not {} windows)
            throw new InvalidOperationException("Expected the native Windows system directory.");
        info.Environment.Clear();
        info.Environment["SystemRoot"] = windows;
        info.Environment["WINDIR"] = windows;
        info.Environment["PATH"] = system;
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var argument in new[] { "--config_path", GraphConfig, "--rest_bind_address", "127.0.0.1", "--rest_port",
            RestPort.ToString(System.Globalization.CultureInfo.InvariantCulture), "--grpc_bind_address", "127.0.0.1", "--port",
            GrpcPort.ToString(System.Globalization.CultureInfo.InvariantCulture) }) info.ArgumentList.Add(argument);
        return info;
    }
}

public interface IRuntimeApproval
{
    bool Allows(ServiceDefinition definition);
}