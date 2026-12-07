using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.Setup;

internal interface IPreviewProcessRunner
{
    Task<PreviewProcessResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environmentVariables,
        IProgress<string> progress,
        CancellationToken cancellationToken);
}

internal sealed class PreviewProcessRunner : IPreviewProcessRunner
{
    private static readonly TimeSpan CancellationShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StreamDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ActiveProcessCheckInterval = TimeSpan.FromMilliseconds(100);

    private readonly IProcessContainment _containment;

    internal PreviewProcessRunner()
        : this(new WindowsKillOnCloseProcessContainment())
    {
    }

    internal PreviewProcessRunner(IProcessContainment containment)
    {
        _containment = containment ?? throw new ArgumentNullException(nameof(containment));
    }

    public async Task<PreviewProcessResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environmentVariables,
        IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var variable in environmentVariables)
        {
            if (variable.Value is null)
            {
                startInfo.Environment.Remove(variable.Key);
                continue;
            }

            startInfo.Environment[variable.Key] = variable.Value;
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var stdout = new SanitizedLineBuffer(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets(startInfo.Environment));
        var stderr = new SanitizedLineBuffer(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets(startInfo.Environment));

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start preview process.");
        }

        IProcessContainmentLease? containmentLease = null;
        try
        {
            containmentLease = _containment.AttachToProcess(process, progress);
        }
        catch (Exception ex)
        {
            progress.Report("Terminating preview process because containment setup failed.");
            TryTerminateProcess(process);
            throw new InvalidOperationException("Preview process containment could not be established; process was terminated.", ex);
        }

        using (containmentLease)
        {
            progress.Report(BuildSafeExecutionMessage(executablePath, arguments));
            using var streamCancellation = new CancellationTokenSource();
            var outputClosed = ReadBoundedLinesAsync(process.StandardOutput, stdout, progress, "OUT", streamCancellation.Token);
            var errorClosed = ReadBoundedLinesAsync(process.StandardError, stderr, progress, "ERR", streamCancellation.Token);

            try
            {
                try
                {
                    await WaitForRootExitAsync(process, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    progress.Report("Cancellation requested. Abruptly terminating the containment job to stop preview descendants.");
                    var cleanup = await TerminateContainmentAndConfirmCleanupAsync(containmentLease, progress);
                    if (!cleanup.Confirmed)
                    {
                        progress.Report("Cancellation could not prove that all contained processes exited within the shutdown window.");
                    }

                    var streamsDrained = await WaitForStreamsAsync(outputClosed, errorClosed);
                    if (!streamsDrained)
                    {
                        progress.Report("Cancellation completed before all output streams were drained.");
                    }

                    var mayRemain = !cleanup.Confirmed || !streamsDrained;
                    return PreviewProcessResult.Cancelled(stdout.ToArray(), stderr.ToArray(), processMayRemain: mayRemain);
                }

                var streamsClosed = await WaitForStreamsAsync(outputClosed, errorClosed);
                if (!streamsClosed)
                {
                    progress.Report("Process exited, but redirected stream shutdown timed out. Triggering abrupt recovery of the containment job.");
                    var cleanup = await TerminateContainmentAndConfirmCleanupAsync(containmentLease, progress);
                    if (!cleanup.Confirmed)
                    {
                        progress.Report("Recovery could not prove that all contained processes exited.");
                    }

                    return new PreviewProcessResult(-1, false, true, stdout.ToArray(), stderr.ToArray());
                }

                return new PreviewProcessResult(process.ExitCode, false, false, stdout.ToArray(), stderr.ToArray());
            }
            finally
            {
                streamCancellation.Cancel();
                await ObserveStreamShutdownAsync(outputClosed, errorClosed);
            }
        }
    }

    internal static string BuildSafeExecutionMessage(string executablePath, IReadOnlyList<string> arguments)
    {
        var executableName = SetupDiagnosticSanitizer.DescribePath(executablePath);
        var action = arguments.Count > 0 ? arguments[0] : "<none>";
        return SetupDiagnosticSanitizer.SanitizeLine($"Executing {executableName} action '{action}' with {arguments.Count} argument(s).");
    }

    internal static async Task ReadBoundedLinesAsync(
        TextReader reader,
        SanitizedLineBuffer lines,
        IProgress<string> progress,
        string streamName,
        CancellationToken cancellationToken)
    {
        var chunk = new char[4096];
        var line = new StringBuilder();
        var afterCarriageReturn = false;
        var withheld = false;
        while (true)
        {
            var count = await reader.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                if (!withheld && line.Length > 0)
                {
                    ReportLine();
                }

                return;
            }

            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (withheld)
                {
                    continue;
                }

                var character = chunk[index];
                if (character == '\n' && afterCarriageReturn)
                {
                    afterCarriageReturn = false;
                    continue;
                }

                afterCarriageReturn = character == '\r';
                if (character is '\r' or '\n')
                {
                    ReportLine();
                }
                else if (line.Length == SetupDiagnosticSanitizer.MaxInputLineLength)
                {
                    withheld = true;
                    line.Clear();
                    progress.Report($"{streamName}  {lines.Add("[remaining stream withheld: physical line exceeds the Setup input limit]")}");
                }
                else
                {
                    line.Append(character);
                }
            }
        }

        void ReportLine()
        {
            var sanitized = lines.Add(line.ToString());
            line.Clear();
            progress.Report($"{streamName}  {sanitized}");
        }
    }

    private static async Task ObserveStreamShutdownAsync(Task outputClosed, Task errorClosed)
    {
        var streams = Task.WhenAll(outputClosed, errorClosed);
        try
        {
            await streams.WaitAsync(StreamDrainTimeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        catch (TimeoutException)
        {
            _ = streams.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static void TryTerminateProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch
        {
            // Best-effort cleanup path; callers handle safety outcomes.
        }
    }

    private static async Task<ContainmentCleanupResult> TerminateContainmentAndConfirmCleanupAsync(IProcessContainmentLease containmentLease, IProgress<string> progress)
    {
        if (!containmentLease.TryTerminate(progress, out var terminateError))
        {
            if (!string.IsNullOrWhiteSpace(terminateError))
            {
                progress.Report(terminateError);
            }

            return ContainmentCleanupResult.NotConfirmed;
        }

        var cleanupResult = await containmentLease.WaitForNoActiveProcessesAsync(CancellationShutdownTimeout, ActiveProcessCheckInterval);
        if (cleanupResult.Confirmed)
        {
            progress.Report("Containment cleanup confirmed: active process count reached zero.");
            return cleanupResult;
        }

        if (cleanupResult.QueryErrorCode is int queryError)
        {
            progress.Report($"Containment cleanup check failed (Win32 {queryError}); active process count could not be verified.");
            return cleanupResult;
        }

        if (cleanupResult.ActiveProcessCount is int remaining)
        {
            progress.Report($"Containment cleanup timed out with {remaining} active process(es) still reported.");
            return cleanupResult;
        }

        progress.Report("Containment cleanup timed out before active process count reached zero.");
        return cleanupResult;
    }

    private static Task WaitForRootExitAsync(Process process, CancellationToken cancellationToken)
    {
        if (process.HasExited)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? handler = null;
        CancellationTokenRegistration registration = default;

        handler = (_, _) => tcs.TrySetResult();
        process.Exited += handler;

        if (cancellationToken.CanBeCanceled)
        {
            registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        }

        if (process.HasExited)
        {
            process.Exited -= handler;
            registration.Dispose();
            return Task.CompletedTask;
        }

        return AwaitAndCleanupAsync(process, handler, registration, tcs.Task);

        static async Task AwaitAndCleanupAsync(
            Process process,
            EventHandler handler,
            CancellationTokenRegistration registration,
            Task waitTask)
        {
            try
            {
                await waitTask;
            }
            finally
            {
                process.Exited -= handler;
                registration.Dispose();
            }
        }
    }

    private static async Task<bool> WaitForStreamsAsync(Task outputClosed, Task errorClosed)
    {
        try
        {
            await Task.WhenAll(outputClosed, errorClosed).WaitAsync(StreamDrainTimeout);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }
}

internal interface IProcessContainment
{
    IProcessContainmentLease AttachToProcess(Process process, IProgress<string> progress);
}

internal interface IProcessContainmentLease : IDisposable
{
    bool TryTerminate(IProgress<string> progress, out string? error);

    Task<ContainmentCleanupResult> WaitForNoActiveProcessesAsync(TimeSpan timeout, TimeSpan pollInterval);
}

internal sealed class WindowsKillOnCloseProcessContainment : IProcessContainment
{
    public IProcessContainmentLease AttachToProcess(Process process, IProgress<string> progress)
    {
        progress.Report("Containment note: Windows job assignment occurs immediately after CreateProcess; descendants spawned before assignment may escape containment.");

        var jobHandle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (jobHandle.IsInvalid)
        {
            var createError = Marshal.GetLastWin32Error();
            jobHandle.Dispose();
            throw new Win32Exception(createError, $"CreateJobObject failed with Win32 error {createError}.");
        }

        if (!NativeMethods.EnableKillOnClose(jobHandle, out var error))
        {
            jobHandle.Dispose();
            throw new Win32Exception(error, $"SetInformationJobObject failed with Win32 error {error}.");
        }

        if (!NativeMethods.AssignProcessToJobObject(jobHandle, process.SafeHandle))
        {
            var assignmentError = Marshal.GetLastWin32Error();
            jobHandle.Dispose();
            throw new Win32Exception(assignmentError, $"AssignProcessToJobObject failed with Win32 error {assignmentError}.");
        }

        progress.Report("Kill-on-close job containment active for the started preview process and descendants assigned by Windows.");
        return new WindowsJobContainmentLease(jobHandle);
    }

    private sealed class WindowsJobContainmentLease : IProcessContainmentLease
    {
        private readonly SafeJobHandle _jobHandle;

        internal WindowsJobContainmentLease(SafeJobHandle jobHandle)
        {
            _jobHandle = jobHandle;
        }

        public bool TryTerminate(IProgress<string> progress, out string? error)
        {
            if (NativeMethods.TerminateJobObject(_jobHandle, 1))
            {
                error = null;
                progress.Report("Issued TerminateJobObject for abrupt containment cleanup.");
                return true;
            }

            var terminateError = Marshal.GetLastWin32Error();
            error = $"TerminateJobObject failed with Win32 error {terminateError}.";
            return false;
        }

        public async Task<ContainmentCleanupResult> WaitForNoActiveProcessesAsync(TimeSpan timeout, TimeSpan pollInterval)
        {
            var started = Stopwatch.StartNew();

            while (true)
            {
                if (!NativeMethods.TryQueryActiveProcessCount(_jobHandle, out var activeProcesses, out var queryError))
                {
                    return new ContainmentCleanupResult(false, null, queryError);
                }

                if (activeProcesses == 0)
                {
                    return new ContainmentCleanupResult(true, 0, null);
                }

                if (started.Elapsed >= timeout)
                {
                    return new ContainmentCleanupResult(false, (int)activeProcesses, null);
                }

                await Task.Delay(pollInterval);
            }
        }

        public void Dispose() => _jobHandle.Dispose();
    }

    private static class NativeMethods
    {
        private const uint JobObjectBasicAccountingInformationClass = 1;
        private const uint JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern SafeJobHandle CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetInformationJobObject(SafeJobHandle hJob, uint jobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool AssignProcessToJobObject(SafeJobHandle job, SafeHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool QueryInformationJobObject(SafeJobHandle hJob, uint jobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength, out uint lpReturnLength);

        internal static bool EnableKillOnClose(SafeJobHandle job, out int error)
        {
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                }
            };

            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var memory = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, memory, false);
                if (SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, memory, (uint)size))
                {
                    error = 0;
                    return true;
                }

                error = Marshal.GetLastWin32Error();
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        internal static bool TryQueryActiveProcessCount(SafeJobHandle job, out uint activeProcessCount, out int error)
        {
            var size = Marshal.SizeOf<JobObjectBasicAccountingInformation>();
            var memory = Marshal.AllocHGlobal(size);
            try
            {
                if (QueryInformationJobObject(job, JobObjectBasicAccountingInformationClass, memory, (uint)size, out _))
                {
                    var info = Marshal.PtrToStructure<JobObjectBasicAccountingInformation>(memory);
                    activeProcessCount = info.ActiveProcesses;
                    error = 0;
                    return true;
                }

                activeProcessCount = 0;
                error = Marshal.GetLastWin32Error();
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicAccountingInformation
        {
            internal long TotalUserTime;
            internal long TotalKernelTime;
            internal long ThisPeriodTotalUserTime;
            internal long ThisPeriodTotalKernelTime;
            internal uint TotalPageFaultCount;
            internal uint TotalProcesses;
            internal uint ActiveProcesses;
            internal uint TotalTerminatedProcesses;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            internal long PerProcessUserTimeLimit;
            internal long PerJobUserTimeLimit;
            internal uint LimitFlags;
            internal nuint MinimumWorkingSetSize;
            internal nuint MaximumWorkingSetSize;
            internal uint ActiveProcessLimit;
            internal nuint Affinity;
            internal uint PriorityClass;
            internal uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            internal ulong ReadOperationCount;
            internal ulong WriteOperationCount;
            internal ulong OtherOperationCount;
            internal ulong ReadTransferCount;
            internal ulong WriteTransferCount;
            internal ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            internal JobObjectBasicLimitInformation BasicLimitInformation;
            internal IoCounters IoInfo;
            internal nuint ProcessMemoryLimit;
            internal nuint JobMemoryLimit;
            internal nuint PeakProcessMemoryUsed;
            internal nuint PeakJobMemoryUsed;
        }
    }
}

internal readonly record struct ContainmentCleanupResult(bool Confirmed, int? ActiveProcessCount, int? QueryErrorCode)
{
    internal static readonly ContainmentCleanupResult NotConfirmed = new(false, null, null);
}

internal sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private SafeJobHandle()
        : base(ownsHandle: true)
    {
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    protected override bool ReleaseHandle() => CloseHandle(handle);
}
