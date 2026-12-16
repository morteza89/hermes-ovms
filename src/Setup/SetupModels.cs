using System.Collections.ObjectModel;

namespace HermesOvms.Setup;

public enum SetupAction
{
    DemoInstall,
    Discover,
    VerifyInputs,
    Plan,
    Install,
    Repair,
    VerifyInstalled,
    Rollback,
    Uninstall
}

internal sealed record SetupRequest(string PreviewExecutablePath, string? ImportDirectory, SetupAction Action);

internal sealed record SetupRunResult(
    SetupAction Action,
    int ExitCode,
    bool WasCancelled,
    bool ProcessMayRemain,
    bool PrimaryActionCompleted,
    bool VerificationRun,
    bool VerificationIncomplete,
    bool VerificationSucceeded,
    IReadOnlyList<string> StdOut,
    IReadOnlyList<string> StdErr);

internal sealed record PreviewProcessResult(int ExitCode, bool WasCancelled, bool ProcessMayRemain, IReadOnlyList<string> StdOut, IReadOnlyList<string> StdErr)
{
    internal static PreviewProcessResult Cancelled(IReadOnlyList<string> stdout, IReadOnlyList<string> stderr, bool processMayRemain = false) =>
        new(-1, true, processMayRemain, stdout, stderr);
}

internal sealed record DiscoverySummary(string? StockHermesLine, string? InstallReadinessLine, string? InferenceReadinessLine)
{
    internal bool LooksInstallReady => InstallReadinessLine?.Contains("INSTALL READY", StringComparison.OrdinalIgnoreCase) == true;
}

internal static class SetupConstants
{
    internal const string PreviewBanner = "PREVIEW ONLY: this UI orchestrates a demo installer foundation and HermesOvms.Preview checks. It is not production qualification.";

    internal const string BundledPreviewExecutableName = "HermesOvms.Preview.exe";

    internal const int MaxDiagnosticLineLength = 2000;

    internal const int MaxRetainedDiagnosticLines = 2000;

    internal static readonly string[] RequiredPreviewRelativePaths =
    [
        Path.Combine("config", "capability-v2.json"),
        Path.Combine("config", "integration-v1.json"),
        Path.Combine("config", "release-v2.unsigned.json"),
        Path.Combine("config", "graphs", "llm.pbtxt"),
        Path.Combine("config", "graphs", "whisper.pbtxt"),
        Path.Combine("experiments", "4B", "release.json"),
        Path.Combine("experiments", "4B", "release.cms.b64"),
        Path.Combine("experiments", "4B", "gpu-development.json"),
        Path.Combine("plugins", "intel-ovms-stt", "plugin.yaml"),
        Path.Combine("plugins", "intel-ovms-llm", "__init__.py"),
        Path.Combine("plugins", "intel-ovms-llm", "factory.py"),
        Path.Combine("plugins", "intel-ovms-llm", "runtime.py"),
        Path.Combine("plugins", "intel-ovms-llm", "native.py"),
        Path.Combine("plugins", "intel-ovms-llm", "manager.py"),
        Path.Combine("plugins", "intel-ovms-llm", "transport.py"),
        Path.Combine("plugins", "intel-ovms-llm", "plugin.yaml")
    ];

    internal const string InstallEndpointDisclosure = "Isolated preview only; this does not install Hermes. It may download about 21.3 GB of assets, including a separately pinned Qwen 27B model, and writes an isolated HERMES_HOME that selects an unauthenticated local HTTP chat endpoint. If you launch that home, prompts could reach a different local listener. Do not use it for private prompts.";

    internal static readonly ReadOnlyDictionary<SetupAction, string> ActionDescriptions =
        new(new Dictionary<SetupAction, string>
        {
            [SetupAction.DemoInstall] = "One-click demo flow: detect/reuse stock Hermes, install the pinned official Hermes bundle with Windows PackageManager API if missing, stage OVMS/models, configure isolated HERMES_HOME, and start loopback OVMS.",
            [SetupAction.Discover] = "Inventory only. No installation, no inference launch, and no production claim.",
            [SetupAction.VerifyInputs] = "Verifies signed release metadata and artifact digests; may read/download source bytes for verification.",
            [SetupAction.Plan] = "Runs preflight admission and stock Hermes compatibility checks; does not install Hermes or start inference.",
            [SetupAction.Install] = "Preview install, then verify-installed. May download ~21.3 GB; selects an unauthenticated local chat endpoint in an isolated HERMES_HOME. Not for private prompts.",
            [SetupAction.Repair] = "Preview repair, then verify-installed. May download ~21.3 GB; selects an unauthenticated local chat endpoint in an isolated HERMES_HOME. Not for private prompts.",
            [SetupAction.VerifyInstalled] = "Verifies enrolled preview payload state only; does not start working inference.",
            [SetupAction.Rollback] = "Runs developer preview rollback of owned preview state only.",
            [SetupAction.Uninstall] = "Runs developer preview uninstall of owned preview state only."
        });
}
