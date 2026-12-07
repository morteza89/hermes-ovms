using System.Runtime.InteropServices;
using Deployment = Windows.Management.Deployment;
using LauncherApi = Windows.System.Launcher;

namespace HermesOvms.HermesBootstrap;

// Uses the reserved App Installer protocol so Windows displays its own consent UI.
public sealed class ProtocolAppInstallerLauncher : IAppInstallerLauncher
{
    private const string AppInstallerFamily = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";

    public void Open(StagedDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        try
        {
            EnsureAppInstallerPresent();
            var stagedPath = descriptor.Path;
            if (!Path.IsPathFullyQualified(stagedPath) || !File.Exists(stagedPath) ||
                !stagedPath.EndsWith(".appinstaller", StringComparison.OrdinalIgnoreCase))
                throw new BootstrapException(Rejection.StageUnsafe);

            var source = new Uri(stagedPath).AbsoluteUri;
            var protocol = new Uri("ms-appinstaller:?source=" + Uri.EscapeDataString(source));
            if (!LauncherApi.LaunchUriAsync(protocol).AsTask().GetAwaiter().GetResult())
                throw new BootstrapException(Rejection.HandlerUnverified);
        }
        catch (BootstrapException)
        {
            throw;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            throw new BootstrapException(Rejection.LauncherFailed);
        }
    }

    private static void EnsureAppInstallerPresent()
    {
        var manager = new Deployment.PackageManager();
        if (!manager.FindPackagesForUser(string.Empty, AppInstallerFamily).Any())
            throw new BootstrapException(Rejection.HandlerUnverified);
    }
}