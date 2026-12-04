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
        var temp=Directory.CreateTempSubdirectory("ovms-source-test-");
        try
        {
            var targets=inputs.Authority(temp.FullName).Accept(inputs.Payload,inputs.Signature);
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