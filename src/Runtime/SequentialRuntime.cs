using System.Net;
using System.Net.Sockets;
using HermesOvms.Installer;

namespace HermesOvms.RuntimeManager;

public sealed class SequentialRuntime
{
    private readonly SemaphoreSlim slot=new(1,1);

    public static (ServiceDefinition Llm,ServiceDefinition Whisper) Define(ProvisioningProfile profile,string executable,string llmConfig,string whisperConfig)
    {
        var sockets=new List<TcpListener>();
        int Port()
        {
            var listener=new TcpListener(IPAddress.Loopback,0); sockets.Add(listener);listener.ExclusiveAddressUse=true;listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        ServiceDefinition Service(ServiceKind kind,string graph,string alias)=>new(1,kind,executable,graph,Port(),Port(),alias,"GPU",TimeSpan.FromMinutes(2),TimeSpan.FromSeconds(4),0,TimeSpan.FromMilliseconds(100),kind.ToString());
        try {return (Service(ServiceKind.Llm,llmConfig,profile.Llm.Alias),Service(ServiceKind.Whisper,whisperConfig,profile.Whisper.Alias));}
        finally {foreach(var socket in sockets)socket.Stop();}
    }

    public async Task RunAsync(ServiceDefinition definition, IRuntimeApproval approval,RuntimeLog log,Func<ProvisioningResources> measure,
        Func<ServiceSupervisor,CancellationToken,Task> work,CancellationToken cancellation)
    {
        if(!await slot.WaitAsync(0,cancellation))throw new InvalidOperationException("Concurrent model service has not been qualified.");
        try
        {
            var budget=measure(); if(Math.Min(budget.AvailableBytes,budget.CommitBytes)<(10L<<30))throw new InvalidOperationException("Insufficient model startup headroom.");
            using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellation);lifetime.CancelAfter(TimeSpan.FromMinutes(10));
            await using var supervisor=new ServiceSupervisor(definition,approval,log);
            async Task Guard()
            {
                try
                {
                    while(true){await Task.Delay(250,lifetime.Token);var current=measure();if(Math.Min(current.CommitBytes,current.AvailableBytes)<(5L<<29))throw new IOException("Model runtime reserve reached.");}
                }
                catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
                catch {lifetime.Cancel();throw;}
            }
            var monitor=Guard();
            try {await supervisor.StartAsync(lifetime.Token);await work(supervisor,lifetime.Token).WaitAsync(lifetime.Token);}
            finally {lifetime.Cancel();try {await supervisor.StopAsync(CancellationToken.None);}finally{await monitor;}}
        }
        finally {slot.Release();}
    }
}