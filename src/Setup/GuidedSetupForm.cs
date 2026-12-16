using System.Drawing;
using System.Diagnostics;
using System.Text.Json;

namespace HermesOvms.Setup;

internal sealed class GuidedSetupForm : Form, IUserConsent
{
    private const int MaxLogCharacters = 256 * 1024;
    private const int MaxPendingLines = 1000;
    internal const string Banner = "DEVELOPER PREVIEW DEMO: uses the existing developer-signed lock on this machine only. It is not a production installer or qualification. Success is shown only when every check below passes.";

    private readonly GuidedSetupEngine _engine;
    private readonly Func<string,string,bool> _confirm;
    private readonly string? _previewPath;
    private readonly BoundedUiLogBuffer _log = new(MaxLogCharacters);
    private readonly Queue<string> _pending = new();
    private readonly object _pendingGate = new();
    private readonly System.Windows.Forms.Timer _logTimer = new() { Interval = 100 };
    private readonly ListView _steps = new();
    private readonly TextBox _importBox = new();
    private readonly Button _selectImport = new();
    private readonly Button _clearImport = new();
    private readonly Button _run = new();
    private readonly Button _cancel = new();
    private readonly Button _advanced = new();
    private readonly Button _launch = new();
    private readonly Button _installWhisper = new();
    private readonly ComboBox _whisperModel = new();
    private readonly Label _headline = new();
    private readonly RichTextBox _logBox = new();
    private readonly ProgressBar _progress = new();
    private CancellationTokenSource? _cancellation;
    private long _droppedLines;
    private int _pendingCharacters;
    private bool _closeAfterRun;
    private bool _blockedByUnconfirmedShutdown;
    private bool _canOfferWhisper;
    private bool _provisioningWhisper;

    internal const string TurboAlias = "whisper-large-v3-turbo-fp16-ov";
    internal const string Int4Alias = "whisper-large-v3-int4-ov";

    internal GuidedSetupForm(Func<IUserConsent, GuidedSetupEngine> engineFactory, Func<string,string,bool>? confirm = null)
    {
        _engine = engineFactory(this);
        _confirm = confirm ?? ((title,message) => MessageBox.Show(this, message, title, MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes);
        _previewPath = BundledPreviewLocator.TryResolve(AppContext.BaseDirectory);
        Text = "Hermes + OVMS Setup (Developer Preview Demo)";
        MinimumSize = new Size(940, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BuildLayout();
        foreach (var step in Enum.GetValues<SetupStep>()) _steps.Items.Add(new ListViewItem([Titles.Of(step), "Pending", ""]) { Name = step.ToString() });
        _logTimer.Tick += (_, _) => FlushLog();
        _logTimer.Start();
        FormClosing += OnFormClosing;
        FormClosed += (_, _) => _logTimer.Dispose();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Padding = new Padding(12) };
        for (var row = 0; row < 8; row++) root.RowStyles.Add(row == 6 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

        root.Controls.Add(new Label { Text = Banner, AutoSize = true, MaximumSize = new Size(900, 0), ForeColor = Color.DarkRed, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 0, 0, 6) }, 0, 0);

        var importRow = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 4, AutoSize = true };
        importRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        importRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        importRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        importRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        importRow.Controls.Add(new Label { Text = "Optional local import directory", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        _importBox.Dock = DockStyle.Fill;
        _selectImport.Text = "Select...";
        _selectImport.Dock = DockStyle.Fill;
        _selectImport.Click += (_, _) => SelectImport();
        _clearImport.Text = "Clear";
        _clearImport.Dock = DockStyle.Fill;
        _clearImport.Click += (_, _) => _importBox.Text = string.Empty;
        importRow.Controls.Add(_importBox, 1, 0);
        importRow.Controls.Add(_selectImport, 2, 0);
        importRow.Controls.Add(_clearImport, 3, 0);
        root.Controls.Add(importRow, 0, 1);

        _steps.View = View.Details;
        _steps.FullRowSelect = true;
        _steps.GridLines = true;
        _steps.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _steps.Columns.Add("Check", 230);
        _steps.Columns.Add("Status", 90);
        _steps.Columns.Add("Result", 580);
        _steps.Dock = DockStyle.Top;
        _steps.Height = 230;
        root.Controls.Add(_steps, 0, 2);

        _headline.AutoSize = true;
        _headline.MaximumSize = new Size(900, 0);
        _headline.Padding = new Padding(0, 8, 0, 8);
        _headline.Font = new Font(Font, FontStyle.Bold);
        _headline.Text = "Ready to check this machine. Install, repair and service launch each require your confirmation.";
        root.Controls.Add(_headline, 0, 3);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        _run.Text = "Run setup";
        _run.AutoSize = true;
        _run.Enabled = true;
        _run.Click += async (_, _) => await StartAsync();
        _cancel.Text = "Cancel";
        _cancel.AutoSize = true;
        _cancel.Enabled = false;
        _cancel.Click += (_, _) => RequestCancel();
        _advanced.Text = "Advanced actions...";
        _advanced.AutoSize = true;
        _advanced.Click += (_, _) => { using var form = new MainForm(new SetupCoordinator(new PreviewProcessRunner())); form.ShowDialog(this); };
        buttons.Controls.AddRange([_run, _cancel, _advanced]);
        root.Controls.Add(buttons, 0, 4);

        var launchRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        launchRow.Controls.Add(new Label { Text = "Whisper model", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        _whisperModel.DropDownStyle = ComboBoxStyle.DropDownList;
        _whisperModel.Width = 270;
        _whisperModel.Items.Add(TurboAlias);
        _whisperModel.SelectedIndex = 0;
        _whisperModel.DropDown += (_, _) => RefreshWhisperModels();
        _launch.Text = "Launch Hermes";
        _launch.AutoSize = true;
        _launch.Enabled = false;
        _launch.Click += (_, _) => LaunchHermes();
        _installWhisper.Text = "Install Whisper INT4";
        _installWhisper.AutoSize = true;
        _installWhisper.Enabled = false;
        _installWhisper.Click += async (_, _) => await InstallWhisperAsync();
        launchRow.Controls.Add(_whisperModel);
        launchRow.Controls.Add(_installWhisper);
        launchRow.Controls.Add(_launch);
        root.Controls.Add(launchRow, 0, 5);

        _logBox.Dock = DockStyle.Fill;
        _logBox.ReadOnly = true;
        _logBox.WordWrap = false;
        _logBox.Font = new Font("Consolas", 9.5f);
        root.Controls.Add(_logBox, 0, 6);

        _progress.Dock = DockStyle.Top;
        root.Controls.Add(_progress, 0, 7);
        Controls.Add(root);
    }

    private async Task StartAsync()
    {
        if (_cancellation is not null || _provisioningWhisper || _blockedByUnconfirmedShutdown) return;
        _canOfferWhisper = false;
        _launch.Enabled = false;
        foreach (ListViewItem item in _steps.Items) Update(item, "Pending", "", Color.Gray);
        if (_previewPath is null)
        {
            SetHeadline("The bundled HermesOvms.Preview was not found next to Setup. Publish Setup with its preview bundle.", false);
            _run.Enabled = true;
            return;
        }

        _cancellation = new CancellationTokenSource();
        SetBusy(true);
        SetHeadline("Running checks. Nothing is downloaded or changed until you confirm a prompt.", null);
        var import = _importBox.Text.Trim();
        var options = new GuidedSetupOptions(_previewPath, import.Length == 0 ? null : import);
        var steps = new Progress<StepResult>(ShowStep);
        var logProgress = new LogProgress(this);
        try
        {
            var token = _cancellation.Token;
            var report = await Task.Run(() => _engine.RunAsync(options, steps, logProgress, token));
            FlushLog();
            _blockedByUnconfirmedShutdown = report.ShutdownUnconfirmed;
            _canOfferWhisper = CanOfferWhisper(report);
            RefreshWhisperModels();
            SetHeadline(_canOfferWhisper && !report.Succeeded ? "Installation verified. Readiness checks are incomplete; see results above." : report.Headline,
                report.Succeeded ? true : _canOfferWhisper ? null : false);
            if (report.Succeeded) Enqueue("Isolated HERMES_HOME: " + SetupDiagnosticSanitizer.DescribePath(report.IsolatedHome));
        }
        catch (Exception error)
        {
            FlushLog();
            SetHeadline(SetupDiagnosticSanitizer.SanitizeLine($"Setup stopped unexpectedly: {error.GetType().Name}: {error.Message}"), false);
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            SetBusy(false);
            if (_closeAfterRun && !_blockedByUnconfirmedShutdown) Close();
        }
    }

    private void ShowStep(StepResult result)
    {
        var item = _steps.Items[result.Step.ToString()];
        if (item is null) return;
        var (text, color) = result.Status switch
        {
            StepStatus.Running => ("Running", Color.DarkOrange),
            StepStatus.Passed => ("PASS", Color.DarkGreen),
            StepStatus.Failed => ("FAIL", Color.DarkRed),
            StepStatus.Declined => ("DECLINED", Color.DarkRed),
            StepStatus.Skipped => ("Skipped", Color.Gray),
            _ => ("Pending", Color.Gray)
        };
        Update(item, text, result.Summary, color);
        if (result.Status == StepStatus.Running) return;
        Enqueue($"[{Titles.Of(result.Step)}] {text}: {result.Summary}");
        foreach (var line in result.Evidence) Enqueue("    - " + line);
    }

    private static void Update(ListViewItem item, string status, string summary, Color color)
    {
        item.SubItems[1].Text = status;
        item.SubItems[2].Text = SetupDiagnosticSanitizer.SanitizeLine(summary);
        item.ForeColor = color;
    }

    private void SetHeadline(string text, bool? success)
    {
        _headline.Text = SetupDiagnosticSanitizer.SanitizeLine(text);
        _headline.ForeColor = success switch { true => Color.DarkGreen, false => Color.DarkRed, null => Color.Black };
    }

    private void SetBusy(bool busy)
    {
        _run.Enabled = !busy && !_blockedByUnconfirmedShutdown;
        _launch.Enabled = !busy && _canOfferWhisper && !_blockedByUnconfirmedShutdown;
        _installWhisper.Enabled = !busy && _canOfferWhisper && !_blockedByUnconfirmedShutdown;
        _whisperModel.Enabled = !busy;
        _cancel.Enabled = busy && !_provisioningWhisper;
        _advanced.Enabled = !busy;
        _selectImport.Enabled = !busy;
        _clearImport.Enabled = !busy;
        _importBox.ReadOnly = busy;
        _progress.Style = busy ? ProgressBarStyle.Marquee : ProgressBarStyle.Blocks;
    }

    internal static bool CanOfferWhisper(GuidedSetupReport report) =>
        !report.ShutdownUnconfirmed &&
        new[] { SetupStep.PreviewBundle, SetupStep.PinnedLock, SetupStep.Hermes, SetupStep.Hardware, SetupStep.Staging, SetupStep.IsolatedHome, SetupStep.StockProfiles }
            .All(step => report.Steps.Any(result => result.Step == step && result.Status == StepStatus.Passed));

    private void RefreshWhisperModels()
    {
        var selected = _whisperModel.SelectedItem as string;
        _whisperModel.Items.Clear();
        _whisperModel.Items.AddRange(AvailableWhisperModels(PreviewLayout.Default.Root));
        _whisperModel.SelectedItem = selected is not null && _whisperModel.Items.Contains(selected) ? selected : TurboAlias;
    }

    internal static string[] AvailableWhisperModels(string root)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(root, "ovms-models", "whisper.json"));
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return [TurboAlias];
            foreach (var listName in new[] { "model_config_list", "mediapipe_config_list" })
            {
                if (!document.RootElement.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var config = item;
                    if (listName == "model_config_list" && (!item.TryGetProperty("config", out config) || config.ValueKind != JsonValueKind.Object)) continue;
                    if (config.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() == Int4Alias)
                        return [TurboAlias, Int4Alias];
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
        }
        return [TurboAlias];
    }

    internal static string[] BuildLaunchArguments(string alias)
    {
        if (alias != TurboAlias && alias != Int4Alias) throw new ArgumentException("Unknown Whisper model alias.", nameof(alias));
        return ["chat-whisper", "--developer-preview", "--approve-launch", alias, "--provider", "intel-ovms-local"];
    }

    internal static string[] BuildWhisperProvisionArguments() => ["provision-whisper", "--developer-preview"];

    private async Task InstallWhisperAsync()
    {
        if (!_canOfferWhisper || _blockedByUnconfirmedShutdown || _cancellation is not null || _provisioningWhisper || _previewPath is null) return;
        var answer = MessageBox.Show(this,
            "Download or verify Whisper INT4 from Hugging Face? The download is approximately 0.86 GB. This model is external to the verified deployment.",
            "Install Whisper INT4", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        _provisioningWhisper = true;
        SetBusy(true);
        SetHeadline("Installing Whisper INT4...", null);
        try
        {
            var start = new ProcessStartInfo(_previewPath)
            {
                UseShellExecute = false,
                CreateNoWindow = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in BuildWhisperProvisionArguments()) start.ArgumentList.Add(argument);
            foreach (var (name, value) in SetupCoordinator.BuildEnvironment(null))
            {
                if (value is null) start.Environment.Remove(name);
                else start.Environment[name] = value;
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Preview process did not start.");
            var progress = new LogProgress(this);
            var stdout = new SanitizedLineBuffer(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets(start.Environment));
            var stderr = new SanitizedLineBuffer(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets(start.Environment));
            var outputTask = PreviewProcessRunner.ReadBoundedLinesAsync(process.StandardOutput, stdout, progress, "OUT", CancellationToken.None);
            var errorTask = PreviewProcessRunner.ReadBoundedLinesAsync(process.StandardError, stderr, progress, "ERR", CancellationToken.None);
            await process.WaitForExitAsync();
            await Task.WhenAll(outputTask, errorTask);
            if (IsDisposed || Disposing) return;
            FlushLog();
            if (process.ExitCode == 0)
            {
                RefreshWhisperModels();
                SetHeadline("Whisper INT4 installation completed (exit code 0).", true);
            }
            else SetHeadline($"Whisper INT4 installation failed (exit code {process.ExitCode}). See log.", false);
        }
        catch (Exception error)
        {
            if (!IsDisposed && !Disposing)
                SetHeadline(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets().Sanitize($"Whisper INT4 installation failed: {error.GetType().Name}: {error.Message}"), false);
        }
        finally
        {
            _provisioningWhisper = false;
            if (!IsDisposed && !Disposing)
            {
                SetBusy(false);
                if (_closeAfterRun) Close();
            }
        }
    }

    private void LaunchHermes()
    {
        if (!_canOfferWhisper || _blockedByUnconfirmedShutdown || _cancellation is not null || _provisioningWhisper || _previewPath is null || _whisperModel.SelectedItem is not string alias) return;
        try
        {
            if (alias == Int4Alias && !AvailableWhisperModels(PreviewLayout.Default.Root).Contains(Int4Alias))
            {
                RefreshWhisperModels();
                SetHeadline("Int4 is unavailable: its external configuration is missing or no longer contains the model.", false);
                return;
            }
            var start = new ProcessStartInfo(_previewPath) { UseShellExecute = false, CreateNoWindow = false };
            foreach (var argument in BuildLaunchArguments(alias)) start.ArgumentList.Add(argument);
            foreach (var (name, value) in SetupCoordinator.BuildEnvironment(null))
            {
                if (value is null) start.Environment.Remove(name);
                else start.Environment[name] = value;
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Preview process did not start.");
            SetHeadline("Hermes launch started in a separate window.", true);
        }
        catch (Exception error)
        {
            SetHeadline($"Could not launch Hermes: {error.GetType().Name}: {error.Message}", false);
        }
    }

    private void RequestCancel()
    {
        if (_cancellation is null || _cancellation.IsCancellationRequested) return;
        var answer = MessageBox.Show(this, "Cancelling stops the running preview job abruptly; a partly finished install may need Repair or Rollback. Cancel setup?", "Cancel setup",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;
        Enqueue("Cancellation requested.");
        _cancellation?.Cancel();
    }

    private void SelectImport()
    {
        using var dialog = new FolderBrowserDialog { Description = "Select optional HERMES_OVMS_IMPORT directory", UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) == DialogResult.OK) _importBox.Text = dialog.SelectedPath;
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_provisioningWhisper)
        {
            e.Cancel = true;
            _closeAfterRun = true;
            Enqueue("Window close requested; waiting for Whisper INT4 installation to finish.");
            return;
        }
        if (_cancellation is null) return;
        e.Cancel = true;
        _closeAfterRun = true;
        if (!_cancellation.IsCancellationRequested)
        {
            Enqueue("Window close requested; cancelling and waiting for preview shutdown confirmation.");
            _cancellation.Cancel();
        }
    }

    public async Task<bool> ConfirmAsync(ConsentKind kind, string title, string message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || IsDisposed || Disposing) return false;
        try
        {
            var approved = await InvokeAsync(() =>
                !cancellationToken.IsCancellationRequested &&
                _confirm(title,message), cancellationToken);
            approved &= !cancellationToken.IsCancellationRequested;
            Enqueue($"{kind}: {(approved ? "approved" : "declined")}.");
            return approved;
        }
        catch (OperationCanceledException) { return false; }
    }

    private void Enqueue(string message)
    {
        var line = SetupDiagnosticSanitizer.SanitizeLine(message);
        lock (_pendingGate)
        {
            _pending.Enqueue(line);
            _pendingCharacters += line.Length;
            while (_pending.Count > MaxPendingLines || _pendingCharacters > MaxLogCharacters)
            {
                _pendingCharacters -= _pending.Dequeue().Length;
                _droppedLines++;
            }
        }
    }

    private void FlushLog()
    {
        string[] lines;
        long dropped;
        lock (_pendingGate)
        {
            lines = [.. _pending];
            dropped = _droppedLines;
            _pending.Clear();
            _pendingCharacters = 0;
            _droppedLines = 0;
        }
        if (dropped > 0) lines = [$"[{dropped} earlier pending log line(s) omitted]", .. lines];
        if (lines.Length == 0) return;
        _log.AppendRange(lines.Select(line => $"[{DateTimeOffset.Now:HH:mm:ss}] {line}{Environment.NewLine}"));
        _logBox.Text = _log.GetText();
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.ScrollToCaret();
    }

    private sealed class LogProgress(GuidedSetupForm form) : IProgress<string>
    {
        public void Report(string value) => form.Enqueue(value);
    }
}

internal static class GuidedSetupDefaults
{
    internal static GuidedSetupServices Create(IUserConsent consent) => new(
        new PreviewProcessRunner(),
        new DeveloperLockVerifier(),
        new WindowsHermesDetector(),
        new HermesDesktopAcquirer(),
        new ConfigurationIsolatedHomeInspector(),
        new EnvironmentStockProfileMonitor(),
        new WindowsProcessObserver(),
        consent,
        PreviewLayout.Default);
}
