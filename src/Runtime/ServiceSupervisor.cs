using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.RuntimeManager;

public sealed class RuntimeLog
{
    private readonly Queue<(string Destination, RuntimeEvent Event)> entries = new();
    internal void Write(string destination, RuntimeEvent entry)
    {
        lock (entries) { if (entries.Count == 512) entries.Dequeue(); entries.Enqueue((destination, entry)); }
    }
    public (string Destination, RuntimeEvent Event)[] Snapshot() { lock (entries) return entries.ToArray(); }
}

public sealed class ServiceSupervisor : IOvmsLifecycle, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly ServiceDefinition config;
    private readonly IRuntimeApproval approval;
    private readonly RuntimeLog log;
    private CancellationTokenSource? lifetime;
    private Task worker = Task.CompletedTask;
    private Process? child;
    private EndpointGeneration? endpoint;
    private ServiceState state;
    private bool disposed;
    private bool cleanupFaulted;
    private string? cleanupFaultReason;

    // Test-only seams, assigned by tests/runtime via reflection; null in production.
    private static Action<int, SafeHandle, SafeHandle>? launchObserved = null;
    private static Action<string>? cleanupFault = null;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private static readonly IntPtr ProcThreadAttributeHandleList = 0x00020002;
    private static readonly IntPtr ProcThreadAttributeJobList = 0x0002000D;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;

    public ServiceSupervisor(ServiceDefinition config, IRuntimeApproval approval, RuntimeLog log)
    {
        config.Validate();
        this.config = config; this.approval = approval; this.log = log;
    }

    public ServiceState State { get { lock (gate) return state; } }
    public (int Pid, DateTime StartedUtc, string Image) ObserveReadyChild(EndpointGeneration expected)
    {
        lock (gate)
        {
            if(Current!=expected || child is not {HasExited:false} process || process.MainModule?.FileName is not {} image ||
                !image.Equals(config.Executable,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Ready child changed.");
            return (process.Id,process.StartTime.ToUniversalTime(),image);
        }
    }
    public EndpointGeneration? Current { get { lock (gate) return state == ServiceState.Ready && child is { HasExited: false } ? endpoint : null; } }

    public bool ApprovesPeer(EndpointGeneration candidate, Socket socket)
    {
        lock (gate)
        {
            try { return Current is { } current && current == candidate && child != null && EndpointIdentity.Matches(child, socket, config.RestPort); }
            catch (Exception error) when (error is SocketException or InvalidOperationException) { return false; }
        }
    }

    public ServiceKind Service => config.Service;

    internal bool ApprovesWorkerConnection(EndpointGeneration candidate, Process worker, int localPort) =>
        ApprovesWorkerConnection(candidate, worker, localPort, ServiceKind.Whisper);

    internal bool ApprovesWorkerConnection(EndpointGeneration candidate, Process worker, int localPort, ServiceKind expected)
    {
        lock (gate) return config.Service == expected && Current == candidate && candidate.Service == expected && child != null &&
            EndpointIdentity.Matches(child, localPort, config.RestPort, worker);
    }

    private void Change(ServiceState next, RuntimeReason reason, int attempt)
    {
        lock (gate)
        {
            if (state == ServiceState.Stopping && next is not (ServiceState.Stopped or ServiceState.Failed)) return;
            state = next;
            log.Write(config.LogDestination, new(config.Service, state, reason, attempt));
        }
    }

    public async Task StartAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task run;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!worker.IsCompleted || child != null) throw new InvalidOperationException("Service already active.");
            if (cleanupFaulted)
            {
                Change(ServiceState.Failed, RuntimeReason.CleanupFailed, 0);
                throw new InvalidOperationException(cleanupFaultReason ?? "Service cannot restart after cleanup failure.");
            }
            lifetime?.Dispose(); lifetime = new();
            Change(ServiceState.Starting, RuntimeReason.Requested, 0);
            run = worker = Task.Run(() => MonitorAsync(ready, lifetime.Token));
        }
        try { await ready.Task.WaitAsync(cancellation); }
        catch (OperationCanceledException) { lock (gate) { if (worker == run) RequestStop(); } await run; throw; }
    }

    private void RequestStop()
    {
        if (!worker.IsCompleted && state != ServiceState.Stopping)
        {
            Change(ServiceState.Stopping, RuntimeReason.Requested, 0);
            lifetime!.Cancel();
        }
    }

    public async Task StopAsync(CancellationToken cancellation)
    {
        Task run;
        lock (gate) { RequestStop(); run = worker; }
        await run.WaitAsync(cancellation);
        lock (gate)
        {
            if (worker != run) return;
            if (child != null) throw new InvalidOperationException("Process cleanup incomplete.");
            if (state != ServiceState.Stopped && !cleanupFaulted) Change(ServiceState.Stopped, RuntimeReason.Reaped, 0);
        }
    }

    public Task<bool> IsRunningAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult(child is { HasExited: false });
    }

    private static bool PortFree(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try { socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); return true; }
        catch (SocketException) { return false; }
    }

    private async Task MonitorAsync(TaskCompletionSource ready, CancellationToken token)
    {
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (!approval.Allows(config)) { Change(ServiceState.Failed, RuntimeReason.LaunchFailed, attempt); break; }
                if (!PortFree(config.RestPort) || !PortFree(config.GrpcPort)) { Change(ServiceState.Failed, RuntimeReason.PortOccupied, attempt); break; }
                Change(ServiceState.Starting, RuntimeReason.Requested, attempt);
                var failure = await SuperviseAsync(LaunchInKillOnCloseJob(config.LaunchInfo()), attempt, ready, token);
                Change(ServiceState.Degraded, failure, attempt);
                if (attempt >= config.Restarts) { Change(ServiceState.Failed, RuntimeReason.Exhausted, attempt); break; }
                Change(ServiceState.Degraded, RuntimeReason.Retry, attempt);
                await Task.Delay(config.Backoff * (1 << attempt), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            lock (gate) Change(ServiceState.Failed, child == null && !cleanupFaulted ? RuntimeReason.LaunchFailed : RuntimeReason.CleanupFailed, 0);
        }
        finally
        {
            lock (gate)
            {
                if (token.IsCancellationRequested && child == null && !cleanupFaulted) { Change(ServiceState.Stopped, RuntimeReason.Reaped, 0); ready.TrySetCanceled(); }
                else ready.TrySetException(new InvalidOperationException("Service did not reach readiness."));
            }
        }
    }

    private async Task<RuntimeReason> SuperviseAsync(LaunchedProcess launched, int attempt, TaskCompletionSource ready, CancellationToken token)
    {
        var process = launched.Process;
        Task stdout = Task.CompletedTask, stderr = Task.CompletedTask;
        bool processExited = false;
        try
        {
            lock (gate) { child = process; endpoint = new(Guid.NewGuid(), config.Service, new($"http://127.0.0.1:{config.RestPort}/v1"), config.ModelAlias); }
            stdout = launched.StandardOutput.CopyToAsync(Stream.Null);
            stderr = launched.StandardError.CopyToAsync(Stream.Null);
            return await WatchAsync(process, attempt, ready, token);
        }
        finally
        {
            lock (gate) endpoint = null;
            // Every step runs regardless of earlier faults; the job close is the backstop that kills the whole tree.
            List<Exception> faults = [];
            try { await EndChildAsync(launched, token); } catch (Exception error) { faults.Add(error); }
            try { launched.CloseJob(); } catch (Exception error) { faults.Add(error); }
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                processExited = true;
                lock (gate) child = null;
                process.Dispose();
            }
            catch (Exception error) { faults.Add(error); }
            try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (TimeoutException error) when (processExited) { faults.Add(new TimeoutException("Timed out draining child output after process exit.", error)); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
            catch (Exception error) { faults.Add(error); }
            try { launched.DisposeStreams(); } catch (Exception error) { faults.Add(error); }
            if (faults.Count != 0)
            {
                lock (gate)
                {
                    cleanupFaulted = true;
                    cleanupFaultReason = "Service cleanup faulted; restart blocked. " + string.Join(" | ", faults.Select(error => error.GetType().Name + ": " + error.Message));
                }
                throw new InvalidOperationException("Process cleanup failed.", new AggregateException(faults));
            }
        }
    }

    private static async Task EndChildAsync(LaunchedProcess launched, CancellationToken token)
    {
        var process = launched.Process;
        try
        {
            if (!process.HasExited && token.IsCancellationRequested)
            {
                launched.StandardInput.Dispose();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(350)); } catch (TimeoutException) { }
            }
        }
        finally
        {
            cleanupFault?.Invoke("terminate");
            try { if (!process.HasExited) launched.TerminateTree(); }
            catch (Win32Exception) when (process.HasExited) { }
        }
    }

    private async Task<RuntimeReason> WatchAsync(Process process, int attempt, TaskCompletionSource ready, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        bool seenReady = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) return seenReady ? RuntimeReason.LostProcess : RuntimeReason.EarlyExit;
            var remaining = config.StartupTimeout - elapsed.Elapsed;
            if (!seenReady && remaining <= TimeSpan.Zero) return RuntimeReason.Deadline;
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(!seenReady && remaining < config.ProbeTimeout ? remaining : config.ProbeTimeout);
            bool healthy;
            try { healthy = await EndpointIdentity.ReadyAsync(config, process, probe.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { healthy = false; }
            if (healthy && !seenReady && !process.HasExited)
            {
                lock (gate) { token.ThrowIfCancellationRequested(); Change(ServiceState.Ready, RuntimeReason.ProbeAccepted, attempt); ready.TrySetResult(); }
                seenReady = true;
            }
            else if (!healthy && seenReady) return process.HasExited ? RuntimeReason.LostProcess : RuntimeReason.ProbeFailed;
            await Task.Delay(100, token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        try { await StopAsync(CancellationToken.None); }
        finally { lock (gate) lifetime?.Dispose(); }
    }

    private static LaunchedProcess LaunchInKillOnCloseJob(ProcessStartInfo info)
    {
        var job = CreateKillOnCloseJob();
        try
        {
            var environment = BuildEnvironmentBlock(info.Environment);
            try
            {
                var commandLine = BuildCommandLine(info.FileName, info.ArgumentList);
                CreatePipes(out var stdinRead, out var stdinWrite, out var stdoutRead, out var stdoutWrite, out var stderrRead, out var stderrWrite);
                IntPtr attributes = IntPtr.Zero, inherited = IntPtr.Zero, jobs = IntPtr.Zero;
                bool attributesReady = false, jobReferenced = false;
                try
                {
                    IntPtr size = IntPtr.Zero;
                    InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
                    attributes = Marshal.AllocHGlobal(size);
                    if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size)) throw new Win32Exception();
                    attributesReady = true;

                    // Exactly the three child pipe ends; nothing else inheritable in this process reaches the child.
                    inherited = Marshal.AllocHGlobal(IntPtr.Size * 3);
                    Marshal.WriteIntPtr(inherited, 0, stdinRead);
                    Marshal.WriteIntPtr(inherited, IntPtr.Size, stdoutWrite);
                    Marshal.WriteIntPtr(inherited, IntPtr.Size * 2, stderrWrite);
                    if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, inherited, IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception();

                    // No AssignProcessToJobObject fallback: if the OS rejects JOB_LIST the launch fails closed.
                    job.DangerousAddRef(ref jobReferenced);
                    jobs = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(jobs, job.DangerousGetHandle());
                    if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeJobList, jobs, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception();

                    var startup = new StartupInfoEx
                    {
                        StartupInfo = new StartupInfo
                        {
                            Size = Marshal.SizeOf<StartupInfoEx>(),
                            Flags = StartfUseStdHandles,
                            StdInput = stdinRead,
                            StdOutput = stdoutWrite,
                            StdError = stderrWrite,
                        },
                        AttributeList = attributes,
                    };
                    var flags = CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow | ExtendedStartupInfoPresent;
                    if (!CreateProcessW(info.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, environment,
                        info.WorkingDirectory, ref startup, out var processInfo))
                        throw new Win32Exception();

                    using var processHandle = new KernelHandle(processInfo.Process);
                    using var threadHandle = new KernelHandle(processInfo.Thread);
                    SafeFileHandle? stdinWriter = null;
                    SafeFileHandle? stdoutReader = null;
                    SafeFileHandle? stderrReader = null;
                    Process? process = null;
                    try
                    {
                        if (!IsProcessInJob(processHandle, job, out var member)) throw new Win32Exception();
                        if (!member) throw new InvalidOperationException("Child was not created inside its kill-on-close job.");
                        launchObserved?.Invoke(processInfo.ProcessId, processHandle, job);
                        process = Process.GetProcessById(processInfo.ProcessId);
                        _ = process.SafeHandle;
                        if (ResumeThread(threadHandle) == uint.MaxValue) throw new Win32Exception();

                        stdinWriter = new SafeFileHandle(stdinWrite, ownsHandle: true);
                        stdoutReader = new SafeFileHandle(stdoutRead, ownsHandle: true);
                        stderrReader = new SafeFileHandle(stderrRead, ownsHandle: true);
                        stdinWrite = stdoutRead = stderrRead = IntPtr.Zero;
                        return new LaunchedProcess(
                            process,
                            job,
                            new FileStream(stdinWriter, FileAccess.Write, 4096, false),
                            new FileStream(stdoutReader, FileAccess.Read, 4096, false),
                            new FileStream(stderrReader, FileAccess.Read, 4096, false));
                    }
                    catch
                    {
                        TerminateProcess(processHandle, 1);
                        process?.Dispose();
                        stdinWriter?.Dispose();
                        stdoutReader?.Dispose();
                        stderrReader?.Dispose();
                        throw;
                    }
                }
                finally
                {
                    if (jobReferenced) job.DangerousRelease();
                    if (attributesReady) DeleteProcThreadAttributeList(attributes);
                    if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
                    if (inherited != IntPtr.Zero) Marshal.FreeHGlobal(inherited);
                    if (jobs != IntPtr.Zero) Marshal.FreeHGlobal(jobs);
                    CloseIfNonZero(stdinRead);
                    CloseIfNonZero(stdoutWrite);
                    CloseIfNonZero(stderrWrite);
                    CloseIfNonZero(stdinWrite);
                    CloseIfNonZero(stdoutRead);
                    CloseIfNonZero(stderrRead);
                }
            }
            finally { Marshal.FreeHGlobal(environment); }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static KernelHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw new Win32Exception(); }
        var limits = new ExtendedLimitInformation { Basic = new BasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            var error = new Win32Exception();
            job.Dispose();
            throw error;
        }
        return job;
    }

    private static StringBuilder BuildCommandLine(string executable, ICollection<string> arguments)
    {
        var line = new StringBuilder();
        Quote(line, executable);
        foreach (var argument in arguments) Quote(line.Append(' '), argument);
        return line;
    }

    private static IntPtr BuildEnvironmentBlock(IDictionary<string, string?> variables)
    {
        var ordered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in variables)
        {
            if (string.IsNullOrEmpty(key) || key.Contains('\0') || value is null || value.Contains('\0')) continue;
            ordered[key] = value;
        }
        var block = new StringBuilder();
        foreach (var (key, value) in ordered) block.Append(key).Append('=').Append(value).Append('\0');
        return Marshal.StringToHGlobalUni(block.Append('\0').ToString());
    }

    private static void CreatePipes(out IntPtr stdinRead, out IntPtr stdinWrite, out IntPtr stdoutRead, out IntPtr stdoutWrite,
        out IntPtr stderrRead, out IntPtr stderrWrite)
    {
        stdinRead = stdinWrite = stdoutRead = stdoutWrite = stderrRead = stderrWrite = IntPtr.Zero;
        // Parent ends are never inheritable; child ends only become inheritable just before the handle-listed CreateProcess.
        var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = false };
        try
        {
            if (!CreatePipe(out stdinRead, out stdinWrite, ref attributes, 0) ||
                !CreatePipe(out stdoutRead, out stdoutWrite, ref attributes, 0) ||
                !CreatePipe(out stderrRead, out stderrWrite, ref attributes, 0))
                throw new Win32Exception();

            if (!SetHandleInformation(stdinRead, HandleFlagInherit, HandleFlagInherit) ||
                !SetHandleInformation(stdoutWrite, HandleFlagInherit, HandleFlagInherit) ||
                !SetHandleInformation(stderrWrite, HandleFlagInherit, HandleFlagInherit))
                throw new Win32Exception();
        }
        catch
        {
            CloseIfNonZero(stdinRead);
            CloseIfNonZero(stdinWrite);
            CloseIfNonZero(stdoutRead);
            CloseIfNonZero(stdoutWrite);
            CloseIfNonZero(stderrRead);
            CloseIfNonZero(stderrWrite);
            stdinRead = stdinWrite = stdoutRead = stdoutWrite = stderrRead = stderrWrite = IntPtr.Zero;
            throw;
        }
    }

    private static void Quote(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) { line.Append(argument); return; }
        line.Append('"');
        int slashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\') { slashes++; continue; }
            line.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character);
            slashes = 0;
        }
        line.Append('\\', slashes * 2).Append('"');
    }

    private static void CloseIfNonZero(IntPtr handle)
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    private sealed class LaunchedProcess
    {
        public LaunchedProcess(Process process, KernelHandle job, Stream standardInput, Stream standardOutput, Stream standardError)
        {
            Process = process;
            this.job = job;
            StandardInput = standardInput;
            StandardOutput = standardOutput;
            StandardError = standardError;
        }

        public Process Process { get; }
        public Stream StandardInput { get; }
        public Stream StandardOutput { get; }
        public Stream StandardError { get; }

        private readonly KernelHandle job;

        public void TerminateTree()
        {
            if (!TerminateJobObject(job, 1)) throw new Win32Exception();
        }

        public void CloseJob() => job.Dispose();

        public void DisposeStreams()
        {
            try { StandardInput.Dispose(); }
            finally
            {
                try { StandardOutput.Dispose(); }
                finally
                {
                    try { StandardError.Dispose(); }
                    finally { cleanupFault?.Invoke("streams"); }
                }
            }
        }
    }

    private sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public KernelHandle() : base(true) { }
        public KernelHandle(IntPtr handle) : base(true) { SetHandle(handle); }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int Columns;
        public int Rows;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved3;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public ulong IoInfoReadOperations;
        public ulong IoInfoWriteOperations;
        public ulong IoInfoOtherOperations;
        public ulong IoInfoReadTransfer;
        public ulong IoInfoWriteTransfer;
        public ulong IoInfoOtherTransfer;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern KernelHandle CreateJobObjectW(IntPtr security, string? name);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(KernelHandle job, int type, ref ExtendedLimitInformation limits, int size);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeHandle process, KernelHandle job, out bool result);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size,
        IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateJobObject(KernelHandle job, uint code);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint ResumeThread(SafeHandle thread);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateProcess(SafeHandle process, uint code);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr readPipe, out IntPtr writePipe, ref SecurityAttributes attributes, int size);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity,
        bool inheritHandles, uint flags, IntPtr environment, string? currentDirectory, ref StartupInfoEx startup, out ProcessInformation information);
}