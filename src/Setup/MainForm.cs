using System.Drawing;

namespace HermesOvms.Setup;

internal sealed class MainForm : Form
{
    private const int MaxUiLogCharacters = 256 * 1024;
    private const int MaxPendingLogLines = 1000;
    private readonly SetupDiagnosticSanitizer _logSanitizer = SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets();
    private readonly Queue<string> _pendingLogLines = new();
    private readonly object _pendingLogGate = new();
    private readonly System.Windows.Forms.Timer _logTimer = new() { Interval = 100 };
    private int _pendingLogCharacters;
    private long _droppedPendingLines;
    private readonly SetupCoordinator _coordinator;
    private readonly string _setupBaseDirectory;
    private readonly BoundedUiLogBuffer _uiLogBuffer = new(MaxUiLogCharacters);

    private readonly Label _bannerLabel = new();
    private readonly Label _scopeLabel = new();
    private readonly TextBox _previewPathTextBox = new();
    private readonly TextBox _importPathTextBox = new();
    private readonly ComboBox _actionCombo = new();
    private readonly Label _actionDescriptionLabel = new();
    private readonly Button _browseImportButton = new();
    private readonly Button _clearImportButton = new();
    private readonly Button _runButton = new();
    private readonly Button _cancelButton = new();
    private readonly Label _statusLabel = new();
    private readonly Label _discoveryLabel = new();
    private readonly ProgressBar _progressBar = new();
    private readonly RichTextBox _logBox = new();

    private CancellationTokenSource? _runCancellation;
    private long _nextRunId;
    private long _activeRunId;
    private SetupAction? _activeRunAction;
    private bool _shutdownConfirmationUnresolved;
    private bool _closeRequestedWhileBusy;
    private bool _closeRequestedFromWindowsShutdown;
    private bool _allowCloseAfterVerifiedShutdown;

    internal MainForm(SetupCoordinator coordinator)
    {
        _coordinator = coordinator;
        _setupBaseDirectory = AppContext.BaseDirectory;
        Text = "Hermes + OVMS Setup (Preview Foundation)";
        MinimumSize = new Size(960, 680);
        StartPosition = FormStartPosition.CenterScreen;
        FormClosing += OnFormClosing;

        BuildLayout();
        PopulateDefaults();
        _logTimer.Tick += (_, _) => FlushPendingLogs();
        _logTimer.Start();
        FormClosed += (_, _) => _logTimer.Dispose();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 9,
            Padding = new Padding(12)
        };

        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _bannerLabel.AutoSize = true;
        _bannerLabel.MaximumSize = new Size(900, 0);
        _bannerLabel.Text = SetupConstants.PreviewBanner;
        _bannerLabel.ForeColor = Color.DarkRed;
        _bannerLabel.Font = new Font(Font, FontStyle.Bold);
        root.Controls.Add(_bannerLabel, 0, 0);

        _scopeLabel.AutoSize = true;
        _scopeLabel.Padding = new Padding(2, 0, 0, 6);
        _scopeLabel.MaximumSize = new Size(900, 0);
        _scopeLabel.Text = "Scope: preview demo foundation. Demo Install can reuse stock Hermes or install the pinned Hermes bundle directly via Windows PackageManager API, then stage isolated preview assets and start loopback OVMS. Not production qualification.";
        root.Controls.Add(_scopeLabel, 0, 1);

        root.Controls.Add(BuildPreviewPathRow(), 0, 2);
        root.Controls.Add(BuildImportPathRow(), 0, 3);
        root.Controls.Add(BuildActionRow(), 0, 4);

        _actionDescriptionLabel.AutoSize = true;
        _actionDescriptionLabel.MaximumSize = new Size(900, 0);
        _actionDescriptionLabel.Padding = new Padding(2, 0, 0, 6);
        root.Controls.Add(_actionDescriptionLabel, 0, 5);

        root.Controls.Add(BuildControlRow(), 0, 6);

        _logBox.Dock = DockStyle.Fill;
        _logBox.ReadOnly = true;
        _logBox.WordWrap = false;
        _logBox.Font = new Font("Consolas", 9.5f);
        root.Controls.Add(_logBox, 0, 7);

        _statusLabel.AutoSize = true;
        _statusLabel.Text = "Ready.";
        _statusLabel.Padding = new Padding(0, 8, 0, 0);

        _discoveryLabel.AutoSize = true;
        _discoveryLabel.Text = "Discovery summary will appear here after Plan.";

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.Controls.Add(_statusLabel, 0, 0);
        footer.Controls.Add(_discoveryLabel, 0, 1);

        _progressBar.Dock = DockStyle.Top;
        _progressBar.Style = ProgressBarStyle.Blocks;
        footer.Controls.Add(_progressBar, 0, 2);

        root.Controls.Add(footer, 0, 8);
        Controls.Add(root);
    }

    private Control BuildPreviewPathRow()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var label = new Label { Text = "Bundled HermesOvms.Preview executable", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        _previewPathTextBox.Dock = DockStyle.Fill;
        _previewPathTextBox.ReadOnly = true;

        panel.Controls.Add(label, 0, 0);
        panel.Controls.Add(_previewPathTextBox, 1, 0);
        return panel;
    }

    private Control BuildImportPathRow()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 4, AutoSize = true };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));

        var label = new Label { Text = "Optional import directory (absolute)", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        _importPathTextBox.Dock = DockStyle.Fill;

        _browseImportButton.Text = "Select...";
        _browseImportButton.Dock = DockStyle.Fill;
        _browseImportButton.Click += (_, _) => BrowseImportDirectory();

        _clearImportButton.Text = "Clear";
        _clearImportButton.Dock = DockStyle.Fill;
        _clearImportButton.Click += (_, _) => _importPathTextBox.Text = string.Empty;

        panel.Controls.Add(label, 0, 0);
        panel.Controls.Add(_importPathTextBox, 1, 0);
        panel.Controls.Add(_browseImportButton, 2, 0);
        panel.Controls.Add(_clearImportButton, 3, 0);
        return panel;
    }

    private Control BuildActionRow()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var label = new Label { Text = "Setup action", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };

        _actionCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        _actionCombo.Dock = DockStyle.Left;
        _actionCombo.Width = 280;
        _actionCombo.SelectedIndexChanged += (_, _) => UpdateActionDescription();

        panel.Controls.Add(label, 0, 0);
        panel.Controls.Add(_actionCombo, 1, 0);
        return panel;
    }

    private Control BuildControlRow()
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };

        _runButton.Text = "Run Action";
        _runButton.AutoSize = true;
        _runButton.Click += async (_, _) => await RunSelectedActionAsync();

        _cancelButton.Text = "Cancel";
        _cancelButton.AutoSize = true;
        _cancelButton.Enabled = false;
        _cancelButton.Click += (_, _) => _ = RequestCancellation("Cancel requested by user.", _activeRunId);

        panel.Controls.Add(_runButton);
        panel.Controls.Add(_cancelButton);

        return panel;
    }

    private void PopulateDefaults()
    {
        _actionCombo.Items.AddRange(Enum.GetValues<SetupAction>().Cast<object>().ToArray());
        _actionCombo.SelectedItem = SetupAction.DemoInstall;
        UpdateActionDescription();

        var candidate = BundledPreviewLocator.TryResolve(_setupBaseDirectory);
        if (candidate is not null)
        {
            _previewPathTextBox.Text = candidate;
            AppendLog($"Bundled preview found: {SetupDiagnosticSanitizer.DescribePath(candidate)}");
        }
        else
        {
            AppendLog("Bundled preview was not found. Publish Setup with its preview bundle.");
            SetStatus("Bundled preview executable not found. Publish Setup and try again.", isError: true);
            _runButton.Enabled = false;
        }

        AppendLog("This foundation is intentionally preview-scoped.");
        AppendLog("Demo Install can reuse stock Hermes or install the pinned official Hermes bundle via Windows PackageManager API.");
        AppendLog("It then stages isolated OVMS assets and starts loopback runtime; stock chat HTTP remains unauthenticated and is not for private prompts.");
    }

    private async Task RunSelectedActionAsync()
    {
        if (_shutdownConfirmationUnresolved)
        {
            SetStatus("Another action is blocked until preview shutdown is manually confirmed.", isError: true);
            AppendLog("Run blocked because a previous action ended without confirmed preview shutdown.");
            return;
        }

        if (_runCancellation is not null)
        {
            return;
        }

        if (_actionCombo.SelectedItem is not SetupAction action)
        {
            SetStatus("Select a setup action first.", isError: true);
            return;
        }

        var request = new SetupRequest(_previewPathTextBox.Text.Trim(), Normalize(_importPathTextBox.Text), action);

        if (!ConfirmAction(action))
        {
            SetStatus("Action cancelled before execution.", isError: true);
            return;
        }

        _runCancellation = new CancellationTokenSource();
        var runId = Interlocked.Increment(ref _nextRunId);
        _activeRunId = runId;
        _activeRunAction = action;

        try
        {
            SetBusyUi(true);
            SetStatus($"Running {action}...", isError: false);
            AppendLog($"--- Starting {action} at {DateTimeOffset.Now:O} ---");

            var progress = new BufferedLogProgress(this);
            var result = await _coordinator.RunAsync(request, progress, _runCancellation.Token);
            FlushPendingLogs();

            if (result.WasCancelled)
            {
                if (result.PrimaryActionCompleted && result.VerificationIncomplete)
                {
                    SetStatus("Primary action completed, but verification was cancelled before completion.", isError: true);
                    AppendLog("Primary action succeeded; verify-installed did not complete due to cancellation.");
                }
                else
                {
                    SetStatus("Action cancelled by user.", isError: true);
                }

                if (result.ProcessMayRemain)
                {
                    _shutdownConfirmationUnresolved = true;
                    SetStatus("Action cancelled, but preview shutdown could not be fully confirmed.", isError: true);
                    AppendLog("Warning: shutdown confirmation timed out. Keep Setup open and verify HermesOvms.Preview is no longer running before closing.");
                }
                else
                {
                    AppendLog("Cancellation confirmation: abrupt containment cleanup completed and active process count reached zero.");
                }

                CompleteDeferredClose(shutdownConfirmed: !result.ProcessMayRemain);
                return;
            }

            if (result.ProcessMayRemain)
            {
                _shutdownConfirmationUnresolved = true;
                SetStatus("Action failed safely because process/output shutdown could not be fully confirmed.", isError: true);
                AppendLog("Safety stop: process may still be running or output streams did not close in time.");
                CompleteDeferredClose(shutdownConfirmed: false);
                return;
            }

            if (result.ExitCode == 0)
            {
                if (result.VerificationRun && !result.VerificationSucceeded)
                {
                    SetStatus("Action completed, but verification did not pass. Review logs.", isError: true);
                    if (result.PrimaryActionCompleted)
                    {
                        AppendLog("Primary action completed successfully, but verify-installed reported a failure.");
                    }
                }
                else
                {
                    SetStatus("Action completed successfully.", isError: false);
                }
            }
            else
            {
                SetStatus($"Action failed with exit code {result.ExitCode}. Review logs.", isError: true);
            }

            if (SetupCoordinator.ShouldShowDiscoverySummary(result))
            {
                var summary = SetupCoordinator.ParseDiscovery(result.StdOut);
                _discoveryLabel.Text = BuildDiscoveryText(summary);
            }
            else if (action == SetupAction.Plan)
            {
                _discoveryLabel.Text = "Discovery summary unavailable because Plan did not complete successfully.";
            }

            AppendLog($"--- Completed {action} with exit code {result.ExitCode} ---");
            CompleteDeferredClose(shutdownConfirmed: true);
        }
        catch (Exception ex)
        {
            FlushPendingLogs();
            SetStatus(ex.Message, isError: true);
            AppendLog($"EXCEPTION {ex.GetType().Name}: {ex.Message}");
            CompleteDeferredClose(shutdownConfirmed: false);
        }
        finally
        {
            SetBusyUi(false);
            if (_activeRunId == runId)
            {
                _activeRunId = 0;
                _activeRunAction = null;
            }

            var cancellation = _runCancellation;
            _runCancellation = null;
            cancellation?.Dispose();
        }
    }

    private static string BuildDiscoveryText(DiscoverySummary summary)
    {
        var stock = summary.StockHermesLine ?? "Stock Hermes detection: not reported.";
        var install = summary.InstallReadinessLine ?? "Install readiness: not reported.";
        var inference = summary.InferenceReadinessLine ?? "Inference readiness: not reported.";
        return $"{stock} | {install} | {inference}";
    }

    private void SetBusyUi(bool busy)
    {
        _runButton.Enabled = !busy && !_shutdownConfirmationUnresolved;
        _cancelButton.Enabled = busy;
        _browseImportButton.Enabled = !busy;
        _clearImportButton.Enabled = !busy;
        _actionCombo.Enabled = !busy;
        _previewPathTextBox.ReadOnly = true;
        _importPathTextBox.ReadOnly = busy;
        _progressBar.Style = busy ? ProgressBarStyle.Marquee : ProgressBarStyle.Blocks;
    }

    private void SetStatus(string message, bool isError)
    {
        _statusLabel.Text = SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets().Sanitize(message);
        _statusLabel.ForeColor = isError ? Color.DarkRed : Color.DarkGreen;
    }

    private void AppendLog(string message)
    {
        var sanitized = _logSanitizer.Sanitize(message);
        var entry = $"[{DateTimeOffset.Now:HH:mm:ss}] {sanitized}{Environment.NewLine}";
        _uiLogBuffer.Append(entry);
        RenderLogBuffer();
    }

    private void AppendLogRange(IEnumerable<string> messages)
    {
        var entries = messages.Select(message =>
        {
            var sanitized = _logSanitizer.Sanitize(message);
            return $"[{DateTimeOffset.Now:HH:mm:ss}] {sanitized}{Environment.NewLine}";
        });

        _uiLogBuffer.AppendRange(entries);
        RenderLogBuffer();
    }

    private void RenderLogBuffer()
    {
        _logBox.Text = _uiLogBuffer.GetText();
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.ScrollToCaret();
    }

    private void EnqueueLog(string message)
    {
        var sanitized = _logSanitizer.Sanitize(message);
        lock (_pendingLogGate)
        {
            _pendingLogLines.Enqueue(sanitized);
            _pendingLogCharacters += sanitized.Length;
            while (_pendingLogLines.Count > MaxPendingLogLines || _pendingLogCharacters > MaxUiLogCharacters)
            {
                _pendingLogCharacters -= _pendingLogLines.Dequeue().Length;
                _droppedPendingLines++;
            }
        }
    }

    private void FlushPendingLogs()
    {
        string[] messages;
        long dropped;
        lock (_pendingLogGate)
        {
            messages = _pendingLogLines.ToArray();
            dropped = _droppedPendingLines;
            _pendingLogLines.Clear();
            _pendingLogCharacters = 0;
            _droppedPendingLines = 0;
        }

        if (dropped > 0)
        {
            messages = [$"[{dropped} earlier pending UI log line(s) omitted]", .. messages];
        }

        if (messages.Length > 0)
        {
            AppendLogRange(messages);
        }
    }

    private sealed class BufferedLogProgress(MainForm form) : IProgress<string>
    {
        public void Report(string value) => form.EnqueueLog(value);
    }

    private void UpdateActionDescription()
    {
        if (_actionCombo.SelectedItem is not SetupAction action)
        {
            _actionDescriptionLabel.Text = string.Empty;
            return;
        }

        _actionDescriptionLabel.Text = SetupConstants.ActionDescriptions[action];
    }

    private bool ConfirmAction(SetupAction action)
    {
        var warning = action switch
        {
            SetupAction.DemoInstall => "Demo Install may open a visible Windows App Installer consent prompt, then run isolated preview staging and launch loopback OVMS. This is demo-only and not production qualification.",
            SetupAction.Install => $"Install: {SetupConstants.InstallEndpointDisclosure}",
            SetupAction.Repair => $"Repair: {SetupConstants.InstallEndpointDisclosure}",
            SetupAction.Rollback => "Rollback mutates preview-owned isolated state only. It does not affect a stock Hermes installation.",
            SetupAction.Uninstall => "Uninstall mutates preview-owned isolated state only. It does not uninstall Hermes.",
            SetupAction.VerifyInputs => "Verify-inputs may stream/download source bytes for signature and digest verification. No installation is performed.",
            _ => null
        };

        if (warning is null)
        {
            return true;
        }

        var text = $"{warning}{Environment.NewLine}{Environment.NewLine}Proceed with '{action}'?";
        var confirmation = MessageBox.Show(this, text, "Preview Action Confirmation", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        return confirmation == DialogResult.Yes;
    }

    private void BrowseImportDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Select optional HERMES_OVMS_IMPORT directory",
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _importPathTextBox.Text = dialog.SelectedPath;
        }
    }

    private static string? Normalize(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_allowCloseAfterVerifiedShutdown)
        {
            _allowCloseAfterVerifiedShutdown = false;
            return;
        }

        if (_runCancellation is null)
        {
            return;
        }

        e.Cancel = true;
        _closeRequestedWhileBusy = true;
        _closeRequestedFromWindowsShutdown = e.CloseReason == CloseReason.WindowsShutDown;
        var runId = _activeRunId;
        if (!RequestCancellation("Window close requested while action is active.", runId))
        {
            if (_runCancellation is null)
            {
                _closeRequestedWhileBusy = false;
                _closeRequestedFromWindowsShutdown = false;
                e.Cancel = false;
                return;
            }

            _closeRequestedWhileBusy = false;
            _closeRequestedFromWindowsShutdown = false;
            SetStatus("Close cancelled by user; action is still running.", isError: true);
            AppendLog("Close cancelled by user while action remains active.");
            return;
        }

        if (_closeRequestedFromWindowsShutdown)
        {
            SetStatus("Windows shutdown requested. Waiting for bounded preview cleanup confirmation.", isError: true);
            AppendLog("Windows shutdown requested while action is active. Setup requested cancellation and will close after bounded cleanup confirmation.");
            return;
        }

        SetStatus("Close deferred until cancellation completes and preview shutdown is confirmed.", isError: true);
        AppendLog("Close deferred until preview shutdown is verified.");
    }

    private bool RequestCancellation(string reason, long expectedRunId)
    {
        var cancellation = _runCancellation;
        if (cancellation is null)
        {
            return false;
        }

        if (_activeRunId != expectedRunId)
        {
            return false;
        }

        if (!_closeRequestedFromWindowsShutdown)
        {
            var mutatingWarning = _activeRunAction is SetupAction.Install or SetupAction.Repair or SetupAction.Rollback or SetupAction.Uninstall
                ? $"{Environment.NewLine}{Environment.NewLine}Warning: cancelling this mutating action can leave partial state that may require Repair, Rollback, or manual cleanup."
                : string.Empty;

            var warning = MessageBox.Show(
                this,
                $"Cancellation abruptly terminates the running preview job and attempts bounded cleanup confirmation.{mutatingWarning}{Environment.NewLine}{Environment.NewLine}Continue?",
                "Confirm Cancellation",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (warning != DialogResult.Yes)
            {
                return false;
            }
        }

        if (_activeRunId != expectedRunId || !ReferenceEquals(_runCancellation, cancellation))
        {
            AppendLog("Cancellation confirmation ignored because the active run changed before confirmation completed.");
            return false;
        }

        AppendLog(reason);
        SetStatus("Cancellation requested; abrupt cleanup may be required while preview shutdown is confirmed.", isError: true);
        cancellation.Cancel();
        return true;
    }

    private void CompleteDeferredClose(bool shutdownConfirmed)
    {
        if (!_closeRequestedWhileBusy)
        {
            return;
        }

        if (!shutdownConfirmed)
        {
            if (_closeRequestedFromWindowsShutdown)
            {
                AppendLog("Windows shutdown is proceeding even though Setup could not fully confirm preview cleanup.");
                _closeRequestedWhileBusy = false;
                _closeRequestedFromWindowsShutdown = false;
                _allowCloseAfterVerifiedShutdown = true;
                BeginInvoke(new Action(Close));
                return;
            }

            MessageBox.Show(
                this,
                "Setup could not verify preview process shutdown. For safety, close was cancelled. Confirm HermesOvms.Preview and its child processes are stopped, then close Setup.",
                "Shutdown Not Confirmed",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _closeRequestedWhileBusy = false;
            return;
        }

        _closeRequestedWhileBusy = false;
        _closeRequestedFromWindowsShutdown = false;
        _allowCloseAfterVerifiedShutdown = true;
        BeginInvoke(new Action(Close));
    }
}
