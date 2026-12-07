using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using HermesOvms.HermesBootstrap;

namespace HermesOvms.Setup;

internal sealed record HermesProvisioningResult(bool Success, bool ReusedExisting, string Message);

internal interface IHermesDesktopProvisioner
{
    Task<HermesProvisioningResult> EnsureInstalledAsync(IProgress<string> progress, CancellationToken cancellationToken);
}

internal sealed class HermesDesktopProvisioner : IHermesDesktopProvisioner
{
    private const string StoreHermesFamily = "NousResearchInc.HermesAgent_sznbd6dv1j3v4";

    public async Task<HermesProvisioningResult> EnsureInstalledAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pin = HermesDesktopPin.ReviewedStable;
        var registry = new Win32PackageRegistry();

        var reviewed = await registry.FindByFamilyAsync(pin.FamilyName, cancellationToken);
        if (reviewed.Count > 0)
        {
            progress.Report("Hermes package is already registered for this user; reusing stock Hermes.");
            return new(true, true, "Reused existing Hermes package registration.");
        }

        var store = await registry.FindByFamilyAsync(StoreHermesFamily, cancellationToken);
        if (store.Count > 0)
        {
            progress.Report("Stock Hermes Store package detected; reusing existing stock Hermes.");
            return new(true, true, "Reused existing Store Hermes registration.");
        }

        progress.Report("Stock Hermes was not detected. Installing the pinned official Hermes MSIX bundle via Windows PackageManager API.");
        using var transport = new HttpsAssetTransport(pin.Host);
        var stageRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesOvms-Setup", "bundle-stage");
        var installer = new PackageManagerBundleInstaller(
            pin,
            transport,
            registry,
            new WindowsHostProbe(),
            stageRoot,
            new BootstrapOptions
            {
                AllowReviewedEvidencePin = true,
                ObservationTimeout = TimeSpan.FromMinutes(3),
                PollInterval = TimeSpan.FromSeconds(2)
            });

        try
        {
            var install = await installer.InstallAsync(new Progress<PackageInstallProgress>(item =>
                progress.Report($"Hermes install [{item.Phase}] {item.Message}")), cancellationToken);
            if (install.Status == InstallStatus.AlreadyRegistered)
            {
                progress.Report("Hermes package registration was detected during install checks; reusing stock Hermes.");
                return new(true, true, "Reused existing Hermes package registration.");
            }

            if (install.Status != InstallStatus.Registered)
            {
                return new(false, false, $"Direct Hermes package install was blocked: {Describe(install.Reason)}");
            }

            progress.Report("Hermes registration detected after direct PackageManager install.");
            return new(true, false, "Installed Hermes via direct Windows PackageManager API.");
        }
        catch (BootstrapException error)
        {
            return new(false, false, $"Direct Hermes package install was blocked: {Describe(error.Reason)}");
        }
    }

    private static string Describe(Rejection? reason) => reason switch
    {
        Rejection.StorePackagePresent => "A Store Hermes package is already registered and is preserved.",
        Rejection.DifferentPackageRegistered => "A different Hermes package is already registered for this user; Setup will not replace it.",
        Rejection.ElevatedHost => "Setup is running elevated. Run it as a standard user for per-user registration.",
        Rejection.UnsupportedWindows => "This Windows build is below the pinned minimum for the reviewed Hermes package.",
        Rejection.UnsupportedArchitecture => "Only x64 Windows is supported by this installer path.",
        Rejection.PackageManagerUnavailable => "Windows PackageManager install APIs are unavailable in this runtime/target.",
        Rejection.BundleDigestMismatch => "Downloaded bundle digest did not match the published pinned SHA-256.",
        Rejection.BundleSignatureInvalid => "The staged bundle signature did not match the pinned publisher identity.",
        Rejection.PackageInstallFailed => "Windows PackageManager failed to register the bundle for this user.",
        Rejection.RegistryUnavailable => "Package registration could not be confirmed after install.",
        null => "Blocked.",
        _ => "Hermes bootstrap rejected: " + reason
    };
}

internal sealed record LoopbackStartResult(bool Started, int? ProcessId, string? Endpoint, string Message);

internal interface ILoopbackRuntimeStarter
{
    Task<LoopbackStartResult> StartAsync(
        string previewExecutablePath,
        IReadOnlyDictionary<string, string?> environmentVariables,
        IProgress<string> progress,
        CancellationToken cancellationToken);
}

internal sealed class PreviewLoopbackRuntimeStarter : ILoopbackRuntimeStarter
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(2);
    private static readonly Regex ReadyRegex = new(@"\bREADY\s+(https?://127\.0\.0\.1:\d+)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<LoopbackStartResult> StartAsync(
        string previewExecutablePath,
        IReadOnlyDictionary<string, string?> environmentVariables,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = previewExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add("run-llm");
        startInfo.ArgumentList.Add("--developer-preview");
        startInfo.ArgumentList.Add("--approve-launch");

        foreach (var variable in environmentVariables)
        {
            if (variable.Value is null)
            {
                startInfo.Environment.Remove(variable.Key);
            }
            else
            {
                startInfo.Environment[variable.Key] = variable.Value;
            }
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
            return new(false, null, null, "Could not start preview runtime process.");

        var ready = new TaskCompletionSource<LoopbackStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tail = new Queue<string>();
        var gate = new object();

        void Observe(string? line, string stream)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            var sanitized = SetupDiagnosticSanitizer.SanitizeLine(line);
            progress.Report($"{stream}  {sanitized}");
            lock (gate)
            {
                tail.Enqueue(sanitized);
                while (tail.Count > 20)
                    tail.Dequeue();
            }

            var match = ReadyRegex.Match(sanitized);
            if (match.Success)
            {
                ready.TrySetResult(new(true, process.Id, match.Groups[1].Value, $"OVMS loopback is ready at {match.Groups[1].Value} (PID {process.Id})."));
            }
        }

        process.OutputDataReceived += (_, args) => Observe(args.Data, "OVMS");
        process.ErrorDataReceived += (_, args) => Observe(args.Data, "OVMS");
        process.Exited += (_, _) =>
        {
            if (!ready.Task.IsCompleted)
            {
                string reason;
                lock (gate)
                {
                    reason = tail.Count == 0 ? "(no output captured)" : string.Join(" | ", tail);
                }

                ready.TrySetResult(new(false, process.Id, null, $"Preview runtime exited before loopback readiness. Tail: {reason}"));
            }
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            var completed = await Task.WhenAny(ready.Task, Task.Delay(ReadyTimeout, cancellationToken));
            if (completed == ready.Task)
                return await ready.Task;

            TryTerminate(process);
            return new(false, process.Id, null, "Timed out waiting for OVMS loopback readiness; runtime process was terminated.");
        }
        catch (OperationCanceledException)
        {
            TryTerminate(process);
            throw;
        }
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort only.
        }
    }
}