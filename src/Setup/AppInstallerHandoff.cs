using System.Runtime.InteropServices;
using HermesOvms.HermesBootstrap;

namespace HermesOvms.Setup;

internal interface IAppInstallerActivator
{
    void Activate(string appUserModelId, string arguments);
}

// Starts the App Installer package by AUMID, so Windows - not a mutable .appinstaller file association - decides which code runs.
internal sealed class ShellAppInstallerActivator : IAppInstallerActivator
{
    public void Activate(string appUserModelId, string arguments)
    {
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        Marshal.ThrowExceptionForHR(manager.ActivateApplication(appUserModelId, arguments, 0, out _));
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string? arguments, int options, out uint processId);
        [PreserveSig] int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string? verb, out uint processId);
        [PreserveSig] int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, out uint processId);
    }

    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager;
}

// Opens the verified staged descriptor only in the genuine Microsoft App Installer package; anything else is refused.
internal sealed class VerifiedAppInstallerLauncher(IPackageRegistry registry, IAppInstallerActivator activator) : IAppInstallerLauncher
{
    internal const string Family = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    internal const string PublisherId = "8wekyb3d8bbwe";
    internal const string Aumid = Family + "!App";

    public void Open(StagedDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var path = descriptor.Path;
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".appinstaller", StringComparison.OrdinalIgnoreCase) || path.Contains('"') || !File.Exists(path))
            throw new BootstrapException(Rejection.StageUnsafe);
        var packages = registry.FindByFamilyAsync(Family, CancellationToken.None).GetAwaiter().GetResult();
        if (packages.Count != 1 || !IsGenuine(packages[0])) throw new BootstrapException(Rejection.HandlerUnverified);
        try { activator.Activate(Aumid, "\"" + path + "\""); }
        catch (Exception error) when (error is COMException or InvalidCastException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new BootstrapException(Rejection.LauncherFailed);
        }
    }

    internal static bool IsGenuine(RegisteredPackage package) =>
        package.Name == "Microsoft.DesktopAppInstaller" && package.PublisherId == PublisherId &&
        (string.Equals(package.SignatureKind, "Store", StringComparison.OrdinalIgnoreCase) || string.Equals(package.SignatureKind, "System", StringComparison.OrdinalIgnoreCase)) &&
        package.StatusOk && !package.IsDevelopmentMode && !package.IsFramework && !package.IsResourcePackage && !package.IsOptional && !package.IsBundle;
}

internal sealed class HermesDesktopAcquirer : IHermesAcquirer
{
    public async Task<AcquireResult> AcquireAsync(Func<AcquirePrompt, Task<bool>> confirm, IProgress<string> log, CancellationToken cancellationToken)
    {
        var pin = HermesDesktopPin.ReviewedStable;
        var registry = new Win32PackageRegistry();
        using var transport = new HttpsAssetTransport(pin.Host);
        var stageRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesOvms-Setup", "bundle-stage");
        var installer = new PackageManagerBundleInstaller(
            pin,
            transport,
            registry,
            new WindowsHostProbe(),
            stageRoot,
            new BootstrapOptions { AllowReviewedEvidencePin = true, ObservationTimeout = TimeSpan.FromMinutes(3), PollInterval = TimeSpan.FromSeconds(3) });
        try
        {
            if (!await confirm(new(pin.PackageName, pin.Publisher, pin.PackageVersion.ToString(), pin.Host, pin.BundleSize, pin.UpdateCheckHours, pin.Provenance.ToString())))
                return new(AcquireStatus.Declined, "Pinned Hermes package install was declined.");
            var result = await installer.InstallAsync(new Progress<PackageInstallProgress>(item =>
                log.Report($"Hermes install [{item.Phase}] {item.Message}")), cancellationToken);
            if (result.Status == InstallStatus.Blocked && result.Reason == Rejection.PackageManagerUnavailable)
            {
                log.Report("Direct PackageManager APIs are unavailable on this target/runtime. Falling back to COM activation of verified App Installer (Windows UI path). ");
                var bootstrapper = new HermesDesktopBootstrapper(
                    pin,
                    transport,
                    registry,
                    new WindowsHostProbe(),
                    new VerifiedAppInstallerLauncher(registry, new ShellAppInstallerActivator()),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesOvms-Setup", "appinstaller-stage"),
                    new BootstrapOptions { AllowReviewedEvidencePin = true, ObservationTimeout = TimeSpan.FromMinutes(30), PollInterval = TimeSpan.FromSeconds(3) });
                var descriptor = await bootstrapper.AcquireDescriptorAsync(cancellationToken);
                return Translate(await bootstrapper.InstallAsync(descriptor, descriptor.Prompt.Accept(), cancellationToken));
            }

            return Translate(result);
        }
        catch (OperationCanceledException) { return new(AcquireStatus.Cancelled, "Cancelled before package registration completed."); }
        catch (BootstrapException error) { return new(AcquireStatus.Failed, Describe(error.Reason)); }
    }

    // A handoff is never success on its own: the caller must re-detect and qualify the package.
    internal static AcquireResult Translate(InstallResult result) => result.Status switch
    {
        InstallStatus.AlreadyRegistered =>
            new(AcquireStatus.HandedOff, "Windows already had the exact Hermes package registration for this user."),
        InstallStatus.Registered =>
            new(AcquireStatus.HandedOff, "Windows registered the exact Hermes package for this user."),
        InstallStatus.Blocked => new(AcquireStatus.Blocked, Describe(result.Reason)),
        _ => new(AcquireStatus.Blocked, "Hermes installation did not complete.")
    };

    internal static string Describe(Rejection? reason) => reason switch
    {
        Rejection.StorePackagePresent => "A Store Hermes package is registered; it keeps its own update owner and cannot be replaced by Setup.",
        Rejection.DifferentPackageRegistered => "A different Hermes package is registered for this user; Setup will not replace it.",
        Rejection.ElevatedHost => "Setup is running elevated. Run it as a standard user so Windows consent and per-user registration stay intact.",
        Rejection.UnsupportedWindows => "This Windows build is below the pinned minimum.",
        Rejection.UnsupportedArchitecture => "Only x64 Windows is supported.",
        Rejection.HandlerUnverified => "The genuine Microsoft App Installer package could not be verified on this machine.",
        Rejection.LauncherFailed => "Windows did not start App Installer.",
        Rejection.PackageManagerUnavailable => "Windows PackageManager install APIs are unavailable in this runtime/target.",
        Rejection.BundleDigestMismatch => "Downloaded bundle digest did not match the published pinned SHA-256.",
        Rejection.BundleSignatureInvalid => "The staged bundle signature did not match the pinned publisher identity.",
        Rejection.PackageInstallFailed => "Windows PackageManager failed to register the bundle for this user.",
        Rejection.RegistryUnavailable => "The Windows package registry could not be read.",
        null => "Blocked.",
        _ => "Hermes bootstrap rejected: " + reason
    };
}
