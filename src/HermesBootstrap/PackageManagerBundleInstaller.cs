using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Deployment = Windows.Management.Deployment;

namespace HermesOvms.HermesBootstrap;

public sealed record PackageInstallProgress(string Phase, long Completed, long Total, string Message);

public sealed class PackageManagerBundleInstaller
{
    private readonly HermesDesktopPin pin;
    private readonly IAssetTransport transport;
    private readonly IPackageRegistry registry;
    private readonly HermesDesktopPlanner planner;
    private readonly string stageRoot;
    private readonly BootstrapOptions options;
    private readonly TimeProvider clock;
    private readonly Func<Deployment.PackageManager> packageManagerFactory;

    public PackageManagerBundleInstaller(
        HermesDesktopPin pin,
        IAssetTransport transport,
        IPackageRegistry registry,
        IHostProbe host,
        string stageRoot,
        BootstrapOptions? options = null,
        TimeProvider? clock = null,
        Func<Deployment.PackageManager>? packageManagerFactory = null)
    {
        this.pin = pin;
        this.transport = transport;
        this.registry = registry;
        this.stageRoot = stageRoot;
        this.options = options ?? new BootstrapOptions();
        this.clock = clock ?? TimeProvider.System;
        this.packageManagerFactory = packageManagerFactory ?? (() => new Deployment.PackageManager());
        planner = new(pin, host, registry, this.options);
    }

    public async Task<InstallResult> InstallAsync(IProgress<PackageInstallProgress>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        RequirePreview(cancellation);

        var assessment = await planner.AssessAsync(cancellation);
        if (assessment.Kind == PlanKind.Blocked)
        {
            if (assessment.Reason == Rejection.UpdateOwnerUnverified && assessment.Existing is not null)
            {
                return new(InstallStatus.AlreadyRegistered, assessment.Reason, assessment.Existing, assessment.Owner);
            }

            return new(InstallStatus.Blocked, assessment.Reason, assessment.Existing, assessment.Owner);
        }

        var stagedPath = await EnsureStagedBundleAsync(progress, cancellation);

        progress?.Report(new("install", 0, 100, "Installing Hermes package for current user via Windows PackageManager API."));
        await InstallWithPackageManagerAsync(stagedPath, progress, cancellation);

        progress?.Report(new("register", 0, 1, "Waiting for package registration confirmation."));
        var registered = await WaitForRegisteredPackageAsync(cancellation);
        if (registered is null)
        {
            return new(InstallStatus.Blocked, Rejection.RegistryUnavailable, null, OwnerStatus.NotApplicable);
        }

        return new(InstallStatus.Registered, null, registered, OwnerStatus.Unverified);
    }

    private async Task<string> EnsureStagedBundleAsync(IProgress<PackageInstallProgress>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var finalPath = PrepareStagePath(stageRoot, pin);
        var reused = false;

        if (File.Exists(finalPath))
        {
            progress?.Report(new("stage", 0, pin.BundleSize, "Reusing staged bundle candidate and verifying pinned SHA-256."));
            await VerifyBundleHashAsync(finalPath, cancellation);
            reused = true;
        }

        if (!reused)
        {
            progress?.Report(new("download", 0, pin.BundleSize, "Downloading official Hermes MSIX bundle to private staging."));
            var temporary = finalPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var transfer = await transport.DownloadAsync(
                        pin.BundleUri,
                        new TransferLimits(pin.BundleSize, options.BundleDeadline, options.StallTimeout),
                        stream,
                        new Progress<long>(received =>
                            progress?.Report(new("download", received, pin.BundleSize, $"Downloaded {received:N0}/{pin.BundleSize:N0} bytes."))),
                        cancellation);

                    cancellation.ThrowIfCancellationRequested();
                    if (transfer.Bytes != pin.BundleSize)
                    {
                        throw new BootstrapException(Rejection.SizeMismatch);
                    }

                    if (!transfer.Sha256.Equals(pin.BundleSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new BootstrapException(Rejection.BundleDigestMismatch);
                    }

                    await stream.FlushAsync(cancellation);
                }

                File.Move(temporary, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                // Another concurrent run staged the same pinned file first; verify it and continue.
                await VerifyBundleHashAsync(finalPath, cancellation);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch (IOException)
                {
                    // Best effort cleanup only.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best effort cleanup only.
                }
            }
        }

        progress?.Report(new("stage", pin.BundleSize, pin.BundleSize, "Pinned bundle staged and digest verified."));
        return finalPath;
    }

    private async Task VerifyBundleHashAsync(string path, CancellationToken cancellation)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != pin.BundleSize)
        {
            throw new BootstrapException(Rejection.SizeMismatch);
        }

        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation));
        if (!digest.Equals(pin.BundleSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new BootstrapException(Rejection.BundleDigestMismatch);
        }
    }

    private async Task InstallWithPackageManagerAsync(string bundlePath, IProgress<PackageInstallProgress>? progress, CancellationToken cancellation)
    {
        Deployment.PackageManager manager;
        try
        {
            manager = packageManagerFactory();
        }
        catch (Exception error) when (error is TypeLoadException or MissingMethodException or NotSupportedException)
        {
            throw new BootstrapException(Rejection.PackageManagerUnavailable);
        }

        var bundleUri = new Uri(bundlePath);
        try
        {
            var operation = manager.AddPackageAsync(bundleUri, null, Deployment.DeploymentOptions.None);
            operation.Progress = (_, deploymentProgress) =>
            {
                var percent = ReadPercent(deploymentProgress);
                progress?.Report(new("install", percent, 100, $"Windows PackageManager install progress: {percent}%"));
            };

            using var registration = cancellation.Register(() =>
            {
                try { operation.Cancel(); } catch { }
            });

            await operation.AsTask(cancellation);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is TypeLoadException or MissingMethodException or NotSupportedException)
        {
            throw new BootstrapException(Rejection.PackageManagerUnavailable);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException)
        {
            throw new BootstrapException(Rejection.PackageInstallFailed);
        }
    }

    private async Task<RegisteredPackage?> WaitForRegisteredPackageAsync(CancellationToken cancellation)
    {
        var deadline = clock.GetUtcNow() + options.ObservationTimeout;
        while (clock.GetUtcNow() < deadline)
        {
            cancellation.ThrowIfCancellationRequested();
            var packages = await registry.FindByFamilyAsync(pin.FamilyName, cancellation);
            var match = packages.FirstOrDefault(package =>
                package.FullName == pin.FullName &&
                package.Name == pin.PackageName &&
                package.Version == pin.PackageVersion &&
                package.Architecture == pin.Architecture &&
                package.PublisherId == PackageIdentity.PublisherId(pin.Publisher) &&
                package.StatusKnown &&
                package.StatusOk &&
                !package.IsDevelopmentMode &&
                !package.IsFramework &&
                !package.IsResourcePackage &&
                !package.IsOptional &&
                !package.IsBundle &&
                !string.Equals(package.SignatureKind, "Unsigned", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(package.SignatureKind, "Unknown", StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                return match;
            }

            await Task.Delay(options.PollInterval, clock, cancellation);
        }

        return null;
    }

    private static int ReadPercent(object deploymentProgress)
    {
        var type = deploymentProgress.GetType();
        foreach (var name in new[] { "Percentage", "percentage" })
        {
            var property = type.GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.IgnoreCase);
            if (property?.PropertyType == typeof(uint) || property?.PropertyType == typeof(int))
            {
                var value = property.GetValue(deploymentProgress);
                return value is null ? 0 : Convert.ToInt32(value);
            }
        }

        return 0;
    }

    private static string PrepareStagePath(string stageRoot, HermesDesktopPin pin)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(stageRoot) || stageRoot.StartsWith("\\\\", StringComparison.Ordinal))
        {
            throw new BootstrapException(Rejection.StageUnsafe);
        }

        var root = Path.GetFullPath(stageRoot);
        if (root.IndexOf(':', 2) >= 0 || root.Split('\\').Any(part => part.EndsWith(' ') || part.EndsWith('.')))
        {
            throw new BootstrapException(Rejection.StageUnsafe);
        }

        var bundleDirectory = Path.Combine(root, "hermes-desktop", pin.BundleSha256.ToLowerInvariant());
        CreatePrivateDirectory(root);
        CreatePrivateDirectory(Path.Combine(root, "hermes-desktop"));
        CreatePrivateDirectory(bundleDirectory);
        RequirePrivate(new DirectoryInfo(bundleDirectory).GetAccessControl());
        return Path.Combine(bundleDirectory, "HermesBundled-2026.6864.2132.0-win.msixbundle");
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            RequirePrivate(new DirectoryInfo(path).GetAccessControl());
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(identity.User!);
        foreach (var sid in new[]
                 {
                     identity.User!,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        new DirectoryInfo(path).Create(security);
    }

    private static void RequirePrivate(FileSystemSecurity security)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var allowed = new[]
        {
            identity.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };

        if (!allowed.Contains(security.GetOwner(typeof(SecurityIdentifier))))
        {
            throw new BootstrapException(Rejection.StageUnsafe);
        }

        const FileSystemRights mutation =
            FileSystemRights.Write |
            FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutation) != 0 && !allowed.Contains(rule.IdentityReference))
            {
                throw new BootstrapException(Rejection.StageUnsafe);
            }
        }
    }

    private void RequirePreview(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!ReferenceEquals(pin, HermesDesktopPin.ReviewedStable) || !options.AllowReviewedEvidencePin)
        {
            throw new BootstrapException(Rejection.PinNotReleaseAuthorized);
        }
    }
}
