using System.Runtime.InteropServices;
using System.Security.Principal;

namespace HermesOvms.HermesBootstrap;

public sealed record HostFacts(bool IsWindows, int WindowsBuild, Architecture OsArchitecture, Architecture ProcessArchitecture, bool Elevated);

public interface IHostProbe { HostFacts Read(); }

public sealed class WindowsHostProbe : IHostProbe
{
    public HostFacts Read()
    {
        var windows = OperatingSystem.IsWindows();
        // Split-token administrators are reported as non-elevated until the process is actually elevated.
        var elevated = windows && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        return new(windows, Environment.OSVersion.Version.Build, RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture, elevated);
    }
}

public static class HostPolicy
{
    // Standard-user, x64 only; elevation is refused rather than used so Windows consent and per-user registration stay intact.
    public static Rejection? Check(HostFacts host, HermesDesktopPin pin) =>
        !host.IsWindows || host.WindowsBuild < pin.MinimumWindowsBuild ? Rejection.UnsupportedWindows :
        host.OsArchitecture != Architecture.X64 || host.ProcessArchitecture != Architecture.X64 ? Rejection.UnsupportedArchitecture :
        host.Elevated ? Rejection.ElevatedHost : null;
}
