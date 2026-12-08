using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using HermesOvms.Configuration;
using HermesOvms.HermesBootstrap;

namespace HermesOvms.Setup;

internal sealed class WindowsHermesDetector : IHermesDetector
{
    public HermesDetection Detect(IntegrationProfile profile)
    {
        // The qualified launcher is asked for its version and config path under a throwaway HERMES_HOME, never a real profile.
        var scratch = Directory.CreateTempSubdirectory("hermes-ovms-setup-detect-");
        try
        {
            var found = HermesInstallation.Detect(profile, scratch.CreateSubdirectory("home").FullName);
            return new(HermesState.Found, $"Hermes Agent v{found.MatchedPackage!.CliVersion} found; launcher SHA-256 matches the pin.",
                [$"Package {found.MatchedPackage.PackageFullName}", "Launcher: " + SetupDiagnosticSanitizer.DescribePath(found.Cli)]);
        }
        catch (HermesPackageUnavailableException error)
        {
            try
            {
                var packages = new Win32PackageRegistry().FindByFamilyAsync(profile.PackageFamily, CancellationToken.None).GetAwaiter().GetResult();
                if (packages.Count == 0) return HermesDetection.NotInstalled(error.Message);
                var versions = string.Join(", ", packages.Select(package => package.Version).Distinct());
                return new(HermesState.Unqualified, $"Hermes is installed ({versions}), but this preview does not support that package. No reinstall or downgrade was attempted.", [error.Message]);
            }
            catch (BootstrapException)
            {
                return new(HermesState.Unqualified, "Unable to verify the current user's Hermes registration. No installation was attempted.", []);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return new(HermesState.Unqualified, "Hermes Desktop is present but did not qualify: " + error.Message, []);
        }
        finally
        {
            try { scratch.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

internal sealed class ConfigurationIsolatedHomeInspector : IIsolatedHomeInspector
{
    public IsolatedHomeReport Inspect(IntegrationProfile profile, string pluginAssets, string home) =>
        IsolatedHomeVerifier.Verify(home, profile, pluginAssets);
}

internal sealed class EnvironmentStockProfileMonitor(Func<string, string?>? environment = null) : IStockProfileMonitor
{
    private IReadOnlyList<string> Homes => StockProfile.CandidateHomes(environment);

    public IReadOnlyList<StockProfileSnapshot> Capture() => Homes.Select(StockProfile.Capture).ToArray();

    public IReadOnlyList<StockProfileDrift> Compare(IReadOnlyList<StockProfileSnapshot> before) =>
        before.Select(snapshot => StockProfile.Compare(snapshot, StockProfile.Capture(snapshot.Home))).ToArray();

    public void RequireIsolated(string home) => StockProfile.RequireIsolated(home, Homes);
}

internal sealed class WindowsProcessObserver : IProcessObserver
{
    private const uint QueryLimitedInformation = 0x1000;

    public ObservedProcess? Observe(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return null;
            var started = process.StartTime.ToUniversalTime();
            var handle = OpenProcess(QueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var buffer = new StringBuilder(32768);
                var length = buffer.Capacity;
                return QueryFullProcessImageNameW(handle, 0, buffer, ref length) ? new(pid, buffer.ToString(), started) : null;
            }
            finally { CloseHandle(handle); }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int length);
}
