using HermesOvms.Setup;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace HermesOvms.Setup.Tests;

public sealed class SetupCoordinatorTests
{
    [Fact]
    public void HardwareSummary_DistinguishesUnqualifiedInventoryFromPolicyMatch()
    {
        var relaxed=GuidedSetupEngine.HardwareSummary(["GPU policy: IntelGpuUnqualifiedPreview; OVMS fixture"]);
        Assert.Contains("allowlist not matched", relaxed);
        Assert.Contains("untested", relaxed);
        Assert.DoesNotContain("signed floors", relaxed);
        Assert.Contains("Configured GPU/driver policy", GuidedSetupEngine.HardwareSummary(["GPU policy: MatchesConfiguredPolicy; OVMS fixture"]));
    }
    [Theory]
    [InlineData(true, "run-llm")]
    [InlineData(false, "run-whisper")]
    public void ReadinessChecksUseTemporaryPorts(bool llm, string command)
    {
        Assert.Equal([command, "--developer-preview", "--approve-launch", "--ephemeral-ports"], GuidedSetupEngine.BuildReadinessArguments(llm));
        Assert.True(GuidedSetupEngine.IsEphemeralReadinessEndpoint(new Uri("http://127.0.0.1:49152/v1")));
        Assert.False(GuidedSetupEngine.IsEphemeralReadinessEndpoint(new Uri("http://example.com:49152/v1")));
        Assert.False(GuidedSetupEngine.IsEphemeralReadinessEndpoint(new Uri("https://127.0.0.1:49152/v1")));
    }
    [Theory]
    [InlineData((int)SetupStep.LlmReadiness, (int)StepStatus.Failed)]
    [InlineData((int)SetupStep.LlmReadiness, (int)StepStatus.Skipped)]
    [InlineData((int)SetupStep.WhisperReadiness, (int)StepStatus.Failed)]
    [InlineData((int)SetupStep.WhisperReadiness, (int)StepStatus.Skipped)]
    public void CanOfferWhisper_ReadinessIncomplete_AllowsOperationsWithoutClaimingSuccess(int stepValue, int statusValue)
    {
        var step = (SetupStep)stepValue;
        var status = (StepStatus)statusValue;
        var steps = Enum.GetValues<SetupStep>().Select(value => StepResult.Passed(value, "passed")).ToArray();
        steps[(int)step] = new StepResult(step, status, "not ready", []);
        var report = new GuidedSetupReport(steps, false, "home");

        Assert.True(GuidedSetupForm.CanOfferWhisper(report));
        Assert.False(report.Succeeded);
        Assert.StartsWith("Setup incomplete", report.Headline);
    }

    [Theory]
    [InlineData((int)SetupStep.PreviewBundle)]
    [InlineData((int)SetupStep.PinnedLock)]
    [InlineData((int)SetupStep.Hermes)]
    [InlineData((int)SetupStep.Hardware)]
    [InlineData((int)SetupStep.Staging)]
    [InlineData((int)SetupStep.IsolatedHome)]
    [InlineData((int)SetupStep.StockProfiles)]
    public void CanOfferWhisper_RequiredStepFailedOrMissing_DeniesOperations(int stepValue)
    {
        var step = (SetupStep)stepValue;
        var steps = Enum.GetValues<SetupStep>().Select(value => StepResult.Passed(value, "passed")).ToArray();
        steps[(int)step] = StepResult.Failed(step, "failed or stock drift");

        Assert.False(GuidedSetupForm.CanOfferWhisper(new GuidedSetupReport(steps, false, "home")));
        Assert.False(GuidedSetupForm.CanOfferWhisper(new GuidedSetupReport(steps.Where(result => result.Step != step).ToArray(), false, "home")));
    }

    [Fact]
    public void CanOfferWhisper_UnconfirmedShutdown_DeniesOperations()
    {
        var steps = Enum.GetValues<SetupStep>().Select(value => StepResult.Passed(value, "passed")).ToArray();

        Assert.True(GuidedSetupForm.CanOfferWhisper(new GuidedSetupReport(steps, false, "home")));
        Assert.False(GuidedSetupForm.CanOfferWhisper(new GuidedSetupReport(steps, true, "home")));
    }

    [Fact]
    public void BuildWhisperProvisionArguments_UsesDeveloperPreviewContract()
    {
        Assert.Equal(["provision-whisper", "--developer-preview"], GuidedSetupForm.BuildWhisperProvisionArguments());
    }

    [Theory]
    [InlineData(GuidedSetupForm.TurboAlias)]
    [InlineData(GuidedSetupForm.Int4Alias)]
    public void BuildLaunchArguments_UsesWhisperAliasAndLocalProvider(string alias)
    {
        Assert.Equal(["chat-whisper", "--developer-preview", "--approve-launch", alias, "--provider", "intel-ovms-local"], GuidedSetupForm.BuildLaunchArguments(alias));
    }

    [Fact]
    public void BuildLaunchArguments_RejectsUnknownAlias()
    {
        Assert.Throws<ArgumentException>(() => GuidedSetupForm.BuildLaunchArguments("unknown"));
    }

    [Theory]
    [InlineData("{\"model_config_list\":[{\"config\":{\"name\":\"whisper-large-v3-int4-ov\"}}]}", true)]
    [InlineData("{\"mediapipe_config_list\":[{\"name\":\"whisper-large-v3-int4-ov\"}]}", true)]
    [InlineData("{\"model_config_list\":[{\"config\":{\"name\":\"another-model\"}}]}", false)]
    [InlineData("{invalid", false)]
    public void AvailableWhisperModels_RequiresExternalCatalogEntry(string json, bool hasInt4)
    {
        using var sandbox = new TestDirectory();
        Assert.Equal([GuidedSetupForm.TurboAlias], GuidedSetupForm.AvailableWhisperModels(sandbox.Path));
        var directory = System.IO.Path.Combine(sandbox.Path, "ovms-models");
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, "whisper.json"), json);
        var models = GuidedSetupForm.AvailableWhisperModels(sandbox.Path);
        Assert.Equal(hasInt4 ? new[] { GuidedSetupForm.TurboAlias, GuidedSetupForm.Int4Alias } : new[] { GuidedSetupForm.TurboAlias }, models);
    }

    [Theory]
    [InlineData(SetupAction.Install, "install", "--developer-preview")]
    [InlineData(SetupAction.Repair, "repair", "--developer-preview")]
    [InlineData(SetupAction.VerifyInstalled, "verify-installed", "--developer-preview")]
    [InlineData(SetupAction.Plan, "plan")]
    public void BuildArguments_UsesExpectedPreviewContract(SetupAction action, params string[] expected)
    {
        var actual = SetupCoordinator.BuildArguments(action);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildArguments_DemoInstall_ThrowsBecauseWorkflowIsComposite()
    {
        Assert.Throws<InvalidOperationException>(() => SetupCoordinator.BuildArguments(SetupAction.DemoInstall));
    }

    [Fact]
    public async Task RunAsync_DemoInstall_ProvisionFailure_StopsBeforePreviewInstall()
    {
        using var sandbox = new TestDirectory();
        var previewExe = CreateValidPreviewBundle(sandbox);
        var runner = new ScriptedRunner((_, _, _, _, _) => throw new InvalidOperationException("Runner should not be called."));
        var provisioner = new FixedProvisioner(new HermesProvisioningResult(false, false, "blocked"));
        var loopback = new FixedLoopbackStarter(new LoopbackStartResult(true, 1, "http://127.0.0.1:31337", "ready"));
        var coordinator = new SetupCoordinator(runner, provisioner, loopback);

        var result = await coordinator.RunAsync(new SetupRequest(previewExe, null, SetupAction.DemoInstall), new Progress<string>(), CancellationToken.None);
        Assert.Equal(2, result.ExitCode);
        Assert.False(result.PrimaryActionCompleted);
        Assert.Contains("blocked", string.Join('\n', result.StdErr), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_DemoInstall_Success_StagesThenStartsLoopback()
    {
        using var sandbox = new TestDirectory();
        var previewExe = CreateValidPreviewBundle(sandbox);
        var calls = new List<IReadOnlyList<string>>();
        var runner = new ScriptedRunner(
            (_, args, _, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(new PreviewProcessResult(0, false, false, ["INSTALL DONE"], []));
            },
            (_, args, _, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(new PreviewProcessResult(0, false, false, ["VERIFY DONE"], []));
            });
        var provisioner = new FixedProvisioner(new HermesProvisioningResult(true, true, "reused"));
        var loopback = new FixedLoopbackStarter(new LoopbackStartResult(true, 42, "http://127.0.0.1:11434", "ready"));
        var coordinator = new SetupCoordinator(runner, provisioner, loopback);

        var result = await coordinator.RunAsync(new SetupRequest(previewExe, null, SetupAction.DemoInstall), new Progress<string>(), CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.PrimaryActionCompleted);
        Assert.True(result.VerificationSucceeded);
        Assert.Equal(2, calls.Count);
        Assert.Equal(["install", "--developer-preview"], calls[0]);
        Assert.Equal(["verify-installed", "--developer-preview"], calls[1]);
        Assert.Contains("OVMS loopback endpoint", string.Join('\n', result.StdOut), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildEnvironment_UsesAbsoluteImportOnly()
    {
        using var sandbox = new TestDirectory();
        var env = SetupCoordinator.BuildEnvironment(sandbox.Path);
        Assert.Equal(System.IO.Path.GetFullPath(sandbox.Path), env["HERMES_OVMS_IMPORT"]);
    }

    [Fact]
    public void BuildEnvironment_BlankImport_ClearsInheritedImportVariable()
    {
        var env = SetupCoordinator.BuildEnvironment("  ");
        Assert.True(env.ContainsKey("HERMES_OVMS_IMPORT"));
        Assert.Null(env["HERMES_OVMS_IMPORT"]);
    }

    [Fact]
    public void BuildEnvironment_RejectsRelativeImport()
    {
        Assert.Throws<InvalidOperationException>(() => SetupCoordinator.BuildEnvironment("relative\\path"));
    }

    [Fact]
    public void BuildEnvironment_RejectsUncImportPath()
    {
        Assert.Throws<InvalidOperationException>(() => SetupCoordinator.BuildEnvironment(@"\\server\share\imports"));
    }

    [Fact]
    public void BuildEnvironment_RejectsNonExistingDirectory()
    {
        using var sandbox = new TestDirectory();
        var missing = System.IO.Path.Combine(sandbox.Path, "missing");
        Assert.Throws<InvalidOperationException>(() => SetupCoordinator.BuildEnvironment(missing));
    }

    [Fact]
    public void EnsureNoReparsePointsInPath_RejectsReparsePointSegments()
    {
        var root = System.IO.Path.GetPathRoot(System.IO.Path.GetTempPath())!;
        var candidate = System.IO.Path.Combine(root, "hermes", "imports");
        var reparsePath = System.IO.Path.Combine(root, "hermes");

        var error = Assert.Throws<InvalidOperationException>(() =>
            SetupCoordinator.EnsureNoReparsePointsInPath(
                candidate,
                path => string.Equals(path, reparsePath, StringComparison.OrdinalIgnoreCase)
                    ? FileAttributes.Directory | FileAttributes.ReparsePoint
                    : FileAttributes.Directory));

        Assert.Contains("reparse", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDiscovery_ExtractsKeyLines()
    {
        var lines = new[]
        {
            "other line",
            "Stock Hermes 1.0: detected",
            "INSTALL READY (preflight; installer rechecks)",
            "INFERENCE READINESS: memory sufficient now"
        };

        var summary = SetupCoordinator.ParseDiscovery(lines);
        Assert.Equal("Stock Hermes 1.0: detected", summary.StockHermesLine);
        Assert.True(summary.LooksInstallReady);
        Assert.StartsWith("INFERENCE READINESS:", summary.InferenceReadinessLine);
    }

    [Fact]
    public void ParseDiscovery_SanitizesSensitiveOutput()
    {
        var summary = SetupCoordinator.ParseDiscovery(
        [
            "INSTALL READY api_key=abc token=xyz",
            "INFERENCE READINESS: Authorization: Bearer abc123"
        ]);

        Assert.Contains("api_key=[REDACTED]", summary.InstallReadinessLine, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("token=[REDACTED]", summary.InstallReadinessLine, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Bearer [REDACTED]", summary.InferenceReadinessLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldShowDiscoverySummary_RequiresSuccessfulPlan()
    {
        var successfulPlan = new SetupRunResult(SetupAction.Plan, 0, false, false, false, false, false, false, Array.Empty<string>(), Array.Empty<string>());
        var failedPlan = successfulPlan with { ExitCode = 2 };
        var installAction = successfulPlan with { Action = SetupAction.Install };

        Assert.True(SetupCoordinator.ShouldShowDiscoverySummary(successfulPlan));
        Assert.False(SetupCoordinator.ShouldShowDiscoverySummary(failedPlan));
        Assert.False(SetupCoordinator.ShouldShowDiscoverySummary(installAction));
    }

    [Fact]
    public async Task RunAsync_InstallCancellationBeforeVerifyStart_ReturnsStructuredPrimaryCompletedResult()
    {
        using var sandbox = new TestDirectory();
        var previewExe = CreateValidPreviewBundle(sandbox);
        using var cancellation = new CancellationTokenSource();

        var runner = new ScriptedRunner(
            (_, _, _, _, _) => Task.FromResult(new PreviewProcessResult(0, false, false, ["INSTALL DONE"], [])),
            (_, _, _, _, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new PreviewProcessResult(0, false, false, ["VERIFY SHOULD NOT COMPLETE"], []));
            });

        var coordinator = new SetupCoordinator(runner);
        var request = new SetupRequest(previewExe, null, SetupAction.Install);

        var result = await coordinator.RunAsync(request, new Progress<string>(), cancellation.Token);

        Assert.True(result.WasCancelled);
        Assert.True(result.PrimaryActionCompleted);
        Assert.True(result.VerificationRun);
        Assert.True(result.VerificationIncomplete);
        Assert.False(result.VerificationSucceeded);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("INSTALL DONE", result.StdOut);
    }

    [Fact]
    public async Task RunAsync_InstallVerifyFailure_ReportsPrimaryCompleted()
    {
        using var sandbox = new TestDirectory();
        var previewExe = CreateValidPreviewBundle(sandbox);
        var runner = new ScriptedRunner(
            (_, _, _, _, _) => Task.FromResult(new PreviewProcessResult(0, false, false, ["INSTALL DONE"], [])),
            (_, _, _, _, _) => Task.FromResult(new PreviewProcessResult(13, false, false, ["VERIFY FAILED"], ["verify stderr"])));

        var coordinator = new SetupCoordinator(runner);
        var request = new SetupRequest(previewExe, null, SetupAction.Install);
        var result = await coordinator.RunAsync(request, new Progress<string>(), CancellationToken.None);

        Assert.False(result.WasCancelled);
        Assert.True(result.PrimaryActionCompleted);
        Assert.True(result.VerificationRun);
        Assert.False(result.VerificationIncomplete);
        Assert.False(result.VerificationSucceeded);
        Assert.Equal(13, result.ExitCode);
        Assert.Contains("INSTALL DONE", result.StdOut);
        Assert.Contains("VERIFY FAILED", result.StdOut);
    }

    [Fact]
    public void ValidatePreviewBundle_RejectsUnexpectedExecutableName()
    {
        using var sandbox = new TestDirectory();
        var executable = sandbox.CreateFile("not-preview.exe", "stub");
        var error = Assert.Throws<InvalidOperationException>(() => SetupCoordinator.ValidatePreviewBundle(executable));
        Assert.Contains("HermesOvms.Preview.exe", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidatePreviewBundle_RejectsMissingPinnedAssets()
    {
        using var sandbox = new TestDirectory();
        var executable = sandbox.CreateFile(SetupConstants.BundledPreviewExecutableName, "stub");
        var error = Assert.Throws<InvalidOperationException>(() => SetupCoordinator.ValidatePreviewBundle(executable));
        Assert.Contains("assets are incomplete", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidatePreviewBundle_AcceptsExpectedExecutableWithRequiredAssets()
    {
        using var sandbox = new TestDirectory();
        var executable = sandbox.CreateFile(SetupConstants.BundledPreviewExecutableName, "stub");
        foreach (var relativePath in SetupConstants.RequiredPreviewRelativePaths)
        {
            sandbox.CreateFile(relativePath, "asset");
        }

        SetupCoordinator.ValidatePreviewBundle(executable);
    }

    [Fact]
    public void BundledPreviewLocator_PrefersPreviewBundleFolder()
    {
        using var sandbox = new TestDirectory();
        var previewExe = sandbox.CreateFile(Path.Combine("preview-bundle", SetupConstants.BundledPreviewExecutableName), "stub");

        var resolved = BundledPreviewLocator.TryResolve(sandbox.Path);
        Assert.Equal(previewExe, resolved);
    }

    [Fact]
    public void BundledPreviewLocator_DoesNotFallbackOutsidePreviewBundle()
    {
        using var sandbox = new TestDirectory();
        sandbox.CreateFile(Path.Combine("..", "Preview", "bin", "Debug", "net10.0-windows", "win-x64", "publish", SetupConstants.BundledPreviewExecutableName), "stub");

        var resolved = BundledPreviewLocator.TryResolve(sandbox.Path);
        Assert.Null(resolved);
    }

    [Fact]
    public void PreviewProcessRunner_BuildSafeExecutionMessage_RedactsArguments()
    {
        var message = PreviewProcessRunner.BuildSafeExecutionMessage(@"C:\bundle\HermesOvms.Preview.exe", ["install", "--developer-preview", "--token=abc"]);
        Assert.Contains("HermesOvms.Preview.exe", message, StringComparison.Ordinal);
        Assert.Contains("action 'install'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("--token=abc", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("token=abc", "token=[REDACTED]")]
    [InlineData("password: abc", "password: [REDACTED]")]
    [InlineData("api_key=abc token=xyz", "api_key=[REDACTED] token=[REDACTED]")]
    [InlineData("Authorization: Bearer abc123", "Authorization: Bearer [REDACTED]")]
    [InlineData("all good", "all good")]
    public void SetupDiagnosticSanitizer_RedactsSensitiveMarkers(string input, string expected)
    {
        var sanitized = SetupDiagnosticSanitizer.SanitizeLine(input);
        Assert.Equal(expected, sanitized);
    }

    [Fact]
    public async Task PreviewProcessRunner_BoundedReader_SanitizesBeforeProgressAndRetention()
    {
        var output = new SanitizedLineBuffer(new SetupDiagnosticSanitizer(["environment-secret"]));
        var error = new SanitizedLineBuffer(new SetupDiagnosticSanitizer());
        var progress = new RecordingProgress();
        using var stdout = new StringReader("Authorization:\r\nnext-line-secret\r-----BEGIN PRIVATE KEY-----\nkey-body\n-----END PRIVATE KEY-----\nenvironment-secret\nC:\\Users\\private-user\\cache\nfinal");
        using var stderr = new StringReader("INSTALL READY\n");

        await PreviewProcessRunner.ReadBoundedLinesAsync(stdout, output, progress, "OUT", CancellationToken.None);
        await PreviewProcessRunner.ReadBoundedLinesAsync(stderr, error, progress, "ERR", CancellationToken.None);

        Assert.Equal(8, output.ToArray().Count);
        Assert.Equal("final", output.ToArray()[^1]);
        Assert.Equal("INSTALL READY", Assert.Single(error.ToArray()));
        var all = string.Join('\n', progress.Lines.Concat(output.ToArray()));
        Assert.DoesNotContain("next-line-secret", all);
        Assert.DoesNotContain("key-body", all);
        Assert.DoesNotContain("environment-secret", all);
        Assert.DoesNotContain("private-user", all);
        Assert.Contains("[REDACTED PRIVATE KEY]", all);
    }

    [Fact]
    public async Task PreviewProcessRunner_BoundedReader_RetainsOnlyNewestLines()
    {
        var output = new SanitizedLineBuffer(new SetupDiagnosticSanitizer(), maxLines: 2);
        using var reader = new StringReader("first\nsecond\nthird\n");
        await PreviewProcessRunner.ReadBoundedLinesAsync(reader, output, new RecordingProgress(), "OUT", CancellationToken.None);

        Assert.Equal(1, output.DroppedLineCount);
        Assert.Equal(new[] { "second", "third" }, output.ToArray().Skip(1));
    }

    [Fact]
    public async Task PreviewProcessRunner_BoundedReader_WithholdsOversizedStreamAndDrainsToEof()
    {
        var output = new SanitizedLineBuffer(new SetupDiagnosticSanitizer());
        var progress = new RecordingProgress();
        using var reader = new StringReader(new string('x', SetupDiagnosticSanitizer.MaxInputLineLength + 1) + "\nsecret-tail\n");
        await PreviewProcessRunner.ReadBoundedLinesAsync(reader, output, progress, "OUT", CancellationToken.None);

        Assert.Contains("stream withheld", Assert.Single(output.ToArray()));
        Assert.DoesNotContain("secret-tail", Assert.Single(progress.Lines));
        Assert.Equal(-1, reader.Peek());
    }

    [Fact]
    public async Task PreviewProcessRunner_BoundedReader_HonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var reader = new StringReader("not reported");
        var output = new SanitizedLineBuffer(new SetupDiagnosticSanitizer());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreviewProcessRunner.ReadBoundedLinesAsync(
            reader, output, new RecordingProgress(), "OUT", cancellation.Token));
        Assert.Empty(output.ToArray());
    }

    private sealed class RecordingProgress : IProgress<string>
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public void Report(string value) => Lines.Enqueue(value);
    }

    [Fact]
    public async Task PreviewProcessRunner_ActualStreams_MaskEnvironmentSecretsIndependently()
    {
        using var fixture = new ProcessFixtureScript();
        var progress = new RecordingProgress();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runner = new PreviewProcessRunner();
        var result = await runner.RunAsync(
            fixture.Shell,
            ["-NoProfile", "-Command", "[Console]::Out.WriteLine('-----BEGIN PRIVATE KEY-----'); [Console]::Out.WriteLine('private-body'); [Console]::Error.WriteLine('INSTALL READY'); [Console]::Error.WriteLine($env:HERMES_SETUP_TEST_API_KEY); [Console]::Out.WriteLine('-----END PRIVATE KEY-----'); [Console]::Out.WriteLine($env:HERMES_SETUP_TEST_API_KEY)"],
            new Dictionary<string, string?> { ["HERMES_SETUP_TEST_API_KEY"] = "test-environment-secret" },
            progress,
            cancellation.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.ProcessMayRemain);
        Assert.Contains("INSTALL READY", result.StdErr);
        Assert.Contains("[REDACTED]", result.StdOut);
        Assert.Contains("[REDACTED]", result.StdErr);
        var all = string.Join('\n', progress.Lines.Concat(result.StdOut).Concat(result.StdErr));
        Assert.DoesNotContain("test-environment-secret", all);
        Assert.DoesNotContain("private-body", all);
    }

    [Fact]
    public async Task PreviewProcessRunner_Cancellation_ReturnsCancelledOrFailClosed()
    {
        var commandProcessor = Environment.GetEnvironmentVariable("ComSpec");
        Assert.False(string.IsNullOrWhiteSpace(commandProcessor));

        var progress = new List<string>();
        var runner = new PreviewProcessRunner();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        var result = await runner.RunAsync(
            commandProcessor!,
            ["/c", "ping", "-n", "30", "127.0.0.1"],
            new Dictionary<string, string?>(),
            new Progress<string>(line => progress.Add(line)),
            cts.Token);

        Assert.True(result.WasCancelled || result.ProcessMayRemain);
    }

    [Fact]
    public async Task PreviewProcessRunner_Cancellation_GrandchildStdoutHold_DoesNotHangAndCleansUp()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        using var fixture = new ProcessFixtureScript();
        var runner = new PreviewProcessRunner();
        var progress = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunAsync(
            fixture.Shell,
            fixture.BuildArguments(holdRoot: true),
            new Dictionary<string, string?>(),
            new Progress<string>(line => progress.Add(line)),
            cts.Token);

        stopwatch.Stop();

        Assert.True(result.WasCancelled);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Cancellation path took too long: {stopwatch.Elapsed}.");

        var childPid = ExtractChildPid(result.StdOut.Concat(result.StdErr));
        Assert.NotNull(childPid);
        Assert.True(WaitForProcessExitById(childPid!.Value, TimeSpan.FromSeconds(8)), $"Spawned child process {childPid.Value} still running after cancellation cleanup.");
    }

    [Fact]
    public async Task PreviewProcessRunner_RootExitWithGrandchildStdoutHold_DoesNotHangAndCleansUp()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        using var fixture = new ProcessFixtureScript();
        var runner = new PreviewProcessRunner();
        var progress = new List<string>();
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunAsync(
            fixture.Shell,
            fixture.BuildArguments(holdRoot: false),
            new Dictionary<string, string?>(),
            new Progress<string>(line => progress.Add(line)),
            CancellationToken.None);

        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Root-exit path took too long: {stopwatch.Elapsed}.");
        Assert.Equal(-1, result.ExitCode);
        Assert.True(result.ProcessMayRemain);

        var childPid = ExtractChildPid(result.StdOut.Concat(result.StdErr));
        Assert.NotNull(childPid);
        Assert.True(WaitForProcessExitById(childPid!.Value, TimeSpan.FromSeconds(8)), $"Spawned child process {childPid.Value} still running after recovery cleanup.");
    }

    private static string CreateValidPreviewBundle(TestDirectory sandbox)
    {
        var executable = sandbox.CreateFile(SetupConstants.BundledPreviewExecutableName, "stub");
        foreach (var relativePath in SetupConstants.RequiredPreviewRelativePaths)
        {
            sandbox.CreateFile(relativePath, "asset");
        }

        return executable;
    }

    private sealed class ScriptedRunner : IPreviewProcessRunner
    {
        private readonly Queue<Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string?>, IProgress<string>, CancellationToken, Task<PreviewProcessResult>>> _steps;

        internal ScriptedRunner(params Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string?>, IProgress<string>, CancellationToken, Task<PreviewProcessResult>>[] steps)
        {
            _steps = new Queue<Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string?>, IProgress<string>, CancellationToken, Task<PreviewProcessResult>>>(steps);
        }

        public Task<PreviewProcessResult> RunAsync(string executablePath, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environmentVariables, IProgress<string> progress, CancellationToken cancellationToken)
        {
            if (_steps.Count == 0)
            {
                throw new InvalidOperationException("No scripted runner step remained.");
            }

            return _steps.Dequeue().Invoke(executablePath, arguments, environmentVariables, progress, cancellationToken);
        }
    }

    private sealed class FixedProvisioner(HermesProvisioningResult result) : IHermesDesktopProvisioner
    {
        public Task<HermesProvisioningResult> EnsureInstalledAsync(IProgress<string> progress, CancellationToken cancellationToken)
            => Task.FromResult(result);
    }

    private sealed class FixedLoopbackStarter(LoopbackStartResult result) : ILoopbackRuntimeStarter
    {
        public Task<LoopbackStartResult> StartAsync(string previewExecutablePath, IReadOnlyDictionary<string, string?> environmentVariables, IProgress<string> progress, CancellationToken cancellationToken)
            => Task.FromResult(result);
    }

    [Fact]
    public async Task PreviewProcessRunner_ContainmentAssignmentFailure_TerminatesChildAndFailsClosed()
    {
        var commandProcessor = Environment.GetEnvironmentVariable("ComSpec");
        Assert.False(string.IsNullOrWhiteSpace(commandProcessor));

        var progress = new List<string>();
        var runner = new PreviewProcessRunner(new ThrowingContainment());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunAsync(
                commandProcessor!,
                ["/c", "ping", "-n", "30", "127.0.0.1"],
                new Dictionary<string, string?>(),
                new Progress<string>(line => progress.Add(line)),
                CancellationToken.None));

        Assert.Contains("containment", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(progress, line => line.Contains("Terminating preview process because containment setup failed", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class ThrowingContainment : IProcessContainment
    {
        public IProcessContainmentLease AttachToProcess(Process process, IProgress<string> progress) => throw new InvalidOperationException("simulated assignment failure");
    }

    private static int? ExtractChildPid(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (!line.StartsWith("CHILD_PID=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (int.TryParse(line.AsSpan("CHILD_PID=".Length), out var pid) && pid > 0)
            {
                return pid;
            }
        }

        return null;
    }

    private static bool WaitForProcessExitById(int processId, TimeSpan timeout)
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < timeout)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }

            Thread.Sleep(100);
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private sealed class ProcessFixtureScript : IDisposable
    {
        internal string Shell { get; }
        private readonly string _scriptPath;
        private readonly string _directory;

        internal ProcessFixtureScript()
        {
            Shell = ResolvePowerShellExecutable();
            _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hermes-setup-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _scriptPath = System.IO.Path.Combine(_directory, "spawn-grandchild.ps1");
            File.WriteAllText(_scriptPath, BuildScriptContents());
        }

        internal string[] BuildArguments(bool holdRoot)
        {
            var mode = holdRoot ? "HoldRoot" : "ExitFast";
            return ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", _scriptPath, "-Mode", mode];
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for temp test artifacts.
            }
        }

        private static string ResolvePowerShellExecutable()
        {
            var commandProcessor = Environment.GetEnvironmentVariable("ComSpec");
            if (!string.IsNullOrWhiteSpace(commandProcessor))
            {
                var systemRoot = System.IO.Path.GetDirectoryName(commandProcessor);
                if (!string.IsNullOrWhiteSpace(systemRoot))
                {
                    var windowsPowerShell = System.IO.Path.Combine(systemRoot, "WindowsPowerShell", "v1.0", "powershell.exe");
                    if (File.Exists(windowsPowerShell))
                    {
                        return windowsPowerShell;
                    }
                }
            }

            return "powershell.exe";
        }

        private static string BuildScriptContents()
        {
            return """
param(
    [ValidateSet('HoldRoot','ExitFast')]
    [string]$Mode = 'ExitFast'
)

$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $env:ComSpec
$psi.Arguments = '/c for /L %i in (1,1,120) do @echo GRANDCHILD-%i & ping -n 2 127.0.0.1 >nul'
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$child = [System.Diagnostics.Process]::Start($psi)
Write-Output ("CHILD_PID={0}" -f $child.Id)

if ($Mode -eq 'HoldRoot') {
    Start-Sleep -Seconds 30
}

Write-Output 'ROOT_DONE'
""";
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; }

        internal TestDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hermes-setup-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        internal string CreateFile(string relativePath, string content)
        {
            var filePath = System.IO.Path.Combine(Path, relativePath);
            var directory = System.IO.Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(filePath, content);
            return filePath;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for temp test artifacts.
            }
        }
    }
}
