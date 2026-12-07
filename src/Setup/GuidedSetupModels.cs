using HermesOvms.Configuration;

namespace HermesOvms.Setup;

internal enum SetupStep
{
    PreviewBundle,
    PinnedLock,
    Hermes,
    Hardware,
    Staging,
    IsolatedHome,
    LlmReadiness,
    WhisperReadiness,
    StockProfiles
}

internal enum StepStatus { Pending, Running, Passed, Failed, Declined, Skipped }

internal sealed record StepResult(SetupStep Step, StepStatus Status, string Summary, IReadOnlyList<string> Evidence)
{
    internal static StepResult Passed(SetupStep step, string summary, params string[] evidence) => new(step, StepStatus.Passed, summary, evidence);
    internal static StepResult Failed(SetupStep step, string summary, params string[] evidence) => new(step, StepStatus.Failed, summary, evidence);
    internal static StepResult Declined(SetupStep step, string summary) => new(step, StepStatus.Declined, summary, []);
    internal static StepResult Skipped(SetupStep step, string summary) => new(step, StepStatus.Skipped, summary, []);
}

internal sealed record GuidedSetupOptions(string PreviewExecutablePath, string? ImportDirectory);

internal sealed record GuidedSetupReport(IReadOnlyList<StepResult> Steps, bool ShutdownUnconfirmed, string IsolatedHome)
{
    // Success is a conjunction of every check; a skipped, declined or failed step can never be rounded up.
    internal bool Succeeded =>
        !ShutdownUnconfirmed && Enum.GetValues<SetupStep>().All(step => Steps.Any(result => result.Step == step && result.Status == StepStatus.Passed));

    internal string Headline => Succeeded
        ? "All checks passed. LLM and Whisper services each reached PID-linked readiness and were stopped again. No prompt or audio was sent."
        : ShutdownUnconfirmed
            ? "Setup stopped: preview process shutdown could not be confirmed. Verify HermesOvms.Preview and ovms.exe are not running."
            : Steps.FirstOrDefault(result => result.Status is StepStatus.Failed or StepStatus.Declined) is { } stop
                ? $"Setup incomplete: {Titles.Of(stop.Step)} - {stop.Summary}"
                : "Setup incomplete.";
}

internal static class Titles
{
    internal static string Of(SetupStep step) => step switch
    {
        SetupStep.PreviewBundle => "Preview backend",
        SetupStep.PinnedLock => "Pinned developer lock",
        SetupStep.Hermes => "Hermes Desktop",
        SetupStep.Hardware => "Hardware and resources",
        SetupStep.Staging => "Stage OVMS and models",
        SetupStep.IsolatedHome => "Isolated HERMES_HOME",
        SetupStep.LlmReadiness => "LLM readiness",
        SetupStep.WhisperReadiness => "Whisper readiness",
        SetupStep.StockProfiles => "Stock profiles preserved",
        _ => step.ToString()
    };
}

internal enum ConsentKind { HermesAppInstaller, StageInstall, StageRepair, LaunchReadiness }

internal interface IUserConsent
{
    Task<bool> ConfirmAsync(ConsentKind kind, string title, string message, CancellationToken cancellationToken);
}

internal sealed record LockVerification(bool Verified, string Summary, IReadOnlyList<string> Evidence, IntegrationProfile? Integration);

internal interface IPinnedLockVerifier
{
    LockVerification Verify(string bundleDirectory);
}

internal enum HermesState { Found, NotInstalled, Unqualified }

internal sealed record HermesDetection(HermesState State, string Summary, IReadOnlyList<string> Evidence)
{
    internal static HermesDetection NotInstalled(string summary) => new(HermesState.NotInstalled, summary, []);
}

internal interface IHermesDetector
{
    HermesDetection Detect(IntegrationProfile profile);
}

internal enum AcquireStatus { Declined, Blocked, HandedOff, Cancelled, Failed }

internal sealed record AcquirePrompt(string Package, string Publisher, string Version, string SourceHost, long BundleBytes, int UpdateCheckHours, string Provenance);

internal sealed record AcquireResult(AcquireStatus Status, string Detail);

internal interface IHermesAcquirer
{
    Task<AcquireResult> AcquireAsync(Func<AcquirePrompt, Task<bool>> confirm, IProgress<string> log, CancellationToken cancellationToken);
}

internal interface IIsolatedHomeInspector
{
    IsolatedHomeReport Inspect(IntegrationProfile profile, string pluginAssets, string home);
}

internal interface IStockProfileMonitor
{
    IReadOnlyList<StockProfileSnapshot> Capture();
    IReadOnlyList<StockProfileDrift> Compare(IReadOnlyList<StockProfileSnapshot> before);
    void RequireIsolated(string home);
}

internal sealed record ObservedProcess(int Pid, string Image, DateTime StartedUtc);

internal interface IProcessObserver
{
    ObservedProcess? Observe(int pid);
}

internal sealed record PreviewLayout(string Root)
{
    internal const string RootDirectoryName = "HermesOvms-DeveloperPreview-2026.5.0-v1";

    internal static PreviewLayout Default =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), RootDirectoryName));

    internal string Home => Path.Combine(Root, "hermes-home");
    internal string Journal => Path.Combine(Root, "preview-state.json");
    internal string OvmsExecutable => Path.Combine(Root, "ovms-deployment-v1", "ovms", "ovms.exe");
}
