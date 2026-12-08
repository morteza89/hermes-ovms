using System.Net;
using HermesOvms.Installer;

internal static class SourceChecks
{
    private sealed class Reply(Func<Uri,HttpResponseMessage> respond):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>Task.FromResult(respond(request.RequestUri!));
    }

    internal static async Task Run(Inputs inputs)
    {
        inputs.CheckSources();
        var originalDirectory=Environment.CurrentDirectory;
        var assetTest=Directory.CreateTempSubdirectory("ovms-assets-test-");
        try
        {
            Environment.CurrentDirectory=assetTest.FullName;
            new Inputs().CheckSources();
        }
        finally{Environment.CurrentDirectory=originalDirectory;assetTest.Delete(true);}
        Console.WriteLine("PASS pinned inputs resolved independently of working directory.");
        var first=new RuntimeDiscovery.Gpu("GPU.0",new string('1',32),true);var second=new RuntimeDiscovery.Gpu("GPU.1",new string('2',32),true);
        var reassigned=second with {Name="GPU.0"};
        if(RuntimeDiscovery.Select([second,first],second.Uuid)!=second || RuntimeDiscovery.Select([first with {Name="GPU.1"},reassigned],second.Uuid)!=reassigned)throw new IOException("Selected enumeration index rather than stable device.");
        foreach(var (devices,key) in new (RuntimeDiscovery.Gpu[],string?)[]{([first,second],null),([first,first],first.Uuid),([first],second.Uuid),([first with {Uuid=null}],null),([first,second with {CapabilitiesReported=false}],null),([first,second with {Uuid=first.Uuid,CapabilitiesReported=false}],first.Uuid),([second with {CapabilitiesReported=false}],second.Uuid)})
        {
            try{RuntimeDiscovery.Select(devices,key);throw new InvalidOperationException("Accepted ambiguous device.");}catch(IOException){}
        }
        foreach(var llm in new[]{true,false})
        {
            var graph=System.Text.Encoding.UTF8.GetString(RuntimeDiscovery.GraphProposal(inputs,llm,second));
            var field=llm?"device":"target_device";
            var slot=$"\n            {field}: \"GPU.1\"";
            if(graph.Split(slot,StringSplitOptions.None).Length!=2)throw new IOException("Unexpected device slot count.");
            var restored=System.Text.Encoding.UTF8.GetBytes(graph.Replace(slot,$"\n            {field}: \"GPU\"",StringComparison.Ordinal));
            if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(restored))!=(llm?inputs.Profile.Llm:inputs.Profile.Whisper).GraphSha256)throw new IOException("Unapproved model graph field changed.");
        }
        Console.WriteLine("PASS stable GPU selection, ambiguity and stale selection refusal, both exact model graph proposals.");
        Workflow.RequireStockLaunchPolicy(1);
        try{Workflow.RequireStockLaunchPolicy(2);throw new InvalidOperationException("Stock launch accepted without child device evidence.");}
        catch(IOException error) when(error.Message.Contains("compiled graph's GPU UUID",StringComparison.Ordinal)){}
        Console.WriteLine("PASS stock launcher refuses capability launch without execution-context evidence.");
        var temp=Directory.CreateTempSubdirectory("ovms-source-test-");
        try
        {
            var targets=inputs.Authority(temp.FullName).Accept(inputs.Payload,inputs.Signature);
            var previous=Environment.GetEnvironmentVariable("HERMES_OVMS_IMPORT");
            try
            {
                Environment.SetEnvironmentVariable("HERMES_OVMS_IMPORT",temp.FullName);
                var member=new PinnedModelMember("member.bin",1,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[]{42})));
                var source=Path.Combine(temp.CreateSubdirectory("model").FullName,member.Name);
                using var offline=new HttpClient(new Reply(_=>throw new InvalidOperationException("Offline model import attempted network access.")));
                await File.WriteAllBytesAsync(source,new byte[]{42});
                await WhisperProvisioner.DownloadAsync(offline,temp.CreateSubdirectory("valid").FullName,"model","revision",member,default);
                await File.WriteAllBytesAsync(source,new byte[]{43});
                try { await WhisperProvisioner.DownloadAsync(offline,temp.CreateSubdirectory("invalid").FullName,"model","revision",member,default); throw new InvalidOperationException("Accepted corrupt offline model."); }
                catch(InvalidDataException) { }
                Console.WriteLine("PASS offline model import verifies digest without network fallback.");
            }
            finally { Environment.SetEnvironmentVariable("HERMES_OVMS_IMPORT",previous); }
            var origin=targets.First(target=>target.Artifact.Url.Host=="github.com").Artifact.Url;
            foreach(var scenario in new[]{"publisher CDN","foreign redirect","publisher denial","unsigned source"})
            {
                var calls=0;
                using var client=new HttpClient(new PublisherSources(targets,new Reply(uri=>{
                    calls++;
                    if(scenario=="publisher denial")return new(HttpStatusCode.Forbidden);
                    if(uri==origin)return new(HttpStatusCode.Redirect){Headers={Location=new Uri(scenario=="publisher CDN"?"https://release-assets.githubusercontent.com/fixture":"https://example.invalid/fixture")}};
                    return new(HttpStatusCode.OK){Content=new ByteArrayContent([42])};
                })));
                try
                {
                    var bytes=await client.GetByteArrayAsync(scenario=="unsigned source"?new Uri("https://github.com/unsigned"):origin);
                    if(scenario!="publisher CDN" || calls!=2 || !bytes.AsSpan().SequenceEqual(new byte[]{42}))throw new InvalidOperationException("Publisher fixture accepted unexpected input.");
                }
                catch(InvalidDataException) when(scenario!="publisher CDN" && calls==(scenario=="unsigned source"?0:1)){}
                Console.WriteLine("PASS signed source transport: "+scenario);
            }
        }
        finally{temp.Delete(true);}
    }
}