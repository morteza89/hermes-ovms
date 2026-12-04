using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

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

    internal bool ApprovesWorkerConnection(EndpointGeneration candidate, Process worker, int localPort)
    {
        lock (gate) return Current == candidate && candidate.Service == ServiceKind.Whisper && child != null &&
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
            if (state != ServiceState.Stopped) Change(ServiceState.Stopped, RuntimeReason.Reaped, 0);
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
                var process = Process.Start(config.LaunchInfo()) ?? throw new InvalidOperationException();
                lock (gate) { child = process; endpoint = new(Guid.NewGuid(), config.Service, new($"http://127.0.0.1:{config.RestPort}/v1"), config.ModelAlias); }
                var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                RuntimeReason failure;
                try { failure = await WatchAsync(process, attempt, ready, token); }
                finally
                {
                    lock (gate) endpoint = null;
                    if (!process.HasExited && token.IsCancellationRequested)
                    {
                        process.StandardInput.Close();
                        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(350)); } catch (TimeoutException) { }
                    }
                    try { if (!process.HasExited) process.Kill(); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    lock (gate) { child = null; process.Dispose(); }
                    try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1)); } catch (IOException) { }
                }
                Change(ServiceState.Degraded, failure, attempt);
                if (attempt >= config.Restarts) { Change(ServiceState.Failed, RuntimeReason.Exhausted, attempt); break; }
                Change(ServiceState.Degraded, RuntimeReason.Retry, attempt);
                await Task.Delay(config.Backoff * (1 << attempt), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { Change(ServiceState.Failed, child == null ? RuntimeReason.LaunchFailed : RuntimeReason.CleanupFailed, 0); }
        finally
        {
            lock (gate)
            {
                if (token.IsCancellationRequested && child == null) { Change(ServiceState.Stopped, RuntimeReason.Reaped, 0); ready.TrySetCanceled(); }
                else ready.TrySetException(new InvalidOperationException("Service did not reach readiness."));
            }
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
        await StopAsync(CancellationToken.None);
        lock (gate) lifetime?.Dispose();
    }
}