using System.Runtime.InteropServices;
using System.Text.Json;
using HermesOvms.Installer;

internal static partial class Tests
{
    private static void ProvisioningCases(TestSigner signer)
    {
        var gpu = new Adapter(@"PCI\VEN_8086&DEV_FFFF", "1.2.3.4");
        var policy = JsonSerializer.SerializeToUtf8Bytes(new[] { gpu });
        var machine = new Fixture(new(true, new Version(10,0,22621), Architecture.X64, [gpu]));
        var revision = new string('a',40);
        var model = RuntimePolicy with { Kind = "model", Repository = "fixture/llm", Revision = revision, License = "fixture", Member = "generation_config.json" };
        var llm = Runtime with { Id = "llm", Version = revision, Policy = model };
        var whisper = llm with { Id = "whisper", Policy = model with { Repository = "fixture/whisper", Member = "config.json" } };
        byte[] integration = "synthetic-config"u8.ToArray(), overlay = "synthetic-overlay"u8.ToArray();
        var profile = new ProvisioningProfile(1,"0.1.0","0.22.0",Digest(integration),Runtime.Id,Runtime.Version,
            new(model.Repository,revision,"llm",Sample.Sha256),new(whisper.Policy.Repository,revision,"whisper",Sample.Sha256),Digest(policy),
            "0.1.0","qwen35-eos-v1",Sample.Sha256,Digest(overlay),1024,10L<<30,10L<<30,"private-ntfs-v1");
        var initial = Initial with { Schema=2, Channel="development", Targets=[Runtime,llm,whisper], Provisioning=profile };
        Check("signed capability policy provisions without a display adapter; resources remain mandatory",()=>{
            using var disk=new StageFixture(TimeSpan.FromSeconds(10));
            var requirements=JsonSerializer.SerializeToUtf8Bytes(new ProvisioningAdmission.CapabilityRequirements(2,Runtime.Version,"windows-x64","GPU","explicit-stable-identity","per-model-execution"));
            var portable=initial with {Provisioning=profile with {Version=2,GpuPolicySha256=Digest(requirements)}};
            var bytes=Bytes(portable); var signature=signer.Sign(bytes); var root=disk.Directory.FullName;
            var authority=new ReleaseAuthority(root,"kit","development",Digest(bytes),[new(signer.Pin,1,1)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),new Clock());
            var cache=new ProvisioningCache(authority,disk.Downloader,new JsonDiagnostics(disk.Output));
            CachedRelease Run(byte[] rules,long memory)=>cache.PrepareAsync(ProvisioningCache.InspectRootIdentity(root),bytes,signature,ModelView.Publisher,integration,rules,[],(_,_)=>{},new Fixture(machine.Machine with {Adapters=[]}),_=>new(2048,memory,12L<<30)).GetAwaiter().GetResult();
            Reject(()=>Run(policy,12L<<30));try{Run(requirements,1);throw new InvalidOperationException("RAM floor skipped");}catch(IOException){}
            Require(Run(requirements,12L<<30).Operations.Count==3);
        });
        foreach(var scenario in new[]{"prepare and resume","update comparison","rollback new epoch","rollback stale lock","wrong signed member"})
        Check("4B.2 "+scenario,()=>{
            using var disk=new StageFixture(TimeSpan.FromSeconds(10));var bytes=Bytes(initial);
            var authority=new ReleaseAuthority(disk.Directory.FullName,"kit","development",Digest(bytes),[new(signer.Pin,1,1)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),new Clock());
            var targets=authority.Accept(bytes,signer.Sign(bytes));
            GenerationRequest Plan(GenerationChange change,ModelView view,GenerationState? state=null,GenerationState? retained=null)=>ProtectedDeployment.Prepare(authority,targets[0],view,change,state,retained);
            var request=Plan(GenerationChange.Install,ModelView.Publisher);
            var original=new GenerationState(1,request.Destination,Sample.Sha256);
            var update=Plan(GenerationChange.Update,ModelView.DevelopmentOverlay,original);
            var active=new GenerationState(2,update.Destination,Sample.Sha256);
            switch(scenario){
                case "prepare and resume":Require(request==Plan(GenerationChange.Install,ModelView.Publisher) && request.NextEpoch==1 && request.Destination.LockSha256==Digest(bytes));break;
                case "update comparison":Require(update.Expected==original && update.NextEpoch==2 && ProtectedDeployment.MatchesCurrentRequest(authority,targets[0],update,original) && !ProtectedDeployment.MatchesCurrentRequest(authority,targets[0],update,original with {Epoch=3}));Reject(()=>Plan(GenerationChange.Update,ModelView.DevelopmentOverlay,active));break;
                case "rollback new epoch":var back=Plan(GenerationChange.Rollback,ModelView.Publisher,active,original);Require(back.NextEpoch==3 && back.Retained==original && back.Expected==active);break;
                case "rollback stale lock":Reject(()=>Plan(GenerationChange.Rollback,ModelView.Publisher,active,original with {Content=original.Content with {LockSha256=new string('0',64)}}));break;
                default:Reject(()=>ProtectedDeployment.Prepare(authority,targets[1],ModelView.Publisher,GenerationChange.Install,null));break;
            }
        });
        foreach (var scenario in new[] {"clean cache","idempotent cache","invalid signature","missing member","missing artifact","deployment view","incompatible alias","disk floor","RAM floor","commit floor","GPU mismatch","Hermes mismatch","wrong overlay","replaced root","corrupt download","resume partial cache","modified cache","remove cache","preserve edited cache"})
        Check("4B " + scenario, () =>
        {
            using var disk = new StageFixture(TimeSpan.FromSeconds(10));
            var doc = scenario switch { "missing member" => initial with { Targets=[Runtime,llm] }, "incompatible alias" => initial with { Provisioning=profile with { Whisper=profile.Whisper with { Alias="llm" } } }, _ => initial };
            var bytes=Bytes(doc); var signature=signer.Sign(bytes); var root=disk.Directory.FullName;
            var expected=ProvisioningCache.InspectRootIdentity(root);
            var authority=new ReleaseAuthority(root,"kit","development",Digest(bytes),[new(signer.Pin,1,1)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),new Clock());
            var cache=new ProvisioningCache(authority,disk.Downloader,new JsonDiagnostics(disk.Output));
            var capacity=new ProvisioningResources(scenario=="disk floor"?1:2048,scenario=="RAM floor"?1:12L<<30,scenario=="commit floor"?1:12L<<30);
            CachedRelease Run()=>cache.PrepareAsync(expected,bytes,signature,ModelView.DevelopmentOverlay,integration,policy,scenario=="wrong overlay"?integration:overlay,
                (approved,data)=>{if(scenario=="Hermes mismatch")throw new InvalidOperationException();Require(approved==doc.Provisioning && data.SequenceEqual(integration));},
                scenario=="GPU mismatch"?new Fixture(machine.Machine with {Adapters=[]}):machine,_=>capacity).GetAwaiter().GetResult();
            if(scenario=="replaced root") { Directory.Move(root,root+"-original"); try { Directory.CreateDirectory(root); Reject(()=>Run()); } finally { Directory.Delete(root); Directory.Move(root+"-original",root); } return; }
            if(scenario=="invalid signature") signature=[];
            if(scenario is "corrupt download" or "resume partial cache") disk.Respond=attempt=>scenario=="resume partial cache" && attempt==1?Body():new(System.Net.HttpStatusCode.OK){Content=new ByteArrayContent([0,0,0])};
            if(scenario=="missing artifact")disk.Respond=_=>new(System.Net.HttpStatusCode.NotFound);
            if(scenario is not ("clean cache" or "idempotent cache" or "modified cache" or "remove cache" or "preserve edited cache" or "deployment view"))
            {
                try { Run(); } catch(Exception failure) when(failure is InvalidDataException or IOException or InvalidOperationException || scenario=="missing artifact" && failure is HttpRequestException)
                {
                    if(scenario=="resume partial cache") {disk.Respond=_=>Body(); Require(Run().Operations.Count==3);}
                    else Require(disk.Directory.GetFiles("*.blob").Length==0);
                    return;
                }
                throw new InvalidOperationException("Expected denial.");
            }
            var receipt=Run(); Require(receipt.Operations.Count==3 && receipt.RequestedView==ModelView.DevelopmentOverlay && receipt.LockSha256==Digest(bytes));
            if(scenario=="deployment view") {Stream? retained=null;var target=authority.Accept(bytes,signature)[0];new VerifiedReader(authority,new JsonDiagnostics(disk.Output)).ReadForDevelopmentDeploymentAsync(target,receipt.Operations[target.Artifact.Id],stream=>{Require(stream is not FileStream && !stream.CanWrite && stream.Seek(0,SeekOrigin.End)==3 && stream.Seek(0,SeekOrigin.Begin)==0);retained=stream;}).GetAwaiter().GetResult();Require(retained!=null&&!retained.CanRead);}
            if(scenario=="idempotent cache") {disk.Respond=_=>throw new Exception("Unexpected network"); Require(Run().Operations.SequenceEqual(receipt.Operations));}
            if(scenario=="modified cache") {var file=disk.Directory.GetFiles("*.blob")[0];File.WriteAllBytes(file.FullName,[1]);Reject(()=>Run());Require(File.ReadAllBytes(file.FullName).SequenceEqual(new byte[]{1}));}
            if(scenario=="remove cache")
            {
                var sentinel=Path.Combine(root,"user.txt"); File.WriteAllText(sentinel,"keep");
                for(var cycle=0;cycle<3;cycle++)
                {
                    Require(Run().Operations.SequenceEqual(receipt.Operations));
                    if(cycle==0)
                    {
                        using var held=File.OpenRead(Path.Combine(root,$"transaction-{whisper.Id}.json"));
                        try { cache.RemoveCached(expected,bytes,signature,receipt); throw new InvalidOperationException("Rollback did not stop at locked journal."); }
                        catch(IOException) { Require(!File.Exists(Path.Combine(root,$"transaction-{Runtime.Id}.json")) && File.Exists(held.Name)); }
                    }
                    cache.RemoveCached(expected,bytes,signature,receipt);cache.RemoveCached(expected,bytes,signature,receipt);
                    Require(File.ReadAllText(sentinel)=="keep" && disk.Directory.GetFiles("*.blob").Length==0 && disk.Directory.GetFiles("floor-*.json").Length==1);
                    var next=Run(); Require(!next.Operations.Values.Intersect(receipt.Operations.Values).Any());
                    Reject(()=>cache.RemoveCached(expected,bytes,signature,receipt));
                    Require(Run().Operations.SequenceEqual(next.Operations)); receipt=next;
                }
            }
            if(scenario=="preserve edited cache") {var file=disk.Directory.GetFiles("*.blob")[0];File.WriteAllBytes(file.FullName,[1]);Reject(()=>cache.RemoveCached(expected,bytes,signature,receipt));Require(File.ReadAllBytes(file.FullName).SequenceEqual(new byte[]{1}));}
        });
    }
}