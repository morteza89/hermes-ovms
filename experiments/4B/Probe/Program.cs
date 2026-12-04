using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HermesOvms.Configuration;
using HermesOvms.Installer;
using HermesOvms.RuntimeManager;

if(args is not ["--cache-roundtrip" or "--deployment-roundtrip"])return 2;
const string bootstrap="1915A85F2529671E098065D4F14FE408CEC528AD113B3704076B55C29D6874C2", signer="745F9DF0175004FECF8219CBA28C1702DE113A69D266D6EE63304883FF3025BC";
const string source="experiments/4B/";
static byte[] Bounded(string path,int limit){using var file=File.OpenRead(path);if(file.Length<=0||file.Length>limit)throw new InvalidDataException();var bytes=new byte[(int)file.Length];file.ReadExactly(bytes);return bytes;}
var payload=Bounded(source+"release.json",65536); if(Convert.ToHexString(SHA256.HashData(payload))!=bootstrap)throw new InvalidDataException("Wrong bootstrap.");
var signature=Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(Bounded(source+"release.cms.b64",44000)));
var doc=JsonSerializer.Deserialize<ReleaseDocument>(payload)!;
var root=Directory.CreateTempSubdirectory("hermes-ovms-dev-cache-").FullName;
var identity=ProvisioningCache.InspectRootIdentity(root);
Console.WriteLine($"Private cache {root}; NTFS identity {identity}. No process execution from cache.");
var resources=ProvisioningResources.Measure(root);Console.WriteLine($"Free disk / available RAM / remaining commit bytes: {resources.DiskBytes} / {resources.AvailableBytes} / {resources.CommitBytes}");
var authority=new ReleaseAuthority(root,"hermes-ovms","development",bootstrap,[new(signer,1,1)],doc.Targets.ToDictionary(target=>target.Id,target=>target.Policy),TimeProvider.System);
var diagnostics=new JsonDiagnostics(Console.Out);
var targets=authority.Accept(payload,signature);Console.WriteLine($"Verified {targets.Count} targets, {targets.Sum(target=>target.Artifact.SizeBytes)} bytes.");
using var local=new LocalSnapshots(doc.Targets);
using var downloader=new ArtifactDownloader(doc.Targets.Max(target=>target.Size),TimeSpan.FromMinutes(6),diagnostics,1,local);
var cache=new ProvisioningCache(authority,downloader,diagnostics);
HermesInstallation? detected=null;IntegrationProfile? integration=null;
var receipt=await cache.PrepareAsync(identity,payload,signature,ModelView.DevelopmentOverlay,Bounded("config/integration-v1.json",65536),Bounded(source+"gpu-development.json",65536),Bounded("experiments/4A.2/qwen35-eos-v1/generation_config.json",65536),
    (approved,bytes)=>{
        var profile=JsonSerializer.Deserialize<IntegrationProfile>(bytes)??throw new InvalidDataException();
        if(profile.CliVersion!=approved.HermesVersion || profile.OvmsVersion!=approved.RuntimeVersion || profile.Llm!=new ModelPin(approved.Llm.Repository,approved.Llm.Revision,approved.Llm.Alias) || profile.Whisper!=new ModelPin(approved.Whisper.Repository,approved.Whisper.Revision,approved.Whisper.Alias))throw new InvalidDataException("Integration and release profiles disagree.");
        var home=Path.GetFullPath("experiments/2C.1/obj/home-01");var install=HermesInstallation.Detect(profile,home);
        detected=install;integration=profile;
        var manager=new ConfigurationManager(install,profile,Path.GetFullPath("plugins/intel-ovms-stt"));
        var plan=manager.Preview(IntegrationAction.Register);Console.WriteLine($"Official Hermes {profile.CliVersion}; isolated registration preview: {plan.Changes.Length} changes, none applied.");
    });
Console.WriteLine($"Cache committed: {receipt.Operations.Count}; requested {receipt.RequestedView}, not activated.");
try
{
    if(args[0]=="--deployment-roundtrip")
    {
        var profile=doc.Provisioning!;var enrollment=DeploymentTree.Enroll(root,identity);DeploymentReceipt? tree=null;
        DeploymentReceipt Install()=>ModelDeployment.Install(root,enrollment,authority,payload,signature,receipt,Bounded("experiments/4A.2/qwen35-eos-v1/generation_config.json",65536),
            Bounded($"experiments/3A.1/obj/{profile.Llm.Revision}/graph.pbtxt",65536),Bounded($"experiments/2B/obj/v2026.5.0/models/{profile.Whisper.Revision}/graph.pbtxt",65536),diagnostics);
        try {tree=Install();if(Install()!=tree)throw new IOException("Repeated installation did not reuse ownership.");Console.WriteLine("Idempotent installation: same enrollment and verified tree.");var dir=Path.Combine(root,"ovms-deployment-v1");
            var pair=SequentialRuntime.Define(profile,Path.Combine(dir,"ovms/ovms.exe"),Path.Combine(dir,"llm.json"),Path.Combine(dir,"whisper.json"));
            Console.WriteLine($"Deployment verified. LLM ports {pair.Llm.RestPort}/{pair.Llm.GrpcPort}; Whisper {pair.Whisper.RestPort}/{pair.Whisper.GrpcPort}. Not launched.");
            var manager=new ConfigurationManager(detected!,integration! with {BaseUrl=$"http://127.0.0.1:{pair.Llm.RestPort}/v1"},Path.GetFullPath("plugins/intel-ovms-stt"));
            if(File.Exists(Path.Combine(detected!.Home,".hermes-ovms-ownership-v1.json")))throw new IOException("Isolated profile already has an ownership receipt.");
            manager.Apply(manager.Preview(IntegrationAction.Register));
            try {if(!manager.Preview(IntegrationAction.Register).Current.TargetRegistered)throw new IOException("Registration missing.");Console.WriteLine("Registered isolated provider; no activation.");}
            finally{manager.Apply(manager.Preview(IntegrationAction.Remove));}
        } finally {DeploymentTree.Withdraw(root,enrollment,tree);Console.WriteLine("Verified deployment and enrollment removed.");}
    }
} finally {cache.RemoveCached(identity,payload,signature,receipt);}
Console.WriteLine("Removed verified blobs and journals. Retained private root and signed-release floor; no recursive cleanup.");return 0;

sealed class LocalSnapshots(IEnumerable<ReleaseTarget> targets):HttpMessageHandler
{
    private readonly Dictionary<string,string> paths=targets.ToDictionary(target=>target.Policy.Source,target=>target.Policy.Kind=="ovms"?"experiments/2B/obj/v2026.5.0/ovms_windows.zip":Path.Combine(target.Id.StartsWith("llm-",StringComparison.Ordinal)?"experiments/3A.1/obj":"experiments/2B/obj/v2026.5.0/models",target.Policy.Revision,target.Policy.Member));
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(request.Method!=HttpMethod.Get || !paths.TryGetValue(request.RequestUri!.AbsoluteUri,out var path))throw new InvalidDataException("Unlisted local source.");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(File.OpenRead(path))});
    }
}