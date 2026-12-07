using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HermesOvms.Setup;

internal sealed class SetupCoordinator
{
    private readonly IPreviewProcessRunner _runner;
    private readonly IHermesDesktopProvisioner _provisioner;
    private readonly ILoopbackRuntimeStarter _loopbackStarter;

    internal SetupCoordinator(IPreviewProcessRunner runner)
        : this(runner, new HermesDesktopProvisioner(), new PreviewLoopbackRuntimeStarter())
    {
    }

    internal SetupCoordinator(IPreviewProcessRunner runner, IHermesDesktopProvisioner provisioner, ILoopbackRuntimeStarter loopbackStarter)
    {
        _runner = runner;
        _provisioner = provisioner;
        _loopbackStarter = loopbackStarter;
    }

    internal async Task<SetupRunResult> RunAsync(SetupRequest request, IProgress<string> progress, CancellationToken cancellationToken)
    {
        ValidateRequest(request);

        if (request.Action == SetupAction.DemoInstall)
        {
            return await RunDemoInstallAsync(request, progress, cancellationToken);
        }

        return await RunPreviewActionAsync(request, progress, cancellationToken);
    }

    private async Task<SetupRunResult> RunPreviewActionAsync(SetupRequest request, IProgress<string> progress, CancellationToken cancellationToken)
    {

        progress.Report(BuildStartMessage(request.Action, request.PreviewExecutablePath));
        var firstRun = await _runner.RunAsync(
            request.PreviewExecutablePath,
            BuildArguments(request.Action),
            BuildEnvironment(request.ImportDirectory),
            progress,
            cancellationToken);

        if (firstRun.WasCancelled)
        {
            return new SetupRunResult(request.Action, -1, true, firstRun.ProcessMayRemain, false, false, false, false, firstRun.StdOut, firstRun.StdErr);
        }

        if ((request.Action is SetupAction.Install or SetupAction.Repair) && firstRun.ExitCode == 0)
        {
            progress.Report("Primary action succeeded. Running verify-installed before reporting installation success.");
            PreviewProcessResult verifyRun;
            try
            {
                verifyRun = await _runner.RunAsync(
                    request.PreviewExecutablePath,
                    BuildArguments(SetupAction.VerifyInstalled),
                    BuildEnvironment(request.ImportDirectory),
                    progress,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new SetupRunResult(
                    request.Action,
                    -1,
                    true,
                    false,
                    true,
                    true,
                    true,
                    false,
                    firstRun.StdOut,
                    firstRun.StdErr);
            }

            var combinedStdOut = firstRun.StdOut.Concat(verifyRun.StdOut).ToList();
            var combinedStdErr = firstRun.StdErr.Concat(verifyRun.StdErr).ToList();

            return new SetupRunResult(
                request.Action,
                verifyRun.ExitCode,
                verifyRun.WasCancelled,
                verifyRun.ProcessMayRemain,
                true,
                true,
                verifyRun.WasCancelled,
                verifyRun.ExitCode == 0 && !verifyRun.WasCancelled,
                combinedStdOut,
                combinedStdErr);
        }

        return new SetupRunResult(
            request.Action,
            firstRun.ExitCode,
            false,
            firstRun.ProcessMayRemain,
            false,
            false,
            false,
            request.Action == SetupAction.VerifyInstalled && firstRun.ExitCode == 0,
            firstRun.StdOut,
            firstRun.StdErr);
    }

    private async Task<SetupRunResult> RunDemoInstallAsync(SetupRequest request, IProgress<string> progress, CancellationToken cancellationToken)
    {
        progress.Report(BuildStartMessage(request.Action, request.PreviewExecutablePath));
        var logs = new List<string>();
        var errors = new List<string>();

        void Report(string line)
        {
            logs.Add(line);
            progress.Report(line);
        }

        Report("Demo foundation: detecting and provisioning stock Hermes package state.");
        var hermes = await _provisioner.EnsureInstalledAsync(progress, cancellationToken);
        logs.Add(hermes.Message);
        if (!hermes.Success)
        {
            errors.Add(hermes.Message);
            return new SetupRunResult(request.Action, 2, false, false, false, false, false, false, logs, errors);
        }

        if (hermes.ReusedExisting)
        {
            Report("Demo foundation: reusing existing stock Hermes registration.");
        }
        else
        {
            Report("Demo foundation: Hermes was installed via direct Windows PackageManager API.");
        }

        Report("Demo foundation: staging OVMS and models in isolated preview home.");
        var installRequest = request with { Action = SetupAction.Install };
        var staged = await RunPreviewActionAsync(installRequest, progress, cancellationToken);
        logs.AddRange(staged.StdOut);
        errors.AddRange(staged.StdErr);
        if (staged.WasCancelled || staged.ProcessMayRemain || staged.ExitCode != 0 || !staged.VerificationSucceeded)
        {
            return new SetupRunResult(
                request.Action,
                staged.ExitCode,
                staged.WasCancelled,
                staged.ProcessMayRemain,
                staged.PrimaryActionCompleted,
                staged.VerificationRun,
                staged.VerificationIncomplete,
                staged.VerificationSucceeded,
                logs,
                errors);
        }

        Report("Demo foundation: starting OVMS loopback runtime (run-llm). Use Ctrl+C in runtime console flow to stop it later.");
        var loopback = await _loopbackStarter.StartAsync(
            request.PreviewExecutablePath,
            BuildEnvironment(request.ImportDirectory),
            progress,
            cancellationToken);
        logs.Add(loopback.Message);

        if (!loopback.Started)
        {
            errors.Add(loopback.Message);
            return new SetupRunResult(request.Action, 3, false, false, true, true, false, true, logs, errors);
        }

        Report($"Demo foundation complete. OVMS loopback endpoint: {loopback.Endpoint}. Runtime PID: {loopback.ProcessId}.");
        return new SetupRunResult(request.Action, 0, false, false, true, true, false, true, logs, errors);
    }

    internal static DiscoverySummary ParseDiscovery(IReadOnlyList<string> stdOut)
    {
        var sanitizer = SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets();
        var skip = Math.Max(0, stdOut.Count - SetupConstants.MaxRetainedDiagnosticLines);
        var sanitized = stdOut.Skip(skip).Select(sanitizer.Sanitize).ToList();

        string? LastStartingWith(string prefix) =>
            sanitized.LastOrDefault(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        return new DiscoverySummary(LastStartingWith("Stock Hermes "), LastStartingWith("INSTALL "), LastStartingWith("INFERENCE "));
    }

    internal static string BuildStartMessage(SetupAction action, string previewExecutablePath) =>
        SetupDiagnosticSanitizer.SanitizeLine($"Starting {action} using {SetupDiagnosticSanitizer.DescribePath(previewExecutablePath)}");

    internal static bool ShouldShowDiscoverySummary(SetupRunResult result) =>
        result.Action == SetupAction.Plan &&
        result.ExitCode == 0 &&
        !result.WasCancelled &&
        !result.ProcessMayRemain;

    internal static string[] BuildArguments(SetupAction action) => action switch
    {
        SetupAction.DemoInstall => throw new InvalidOperationException("DemoInstall is an orchestrated workflow and does not map to a single preview command."),
        SetupAction.Discover => ["discover"],
        SetupAction.VerifyInputs => ["verify-inputs"],
        SetupAction.Plan => ["plan"],
        SetupAction.Install => ["install", "--developer-preview"],
        SetupAction.Repair => ["repair", "--developer-preview"],
        SetupAction.VerifyInstalled => ["verify-installed", "--developer-preview"],
        SetupAction.Rollback => ["rollback", "--developer-preview"],
        SetupAction.Uninstall => ["uninstall", "--developer-preview"],
        _ => throw new UnreachableException($"Unsupported action: {action}")
    };

    internal static IReadOnlyDictionary<string, string?> BuildEnvironment(string? importDirectory)
    {
        var privateTemp = EnsurePrivateTempDirectory();
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["HERMES_OVMS_DEMO"] = "1",
            ["HERMES_OVMS_IMPORT"] = null,
            ["TEMP"] = privateTemp,
            ["TMP"] = privateTemp
        };
        var validated = ValidateImportDirectory(importDirectory);
        if (validated is not null)
        {
            environment["HERMES_OVMS_IMPORT"] = validated;
        }

        return environment;
    }

    internal static string EnsurePrivateTempDirectory()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesOvms-Setup", "private-temp");
        Directory.CreateDirectory(root);
        var directory = new DirectoryInfo(root);
        if ((directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
            throw new InvalidOperationException("Private Setup temporary directory is unsafe.");

        var acl = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        acl.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Current Windows identity is unavailable.");
        acl.SetOwner(user);
        foreach (var sid in new[]{user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)})
        {
            acl.SetAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }
        directory.SetAccessControl(acl);
        return root;
    }

    internal static string? ValidateImportDirectory(string? importDirectory)
    {
        if (string.IsNullOrWhiteSpace(importDirectory))
        {
            return null;
        }

        var candidate = importDirectory.Trim();
        if (!Path.IsPathFullyQualified(candidate))
        {
            throw new InvalidOperationException("Import directory must be an absolute path when provided.");
        }

        var fullPath = Path.GetFullPath(candidate);
        if (fullPath.StartsWith("\\\\", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("UNC import paths are not allowed. Use an existing local fixed drive path.");
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException("Import directory must be rooted on a local fixed drive.");
        }

        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
        {
            throw new InvalidOperationException("Import directory must be on an existing local fixed drive.");
        }

        if (!Directory.Exists(fullPath))
        {
            throw new InvalidOperationException("Import directory must exist before running setup.");
        }

        EnsureNoReparsePointsInPath(fullPath);

        return fullPath;
    }

    internal static void EnsureNoReparsePointsInPath(string fullPath, Func<string, FileAttributes>? getAttributes = null)
    {
        getAttributes ??= File.GetAttributes;
        var root = Path.GetPathRoot(fullPath) ?? throw new InvalidOperationException("Import directory must be rooted on a local fixed drive.");
        var relative = fullPath[root.Length..];
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        var cursor = root;
        foreach (var segment in segments)
        {
            cursor = Path.Combine(cursor, segment);
            var attributes = getAttributes(cursor);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Import directory cannot include symlinks, junctions, or other reparse points.");
            }
        }
    }

    internal static void ValidatePreviewBundle(string previewExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(previewExecutablePath))
        {
            throw new InvalidOperationException("Bundled HermesOvms.Preview executable was not resolved.");
        }

        if (!Path.IsPathFullyQualified(previewExecutablePath))
        {
            throw new InvalidOperationException("Preview executable path must be absolute.");
        }

        if (!File.Exists(previewExecutablePath))
        {
            throw new FileNotFoundException("Preview executable was not found.", previewExecutablePath);
        }

        if (!previewExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Preview executable must be a .exe file.");
        }

        if (!string.Equals(Path.GetFileName(previewExecutablePath), SetupConstants.BundledPreviewExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Preview executable must be '{SetupConstants.BundledPreviewExecutableName}'.");
        }

        var executableDirectory = Path.GetDirectoryName(previewExecutablePath)
            ?? throw new InvalidOperationException("Preview executable directory could not be determined.");

        var missingAssets = SetupConstants.RequiredPreviewRelativePaths
            .Select(relativePath => Path.Combine(executableDirectory, relativePath))
            .Where(assetPath => !File.Exists(assetPath))
            .ToArray();

        if (missingAssets.Length != 0)
        {
            var sample = string.Join(", ", missingAssets.Take(3).Select(Path.GetFileName));
            throw new InvalidOperationException($"Bundled preview assets are incomplete ({missingAssets.Length} missing). Example missing files: {sample}.");
        }
    }

    private static void ValidateRequest(SetupRequest request)
    {
        _ = ValidateImportDirectory(request.ImportDirectory);
        ValidatePreviewBundle(request.PreviewExecutablePath);
    }
}
