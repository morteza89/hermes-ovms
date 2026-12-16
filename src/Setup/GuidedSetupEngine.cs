using System.Globalization;
using HermesOvms.Configuration;

namespace HermesOvms.Setup;

internal sealed record GuidedSetupServices(
    IPreviewProcessRunner Runner,
    IPinnedLockVerifier Lock,
    IHermesDetector Detector,
    IHermesAcquirer Acquirer,
    IIsolatedHomeInspector Home,
    IStockProfileMonitor Stock,
    IProcessObserver Observer,
    IUserConsent Consent,
    PreviewLayout Layout);

// Runs the demo setup as an ordered list of checks. Each step passes only on evidence; the first non-pass stops everything after it.
internal sealed class GuidedSetupEngine(GuidedSetupServices services)
{
    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan ObservedStartTolerance = TimeSpan.FromSeconds(5);
    private readonly SetupCoordinator coordinator = new(services.Runner);

    private sealed class Run(GuidedSetupOptions options, IProgress<string> log, CancellationToken cancellation)
    {
        internal GuidedSetupOptions Options { get; } = options;
        internal IProgress<string> Log { get; } = log;
        internal CancellationToken Cancellation { get; } = cancellation;
        internal string BundleDirectory => Path.GetDirectoryName(Options.PreviewExecutablePath)!;
        internal IntegrationProfile? Profile { get; set; }
        internal IReadOnlyList<StockProfileSnapshot>? StockBefore { get; set; }
        internal bool Unconfirmed { get; set; }
        internal bool? LaunchApproved { get; set; }
    }

    internal async Task<GuidedSetupReport> RunAsync(GuidedSetupOptions options, IProgress<StepResult> steps, IProgress<string> log, CancellationToken cancellationToken)
    {
        var run = new Run(options, log, cancellationToken);
        var results = new List<StepResult>();
        void Record(StepResult result) { results.Add(result); steps.Report(result); }

        try { run.StockBefore = services.Stock.Capture(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { log.Report("Stock profile baseline could not be captured."); }

        (SetupStep Step, Func<Task<StepResult>> Action)[] plan =
        [
            (SetupStep.PreviewBundle, () => Task.FromResult(CheckBundle(run))),
            (SetupStep.PinnedLock, () => Task.FromResult(CheckLock(run))),
            (SetupStep.Hermes, () => CheckHermesAsync(run)),
            (SetupStep.Hardware, () => CheckHardwareAsync(run)),
            (SetupStep.Staging, () => StageAsync(run)),
            (SetupStep.IsolatedHome, () => Task.FromResult(CheckIsolatedHome(run))),
            (SetupStep.LlmReadiness, () => CheckReadinessAsync(run, SetupStep.LlmReadiness)),
            (SetupStep.WhisperReadiness, () => CheckReadinessAsync(run, SetupStep.WhisperReadiness)),
        ];

        var stopped = false;
        foreach (var (step, action) in plan)
        {
            if (stopped) { Record(StepResult.Skipped(step, "Not run: an earlier step did not pass.")); continue; }
            steps.Report(new(step, StepStatus.Running, "Running...", []));
            StepResult result;
            try { run.Cancellation.ThrowIfCancellationRequested(); result = await action(); }
            catch (OperationCanceledException) { result = StepResult.Failed(step, "Cancelled."); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result = StepResult.Failed(step, SetupDiagnosticSanitizer.SanitizeLine($"{error.GetType().Name}: {error.Message}"));
            }
            Record(result);
            stopped = result.Status != StepStatus.Passed || run.Unconfirmed;
        }

        steps.Report(new(SetupStep.StockProfiles, StepStatus.Running, "Running...", []));
        Record(CheckStockProfiles(run));
        return new(results.OrderBy(result => result.Step).ToArray(), run.Unconfirmed, services.Layout.Home);
    }

    private static StepResult CheckBundle(Run run)
    {
        SetupCoordinator.ValidatePreviewBundle(run.Options.PreviewExecutablePath);
        _ = SetupCoordinator.ValidateImportDirectory(run.Options.ImportDirectory);
        return StepResult.Passed(SetupStep.PreviewBundle, "Bundled HermesOvms.Preview and its required assets are present.",
            "Layout check only; authenticity is verified by the next step and again by Preview on every command.");
    }

    private StepResult CheckLock(Run run)
    {
        var verified = services.Lock.Verify(run.BundleDirectory);
        if (!verified.Verified || verified.Integration is null) return StepResult.Failed(SetupStep.PinnedLock, verified.Summary, [.. verified.Evidence]);
        run.Profile = verified.Integration;
        return StepResult.Passed(SetupStep.PinnedLock, verified.Summary, [.. verified.Evidence]);
    }

    private async Task<StepResult> CheckHermesAsync(Run run)
    {
        var profile = run.Profile!;
        var detection = services.Detector.Detect(profile);
        if (detection.State == HermesState.NotInstalled)
        {
            run.Log.Report(detection.Summary + " Offering direct install of the pinned official Hermes package.");
            var acquired = await services.Acquirer.AcquireAsync(
                prompt => services.Consent.ConfirmAsync(ConsentKind.HermesAppInstaller, "Install Hermes Desktop", AppInstallerMessage(prompt), run.Cancellation),
                run.Log, run.Cancellation);
            if (acquired.Status == AcquireStatus.Declined) return StepResult.Declined(SetupStep.Hermes, "Hermes Desktop is required and the pinned package install was declined.");
            if (acquired.Status != AcquireStatus.HandedOff) return StepResult.Failed(SetupStep.Hermes, acquired.Detail);
            run.Log.Report(acquired.Detail);
            detection = services.Detector.Detect(profile);
        }
        return detection.State == HermesState.Found
            ? StepResult.Passed(SetupStep.Hermes, detection.Summary, [.. detection.Evidence])
            : StepResult.Failed(SetupStep.Hermes, detection.State == HermesState.NotInstalled ? "Hermes Desktop is still not installed for this user." : detection.Summary, [.. detection.Evidence]);
    }

    private async Task<StepResult> CheckHardwareAsync(Run run)
    {
        var result = await coordinator.RunAsync(new(run.Options.PreviewExecutablePath, run.Options.ImportDirectory, SetupAction.Plan), run.Log, run.Cancellation);
        if (result.ProcessMayRemain) run.Unconfirmed = true;
        var evidence = result.StdOut.Where(IsPlanEvidence).Take(12).ToArray();
        if (result.WasCancelled) return StepResult.Failed(SetupStep.Hardware, "Cancelled.", evidence);
        if (result.ExitCode == 0 && !result.ProcessMayRemain && SetupCoordinator.ParseDiscovery(result.StdOut).LooksInstallReady)
            return StepResult.Passed(SetupStep.Hardware, HardwareSummary(result.StdOut), evidence);
        return StepResult.Failed(SetupStep.Hardware, FailureSummary(result), evidence);
    }

    internal static string HardwareSummary(IReadOnlyList<string> lines) =>
        lines.Any(line => line.StartsWith("GPU policy: IntelGpuUnqualifiedPreview;", StringComparison.Ordinal))
            ? "Unqualified preview: Intel adapter and driver detected; exact GPU/driver allowlist not matched. Memory and disk floors passed; inference compatibility is untested."
            : "Configured GPU/driver policy and memory/disk floors passed. Inference compatibility is not established by preflight.";

    private async Task<StepResult> StageAsync(Run run)
    {
        var request = new SetupRequest(run.Options.PreviewExecutablePath, run.Options.ImportDirectory, SetupAction.VerifyInstalled);
        var kind = ConsentKind.StageInstall;
        if (File.Exists(services.Layout.Journal))
        {
            run.Log.Report("Existing preview state found; verifying it before changing anything.");
            var verify = await coordinator.RunAsync(request, run.Log, run.Cancellation);
            if (verify.ProcessMayRemain) { run.Unconfirmed = true; return StepResult.Failed(SetupStep.Staging, "Verification shutdown could not be confirmed."); }
            if (verify.WasCancelled) return StepResult.Failed(SetupStep.Staging, "Cancelled.");
            if (verify.ExitCode == 0 && verify.VerificationSucceeded)
                return StepResult.Passed(SetupStep.Staging, "Existing preview install re-verified: signed artifacts, deployment ledger and isolated profile match.", LastLine(verify.StdOut, "VERIFIED"));
            run.Log.Report("Existing preview state did not verify; repair needs your consent.");
            kind = ConsentKind.StageRepair;
        }

        var verb = kind == ConsentKind.StageRepair ? "Repair" : "Install";
        if (!await services.Consent.ConfirmAsync(kind, $"{verb} preview payload",
                $"{SetupConstants.InstallEndpointDisclosure}{Environment.NewLine}{Environment.NewLine}Hardware and resource preflight already passed. Proceed with {verb.ToLowerInvariant()}?", run.Cancellation))
            return StepResult.Declined(SetupStep.Staging, $"{verb} declined; nothing was changed.");

        var action = kind == ConsentKind.StageRepair ? SetupAction.Repair : SetupAction.Install;
        var staged = await coordinator.RunAsync(request with { Action = action }, run.Log, run.Cancellation);
        if (staged.ProcessMayRemain) run.Unconfirmed = true;
        if (staged.WasCancelled) return StepResult.Failed(SetupStep.Staging, "Cancelled; partial state may need Repair or Rollback.");
        if (staged.ExitCode == 0 && staged.VerificationSucceeded && !staged.ProcessMayRemain)
            return StepResult.Passed(SetupStep.Staging, $"{verb} completed and verify-installed passed.", LastLine(staged.StdOut, "INSTALLED"), LastLine(staged.StdOut, "VERIFIED"));
        return StepResult.Failed(SetupStep.Staging, staged.PrimaryActionCompleted ? "Install finished but verify-installed did not pass." : FailureSummary(staged));
    }

    private StepResult CheckIsolatedHome(Run run)
    {
        var home = services.Layout.Home;
        services.Stock.RequireIsolated(home);
        var report = services.Home.Inspect(run.Profile!, Path.Combine(run.BundleDirectory, "plugins", "intel-ovms-stt"), home);
        string[] evidence =
        [
            "HERMES_HOME=" + SetupDiagnosticSanitizer.DescribePath(home),
            $"Provider registered: {report.ProviderRegistered}; main route selected: {report.MainSelected}; STT selected: {report.SttSelected}.",
            .. report.Pending
        ];
        return report.Complete
            ? StepResult.Passed(SetupStep.IsolatedHome, "Isolated profile has the reviewed provider, LLM route and STT plugin; nothing further is pending.", evidence)
            : StepResult.Failed(SetupStep.IsolatedHome, report.Failure ?? "Isolated profile is incomplete.", evidence);
    }

    private async Task<StepResult> CheckReadinessAsync(Run run, SetupStep step)
    {
        var llm = step == SetupStep.LlmReadiness;
        if (run.LaunchApproved is null)
            run.LaunchApproved = await services.Consent.ConfirmAsync(ConsentKind.LaunchReadiness, "Start local services for readiness checks",
                "Setup will start the installed OVMS for the LLM and then for Whisper, one at a time, on loopback ports only. It waits for the PID-linked READY report, then stops each service." +
                $"{Environment.NewLine}No prompt or audio is sent. The stock chat endpoint is unauthenticated while a service runs.{Environment.NewLine}{Environment.NewLine}Proceed?", run.Cancellation);
        if (run.LaunchApproved != true) return StepResult.Declined(step, "Service launch was declined; readiness was not checked.");

        var profile = run.Profile!;
        var expectedService = llm ? "Llm" : "Whisper";
        var expectedAlias = llm ? profile.Llm.Alias : profile.Whisper.Alias;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation);
        linked.CancelAfter(ReadyTimeout);
        var gate = new object();
        ReadyEvidence? ready = null;
        ObservedProcess? observed = null;
        var watcher = new LineProgress(line =>
        {
            run.Log.Report(line);
            lock (gate)
            {
                if (ready is not null || ReadyLine.TryParse(line) is not { } parsed) return;
                ready = parsed;
                // Observe before the cancel below stops the service.
                observed = services.Observer.Observe(parsed.Pid);
            }
            linked.Cancel();
        });

        string[] args = BuildReadinessArguments(llm);
        var result = await services.Runner.RunAsync(run.Options.PreviewExecutablePath, args, SetupCoordinator.BuildEnvironment(run.Options.ImportDirectory), watcher, linked.Token);
        if (result.ProcessMayRemain) run.Unconfirmed = true;

        ReadyEvidence? seen;
        ObservedProcess? process;
        lock (gate) { seen = ready; process = observed; }
        if (seen is null)
        {
            if (run.Cancellation.IsCancellationRequested) return StepResult.Failed(step, "Cancelled.");
            return StepResult.Failed(step, result.WasCancelled ? $"No READY report within {ReadyTimeout.TotalMinutes:0} minutes; the service was stopped." : FailureSummary(result));
        }

        var problems = new List<string>();
        if (seen.Service != expectedService) problems.Add($"READY named service {seen.Service}, expected {expectedService}.");
        if (seen.ModelAlias != expectedAlias) problems.Add("READY named an unexpected model alias.");
        if (!IsEphemeralReadinessEndpoint(seen.BaseUrl)) problems.Add("READY endpoint is not loopback HTTP on an unprivileged port.");
        if (process is null) problems.Add($"PID {seen.Pid} was not running when READY was reported.");
        else
        {
            if (!SamePath(process.Image, services.Layout.OvmsExecutable)) problems.Add("The PID is not the installed ovms.exe.");
            if ((process.StartedUtc - seen.StartedUtc).Duration() > ObservedStartTolerance) problems.Add("The PID start time does not match the READY report.");
        }
        if (problems.Count > 0) return StepResult.Failed(step, problems[0], [.. problems]);
        if (result.ProcessMayRemain) return StepResult.Failed(step, "Service was ready, but Setup could not confirm it stopped afterwards.");

        return StepResult.Passed(step, $"OVMS {seen.Service} ready on {seen.BaseUrl.Host}:{seen.BaseUrl.Port} after {seen.Milliseconds.ToString("N0", CultureInfo.InvariantCulture)} ms; PID {seen.Pid} confirmed as the installed ovms.exe, then stopped.",
            $"Model alias {seen.ModelAlias}", "Readiness only: no prompt or audio was sent.");
    }

    internal static string[] BuildReadinessArguments(bool llm) =>
        [llm ? "run-llm" : "run-whisper", "--developer-preview", "--approve-launch", "--ephemeral-ports"];

    internal static bool IsEphemeralReadinessEndpoint(Uri endpoint) =>
        endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback && endpoint.Port is >= 1024 and <= 65535;

    private StepResult CheckStockProfiles(Run run)
    {
        if (run.StockBefore is null) return StepResult.Failed(SetupStep.StockProfiles, "No baseline was captured, so preservation cannot be claimed.");
        IReadOnlyList<StockProfileDrift> drift;
        try { drift = services.Stock.Compare(run.StockBefore); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return StepResult.Failed(SetupStep.StockProfiles, "Stock profiles could not be re-read, so preservation cannot be claimed.");
        }
        var changes = drift.SelectMany(item => item.Added.Select(path => "added: " + path).Concat(item.Removed.Select(path => "removed: " + path)).Concat(item.Changed.Select(path => "changed: " + path))).ToArray();
        if (changes.Length > 0) return StepResult.Failed(SetupStep.StockProfiles, "A stock Hermes profile differs from before setup (another program may also have edited it).", changes);
        var tracked = run.StockBefore.Sum(snapshot => snapshot.Entries.Count);
        return StepResult.Passed(SetupStep.StockProfiles, run.StockBefore.Count == 0
            ? "No stock Hermes home exists; nothing to preserve."
            : $"{run.StockBefore.Count} stock Hermes home(s) unchanged ({tracked} tracked config, secret and plugin entries compared by digest).");
    }

    private static string AppInstallerMessage(AcquirePrompt prompt) =>
        $"Hermes Desktop was not found for this user. Install the pinned official Hermes package directly for this user now?{Environment.NewLine}{Environment.NewLine}" +
        $"Package: {prompt.Package} {prompt.Version}{Environment.NewLine}Publisher: {prompt.Publisher}{Environment.NewLine}Source: {prompt.SourceHost}{Environment.NewLine}" +
        $"Download: about {prompt.BundleBytes / 1_000_000_000d:0.0} GB via staged private temp; the package checks for updates every {prompt.UpdateCheckHours} h{Environment.NewLine}" +
        $"Pin provenance: {prompt.Provenance} - reviewed development evidence, not a release authority.{Environment.NewLine}{Environment.NewLine}" +
        "Setup verifies pinned SHA-256 and signature identity, then waits for per-user registration before continuing.";

    private static bool IsPlanEvidence(string line) =>
        line.StartsWith("Adapter ", StringComparison.Ordinal) || line.StartsWith("GPU policy:", StringComparison.Ordinal) || line.StartsWith("Destination:", StringComparison.Ordinal) ||
        line.StartsWith("Available RAM:", StringComparison.Ordinal) || line.StartsWith("Stock Hermes ", StringComparison.Ordinal) || line.StartsWith("INSTALL ", StringComparison.Ordinal) ||
        line.StartsWith("INFERENCE ", StringComparison.Ordinal);

    private static string FailureSummary(SetupRunResult result) =>
        result.StdErr.FirstOrDefault(line => line.StartsWith("Preview failed:", StringComparison.Ordinal)) ??
        result.StdOut.LastOrDefault(line => line.StartsWith("INSTALL BLOCKED", StringComparison.Ordinal)) ??
        $"Preview exited with code {result.ExitCode}.";

    private static string FailureSummary(PreviewProcessResult result) =>
        result.StdErr.FirstOrDefault(line => line.StartsWith("Preview failed:", StringComparison.Ordinal)) ?? $"Preview exited with code {result.ExitCode} before reporting READY.";

    private static string LastLine(IReadOnlyList<string> lines, string prefix) =>
        lines.LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal)) ?? prefix + ": no report line retained.";

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private sealed class LineProgress(Action<string> onLine) : IProgress<string>
    {
        public void Report(string value) => onLine(value);
    }
}
