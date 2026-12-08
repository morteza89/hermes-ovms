using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.RuntimeManager;

// ManagerSha256 must come from independent provisioning of this manager build; it is verified here, never derived.
public sealed record WorkerLaunch(string Launcher, IReadOnlyList<string> Arguments, string WorkerImage, string HermesHome,
    string ManagerSha256, TimeSpan DiscoveryTimeout)
{
    public bool InteractiveConsole { get; init; }

    internal void Validate()
    {
        static bool Local(string path) => Path.IsPathFullyQualified(path) && Regex.IsMatch(path, @"\A[A-Za-z]:\\") &&
            string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase);
        if (!Local(Launcher) || !Launcher.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(Launcher) ||
            !Local(WorkerImage) || !WorkerImage.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(WorkerImage) ||
            !Local(HermesHome) || !Directory.Exists(HermesHome) || !Regex.IsMatch(ManagerSha256, @"\A[0-9a-f]{64}\z") ||
            Arguments.Any(argument => argument.Contains('\0')) || DiscoveryTimeout <= TimeSpan.Zero || DiscoveryTimeout > TimeSpan.FromMinutes(2))
            throw new ArgumentException("Rejected worker launch.");
    }
}

public sealed class WorkerEnrollment : IAsyncDisposable
{
    public const string RecordName = "ovms-worker-enrollment.json";
    public const string LlmRecordName = "ovms-llm-worker-enrollment.json";
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private readonly object gate = new();
    private readonly KernelHandle job;
    private readonly Process launcher;
    private readonly Process worker;
    private readonly string record;
    private readonly CancellationTokenSource stop = new();
    private byte[]? content;
    private bool revoked;
    private int disposed;

    private WorkerEnrollment(ServiceSupervisor service, ServiceKind kind, KernelHandle job, Process launcher, Process worker, string record)
    {
        this.job = job; this.launcher = launcher; this.worker = worker; this.record = record;
        var pipe = new WorkerPipe(service, worker, kind);
        Service = kind;
        Instance = pipe.Instance;
        Completion = RunAsync(pipe);
    }

    public ServiceKind Service { get; }
    public Guid Instance { get; }
    public int LauncherId => launcher.Id;
    public int WorkerId => worker.Id;
    public Task Completion { get; }

    public static string RecordNameFor(ServiceKind kind) => kind switch
    {
        ServiceKind.Whisper => RecordName,
        ServiceKind.Llm => LlmRecordName,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static Task<WorkerEnrollment> StartAsync(ServiceSupervisor service, WorkerLaunch launch, CancellationToken cancellation) =>
        StartAsync(service, launch, ServiceKind.Whisper, cancellation);

    public static async Task<WorkerEnrollment> StartAsync(ServiceSupervisor service, WorkerLaunch launch, ServiceKind kind, CancellationToken cancellation)
    {
        launch.Validate();
        var recordName = RecordNameFor(kind);
        if (service.Service != kind) throw new ArgumentException("Worker kind does not match the supervised service.", nameof(kind));
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Worker enrollment requires a 64-bit manager.");
        var record = Path.Combine(launch.HermesHome, recordName);
        if (Path.Exists(record)) throw new InvalidOperationException("Existing worker enrollment.");
        using var self = Process.GetCurrentProcess();
        var image = ImagePath(self.SafeHandle);
        if (!string.Equals(Digest(image), launch.ManagerSha256, StringComparison.Ordinal))
            throw new InvalidOperationException("Manager image does not match its provisioned digest.");
        long created = CreationTime(self.SafeHandle);
        cancellation.ThrowIfCancellationRequested();

        var job = CreateJob();
        Process? launcher = null, worker = null;
        try
        {
            launcher = Launch(job, launch);
            worker = await DiscoverAsync(job, launcher, launch, self.SessionId, cancellation);
        }
        catch
        {
            TerminateJobObject(job, 1); job.Dispose(); launcher?.Dispose(); worker?.Dispose();
            throw;
        }
        var enrollment = new WorkerEnrollment(service, kind, job, launcher!, worker!, record);
        try { enrollment.Publish(image, created, launch.ManagerSha256); }
        catch { await enrollment.DisposeAsync(); throw; }
        return enrollment;
    }

    private async Task RunAsync(WorkerPipe pipe)
    {
        try { await pipe.ServeAsync(stop.Token); }
        finally { Revoke(); }
    }

    private void Publish(string image, long created, string sha256)
    {
        // The Whisper record stays byte-compatible with existing resolvers; other kinds name their service explicitly.
        var bytes = Service == ServiceKind.Whisper
            ? JsonSerializer.SerializeToUtf8Bytes(new { version = 1, worker = worker.Id, pid = Environment.ProcessId, created, image, sha256,
                instance = Instance.ToString("N") })
            : JsonSerializer.SerializeToUtf8Bytes(new { version = 1, service = "llm", worker = worker.Id, pid = Environment.ProcessId, created, image, sha256,
                instance = Instance.ToString("N") });
        var temp = record + "." + Guid.NewGuid().ToString("N") + ".tmp";
        lock (gate)
        {
            if (revoked) throw new InvalidOperationException("Worker enrollment ended before publication.");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes); stream.Flush(true); }
                File.Move(temp, record, overwrite: false);
                content = bytes;
            }
            finally { File.Delete(temp); }
        }
    }

    private void Revoke()
    {
        lock (gate)
        {
            revoked = true;
            if (content == null) return;
            // A concurrent plugin read can briefly block deletion; a remaining record still names a dead pipe and fails closed.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (File.ReadAllBytes(record).AsSpan().SequenceEqual(content)) File.Delete(record);
                    break;
                }
                catch (FileNotFoundException) { break; }
                catch (IOException) { Thread.Sleep(20); }
            }
            content = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Revoke();
        stop.Cancel();
        await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TerminateJobObject(job, 1);
        try { await Task.WhenAll(worker.WaitForExitAsync(), launcher.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { job.Dispose(); launcher.Dispose(); worker.Dispose(); stop.Dispose(); }
    }

    private static KernelHandle CreateJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw new Win32Exception(); }
        var limits = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } };
        if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimit>())) { var error = new Win32Exception(); job.Dispose(); throw error; }
        return job;
    }

    private static Process Launch(KernelHandle job, WorkerLaunch launch)
    {
        var line = new StringBuilder();
        Quote(line, launch.Launcher);
        foreach (var argument in launch.Arguments) Quote(line.Append(' '), argument);
        var block = new StringBuilder();
        foreach (var (key, value) in LaunchEnvironment(launch)) block.Append(key).Append('=').Append(value).Append('\0');
        var environment = Marshal.StringToHGlobalUni(block.Append('\0').ToString());
        try
        {
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            uint flags = 0x4 | 0x400 | (launch.InteractiveConsole ? 0u : 0x08000000);
            ProcessInformation information;
            if (launch.InteractiveConsole && GetConsoleCP() != 0)
                information = CreateInteractiveProcess(launch, line, environment, flags);
            else if (!CreateProcessW(launch.Launcher, line, IntPtr.Zero, IntPtr.Zero, false, flags, environment,
                Path.GetDirectoryName(launch.Launcher)!, ref startup, out information)) throw new Win32Exception();
            using var process = new KernelHandle(information.Process);
            using var thread = new KernelHandle(information.Thread);
            Process? launched = null;
            try
            {
                if (!AssignProcessToJobObject(job, process)) throw new Win32Exception();
                launched = Process.GetProcessById(information.ProcessId);
                _ = launched.SafeHandle;
                if (ResumeThread(thread) == uint.MaxValue) throw new Win32Exception();
                return launched;
            }
            catch { TerminateProcess(process, 1); launched?.Dispose(); throw; }
        }
        finally { Marshal.FreeHGlobal(environment); }
    }

    private static ProcessInformation CreateInteractiveProcess(WorkerLaunch launch, StringBuilder line, IntPtr environment, uint flags)
    {
        var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = true };
        using var input = CreateFileW("CONIN$", 0xc0000000, 3, ref security, 3, 0, IntPtr.Zero);
        if (input.IsInvalid) throw new Win32Exception();
        using var output = CreateFileW("CONOUT$", 0xc0000000, 3, ref security, 3, 0, IntPtr.Zero);
        if (output.IsInvalid) throw new Win32Exception();
        IntPtr attributes = IntPtr.Zero, handles = IntPtr.Zero;
        bool ready = false;
        try
        {
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
            ready = true;
            handles = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(handles, input.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, output.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20002, handles, (IntPtr)(IntPtr.Size * 2), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100,
                    StdInput = input.DangerousGetHandle(), StdOutput = output.DangerousGetHandle(), StdError = output.DangerousGetHandle() },
                Attributes = attributes,
            };
            if (!CreateProcessInteractiveW(launch.Launcher, line, IntPtr.Zero, IntPtr.Zero, true, flags | 0x80000, environment,
                Path.GetDirectoryName(launch.Launcher)!, ref startup, out var information)) throw new Win32Exception();
            return information;
        }
        finally
        {
            if (ready) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(handles);
        }
    }

    // Derived from the OS and the validated launch only; nothing is copied from the manager environment.
    private static SortedDictionary<string, string> LaunchEnvironment(WorkerLaunch launch)
    {
        var system = Environment.SystemDirectory;
        if (!Path.IsPathFullyQualified(system) || Path.GetDirectoryName(system) is not { } windows)
            throw new InvalidOperationException("Expected the native Windows system directory.");
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Set(string key, string? value) { if (!string.IsNullOrEmpty(value) && !value.Contains('\0')) variables[key] = value; }
        void Folder(string key, Environment.SpecialFolder folder) =>
            Set(key, Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));

        Set("SystemRoot", windows);
        Set("WINDIR", windows);
        Set("SystemDrive", Path.GetPathRoot(windows)?.TrimEnd('\\'));
        Set("ComSpec", Path.Combine(system, "cmd.exe"));
        Set("PATHEXT", ".COM;.EXE;.BAT;.CMD");
        Set("PATH", string.Join(';', new[] { system, windows, Path.Combine(system, "Wbem"),
            Path.GetDirectoryName(launch.Launcher)!, Path.GetDirectoryName(launch.WorkerImage)! }
            .Where(entry => !entry.Contains(';')).Distinct(StringComparer.OrdinalIgnoreCase)));
        Set("OS", "Windows_NT");
        Set("PROCESSOR_ARCHITECTURE", RuntimeInformation.OSArchitecture switch
            { Architecture.X64 => "AMD64", Architecture.Arm64 => "ARM64", _ => null });
        Set("NUMBER_OF_PROCESSORS", Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Set("COMPUTERNAME", Environment.MachineName);
        Set("USERNAME", Environment.UserName);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        Set("TEMP", temp);
        Set("TMP", temp);
        Folder("USERPROFILE", Environment.SpecialFolder.UserProfile);
        if (variables.TryGetValue("USERPROFILE", out var profile) && Regex.IsMatch(profile, @"\A[A-Za-z]:\\"))
        {
            Set("HOMEDRIVE", profile[..2]);
            Set("HOMEPATH", profile[2..]);
        }
        Folder("APPDATA", Environment.SpecialFolder.ApplicationData);
        Folder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
        Folder("ProgramData", Environment.SpecialFolder.CommonApplicationData);
        Folder("ALLUSERSPROFILE", Environment.SpecialFolder.CommonApplicationData);
        Folder("ProgramFiles", Environment.SpecialFolder.ProgramFiles);
        Folder("ProgramW6432", Environment.SpecialFolder.ProgramFiles);
        Folder("ProgramFiles(x86)", Environment.SpecialFolder.ProgramFilesX86);
        Folder("CommonProgramFiles", Environment.SpecialFolder.CommonProgramFiles);
        Folder("CommonProgramW6432", Environment.SpecialFolder.CommonProgramFiles);
        Folder("CommonProgramFiles(x86)", Environment.SpecialFolder.CommonProgramFilesX86);
        variables["HERMES_HOME"] = launch.HermesHome;
        return variables;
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

    private static async Task<Process> DiscoverAsync(KernelHandle job, Process launcher, WorkerLaunch launch, int session, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        Process? candidate = null;
        var since = TimeSpan.Zero;
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var matches = new List<int>();
                foreach (int id in Members(job))
                {
                    using var member = OpenProcess(0x101000, false, id);
                    if (member.IsInvalid) { if (Marshal.GetLastPInvokeError() == 87) continue; throw new Win32Exception(); }
                    if (!IsProcessInJob(member, job, out bool inside)) throw new Win32Exception();
                    if (inside && WaitForSingleObject(member, 0) != 0 &&
                        string.Equals(ImagePath(member), launch.WorkerImage, StringComparison.OrdinalIgnoreCase)) matches.Add(id);
                }
                if (matches.Count > 1) throw new InvalidOperationException("Ambiguous Hermes worker.");
                if (matches.Count == 0) { candidate?.Dispose(); candidate = null; }
                else if (candidate?.Id != matches[0])
                {
                    candidate?.Dispose(); candidate = null;
                    candidate = Process.GetProcessById(matches[0]);
                    _ = candidate.SafeHandle;
                    since = clock.Elapsed;
                }
                if (candidate != null && clock.Elapsed - since >= Settle)
                {
                    if (!IsProcessInJob(candidate.SafeHandle, job, out bool inside) || !inside || candidate.HasExited ||
                        candidate.SessionId != session || !string.Equals(ImagePath(candidate.SafeHandle), launch.WorkerImage, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Hermes worker identity changed.");
                    return candidate;
                }
                if (candidate == null && launcher.HasExited) throw new InvalidOperationException("Launcher exited before worker enrollment.");
                if (clock.Elapsed >= launch.DiscoveryTimeout) throw new InvalidOperationException("Hermes worker discovery deadline.");
                await Task.Delay(25, cancellation);
            }
        }
        catch { candidate?.Dispose(); throw; }
    }

    private static int[] Members(KernelHandle job)
    {
        var buffer = new byte[8 + 8 * 256];
        if (!QueryInformationJobObject(job, 3, buffer, buffer.Length, IntPtr.Zero)) throw new InvalidOperationException("Unbounded worker job.");
        int assigned = BitConverter.ToInt32(buffer, 0), listed = BitConverter.ToInt32(buffer, 4);
        if (assigned != listed || listed is < 0 or > 256) throw new InvalidOperationException("Unbounded worker job.");
        return Enumerable.Range(0, listed).Select(index => checked((int)BitConverter.ToUInt64(buffer, 8 + 8 * index))).ToArray();
    }

    private static string ImagePath(SafeHandle process)
    {
        var buffer = new char[32768];
        int size = buffer.Length;
        if (!QueryFullProcessImageNameW(process, 0, buffer, ref size)) throw new Win32Exception();
        return new string(buffer, 0, size);
    }

    private static long CreationTime(SafeHandle process) =>
        GetProcessTimes(process, out long created, out _, out _, out _) ? created : throw new Win32Exception();

    private static string Digest(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public KernelHandle() : base(true) { }
        internal KernelHandle(IntPtr handle) : base(true) { SetHandle(handle); }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadTransfer, WriteTransfer, OtherTransfer;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Size; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32")] private static extern uint GetConsoleCP();
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, ref SecurityAttributes security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern KernelHandle CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(KernelHandle job, int type, ref ExtendedLimit limits, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(KernelHandle job, int type, [Out] byte[] buffer, int size, IntPtr returned);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(KernelHandle job, KernelHandle process);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateJobObject(KernelHandle job, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool IsProcessInJob(SafeHandle process, KernelHandle job, out bool result);
    [DllImport("kernel32", SetLastError = true)] private static extern KernelHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32", SetLastError = true)] private static extern uint WaitForSingleObject(SafeHandle handle, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(KernelHandle thread);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateProcess(KernelHandle process, uint code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetProcessTimes(SafeHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeHandle process, int flags, [Out] char[] name, ref int size);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessInteractiveW(string application, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation information);
}
