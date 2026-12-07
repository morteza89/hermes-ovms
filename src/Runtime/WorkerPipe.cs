using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.RuntimeManager;

// Whisper keeps the original untagged frames; other kinds append a kind tag to every request so a client of one kind never matches another.
public sealed class WorkerPipe
{
    public const byte LlmTag = 0x4C;
    private readonly ServiceSupervisor service;
    private readonly Process worker;

    public WorkerPipe(ServiceSupervisor service, Process worker) : this(service, worker, ServiceKind.Whisper) { }

    public WorkerPipe(ServiceSupervisor service, Process worker, ServiceKind kind)
    {
        if (kind is not (ServiceKind.Whisper or ServiceKind.Llm) || service.Service != kind)
            throw new ArgumentException("Worker kind does not match the supervised service.", nameof(kind));
        this.service = service; this.worker = worker; Service = kind;
    }

    public ServiceKind Service { get; }
    private int HelloLength => Service == ServiceKind.Whisper ? 18 : 19;

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint access, uint mode, uint instances,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes security);

    private NamedPipeServerStream OpenLocal()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new RawSecurityDescriptor($"D:P(A;;GA;;;{identity.User!.Value})");
        var bytes = new byte[security.BinaryLength]; security.GetBinaryForm(bytes, 0);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + Name, 0x40080003, 0x0e, 1, 512, 512, 1000, ref attributes);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("Local pipe unavailable."); }
            try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { pin.Free(); }
    }

    public Guid Instance { get; } = Guid.NewGuid();
    public string Name => "HermesOvms-" + Instance.ToString("N");

    public async Task ServeAsync(CancellationToken stop)
    {
        _ = worker.SafeHandle;
        using var self = Process.GetCurrentProcess();
        if (worker.SessionId != self.SessionId || worker.HasExited) throw new InvalidOperationException("Invalid enrollment.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var exit = worker.WaitForExitAsync(lifetime.Token);
        var serving = ServeConnectionsAsync(lifetime.Token);
        try
        {
            await Task.WhenAny(exit, serving);
            lifetime.Cancel();
            try { await serving; } catch (OperationCanceledException) when (!stop.IsCancellationRequested && worker.HasExited) { }
        }
        finally
        {
            lifetime.Cancel();
            try { await exit; } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private async Task ServeConnectionsAsync(CancellationToken stop)
    {
        var window = Stopwatch.StartNew();
        int admitted = 0;
        while (!stop.IsCancellationRequested && !worker.HasExited)
        {
            using var pipe = OpenLocal();
            await pipe.WaitForConnectionAsync(stop);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != worker.Id || worker.HasExited) continue;
                pipe.ReadMode = PipeTransmissionMode.Message;
                if (window.ElapsedMilliseconds >= 1000) { window.Restart(); admitted = 0; }
                if (++admitted > 32) continue;
                byte[] frame = new byte[64];
                int length = await pipe.ReadAsync(frame, deadline.Token);
                if (length != HelloLength || !pipe.IsMessageComplete || frame[0] != 1 || frame[1] != 1 || new Guid(frame.AsSpan(2,16)) != Instance ||
                    (Service == ServiceKind.Llm && frame[18] != LlmTag) ||
                    service.Current is not { } generation || generation.Service != Service || worker.HasExited) continue;
                byte[] alias = Encoding.ASCII.GetBytes(generation.ModelAlias);
                byte[] reply = new byte[21 + alias.Length];
                reply[0] = 1; reply[1] = 1; generation.Generation.TryWriteBytes(reply.AsSpan(2));
                BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(18), checked((ushort)generation.BaseUrl.Port));
                reply[20] = checked((byte)alias.Length); alias.CopyTo(reply, 21);
                await pipe.WriteAsync(reply, deadline.Token);
                length = await pipe.ReadAsync(frame, deadline.Token);
                int request = HelloLength + 2;
                if (length != request || !pipe.IsMessageComplete || frame[0] != 1 || frame[1] != 2 || new Guid(frame.AsSpan(2,16)) != generation.Generation ||
                    (Service == ServiceKind.Llm && frame[20] != LlmTag)) continue;
                int port = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(18));
                if (port == 0 || !service.ApprovesWorkerConnection(generation, worker, port, Service)) continue;
                frame[1] = 3;
                await pipe.WriteAsync(frame.AsMemory(0,request), deadline.Token);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        }
    }
}