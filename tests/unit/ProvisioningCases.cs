using System.Runtime.InteropServices;
using System.Text;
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
        Check("4B preflight absent root remains untouched", () =>
        {
            using var disk = new StageFixture(TimeSpan.FromSeconds(10));
            var bytes = Bytes(initial); var signature = signer.Sign(bytes); var root = Path.Combine(disk.Directory.FullName,"not-created");
            var clock = new Clock();
            var authority = new ReleaseAuthority(root,"kit","development",Digest(bytes),[new(signer.Pin,1,1)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),clock);
            authority.Preflight(bytes,signature);
            Require(!Directory.Exists(root));
            var other = new ReleaseAuthority(root,"kit","development",new string('0',64),[new(signer.Pin,1,1)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),clock);
            Reject(()=>other.Preflight(bytes,signature));
            clock.Now=Epoch.AddDays(8);
            Reject(()=>authority.Preflight(bytes,signature));
            Require(!Directory.Exists(root));
        });
        Check("4B demo hardware admission admits another Intel GPU without changing the signed policy", () =>
        {
            var prior = Environment.GetEnvironmentVariable("HERMES_OVMS_DEMO");
            try
            {
                Environment.SetEnvironmentVariable("HERMES_OVMS_DEMO", "1");
                var b390 = new Adapter(@"PCI\VEN_8086&DEV_B080&SUBSYS_891E1043&REV_04", "32.0.101.8860");
                var b390Machine = new Machine(true, new Version(10,0,22621), Architecture.X64, [b390]);
                var result = ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine), policy);
                Require(result == PrerequisiteResult.IntelGpuUnqualifiedPreview);
                Require(ProvisioningAdmission.Inspect(profile, machine, policy) == PrerequisiteResult.MatchesConfiguredPolicy);
                Require(ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine with { Adapters=[] }), policy) == PrerequisiteResult.MissingIntelGpu);
                Require(ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine with { Adapters=[new(@"PCI\VEN_10DE&DEV_1234","32.0.101.8860")] }), policy) == PrerequisiteResult.MissingIntelGpu);
                foreach(var driver in new[]{"","invalid","0.0.0.0"})
                    Require(ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine with { Adapters=[b390 with {DriverVersion=driver}] }), policy) == PrerequisiteResult.IntelGpuNotQualified);
                Require(ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine with {Architecture=Architecture.Arm64}), policy) == PrerequisiteResult.UnsupportedArchitecture);
                Require(ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine with {WindowsClient=false}), policy) == PrerequisiteResult.UnsupportedWindows);
                Environment.SetEnvironmentVariable("HERMES_OVMS_DEMO", null);
                Require(ProvisioningAdmission.Inspect(profile, new Fixture(b390Machine), policy) == PrerequisiteResult.IntelGpuNotQualified);
            }
            finally { Environment.SetEnvironmentVariable("HERMES_OVMS_DEMO", prior); }
        });
        foreach (var scenario in new[] {"expired signature", "invalid signature", "malformed payload", "fresh payload"})
        Check("4B preflight " + scenario, () =>
        {
            using var disk = new StageFixture(TimeSpan.FromSeconds(10));
            var bytes = Bytes(initial);
            var signature = signer.Sign(bytes);
            var root = disk.Directory.FullName;
            var clock = new Clock();
            var authority = new ReleaseAuthority(root,"kit","development",Digest(bytes),[new(signer.Pin,1,1)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),clock);

            if (scenario == "expired signature") clock.Now = Epoch.AddDays(8);
            if (scenario == "invalid signature") { signature = signature.ToArray(); signature[^1] ^= 1; }
            if (scenario == "malformed payload") bytes = "{"u8.ToArray();

            if (scenario == "fresh payload")
            {
                authority.Preflight(bytes, signature);
                Require(disk.Directory.GetFiles("floor-*.json").Length == 0);
                var accepted = authority.Accept(bytes, signature);
                Require(accepted.Count == 3 && disk.Directory.GetFiles("floor-*.json").Length == 1);
                return;
            }

            Reject(() => authority.Preflight(bytes, signature));
            Require(disk.Directory.GetFiles("floor-*.json").Length == 0);
            Reject(() => authority.Accept(bytes, signature));
            Require(disk.Directory.GetFiles("floor-*.json").Length == 0);
        });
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
        foreach (var scenario in new[] {"expired removal","fresh removal","missing floor","older release","unaccepted newer","replayed floor","malformed floor","tampered payload","tampered signature","wrong signer","revoked signer","ownership conflict","unjournaled payload"})
        Check("4B removal " + scenario, () =>
        {
            using var disk = new StageFixture(TimeSpan.FromSeconds(10)); using var other = new TestSigner(3072);
            var bytes=Bytes(initial); var signature=signer.Sign(bytes); var root=disk.Directory.FullName; var clock=new Clock();
            var next=Bytes(initial with {Sequence=2}); var nextSignature=signer.Sign(next);
            ReleaseAuthority Make(bool denied=false)=>new(root,"kit","development",Digest(bytes),[new(signer.Pin,1,2,denied)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),clock);
            var authority=Make(); var cache=new ProvisioningCache(authority,disk.Downloader,new JsonDiagnostics(disk.Output)); var expected=ProvisioningCache.InspectRootIdentity(root);
            var receipt=cache.PrepareAsync(expected,bytes,signature,ModelView.Publisher,integration,policy,[],(_,_)=>{},machine,_=>new(2048,12L<<30,12L<<30)).GetAwaiter().GetResult();
            string FloorPath()=>disk.Directory.GetFiles("floor-*.json").Single().FullName;
            void Overwrite(byte[] data){using var file=new FileStream(FloorPath(),FileMode.Open,FileAccess.Write,FileShare.None);file.SetLength(0);file.Write(data);file.Flush(true);}
            int Blobs()=>disk.Directory.GetFiles("*.blob").Length;
            var baseline=Blobs(); var floor1=File.ReadAllBytes(FloorPath()); Require(baseline==3);
            void Untouched(byte[] floor){Require(Blobs()==baseline && File.ReadAllBytes(FloorPath()).SequenceEqual(floor));}
            void Denied(Action removal,byte[]? floor=null){Reject(removal);Untouched(floor??floor1);}
            var floorBefore=floor1;
            if(scenario is "older release" or "replayed floor")
            {
                authority.Accept(next,nextSignature); floorBefore=File.ReadAllBytes(FloorPath()); Require(!floorBefore.SequenceEqual(floor1));
                if(scenario=="replayed floor")Overwrite(floor1);
            }
            if(scenario!="fresh removal")clock.Now=Epoch.AddDays(8);
            var current=scenario=="replayed floor" ? floor1 : floorBefore;
            var receiptNext=new CachedRelease(Digest(next),receipt.RequestedView,receipt.Operations);
            switch(scenario)
            {
                case "expired removal":
                    Require(!typeof(ApprovedTarget).IsAssignableFrom(typeof(RemovalAuthorization)));
                    Reject(()=>authority.Accept(bytes,signature));
                    Reject(()=>cache.PrepareAsync(expected,bytes,signature,ModelView.Publisher,integration,policy,[],(_,_)=>{},machine,_=>new(2048,12L<<30,12L<<30)).GetAwaiter().GetResult());
                    Untouched(floor1);
                    cache.RemoveCached(expected,bytes,signature,receipt); cache.RemoveCached(expected,bytes,signature,receipt);
                    Require(Blobs()==0 && File.ReadAllBytes(FloorPath()).SequenceEqual(floor1) && disk.Directory.GetFiles("transaction-*.json").Length==0);
                    Reject(()=>authority.Accept(bytes,signature)); break;
                case "fresh removal":
                    cache.RemoveCached(expected,bytes,signature,receipt);
                    Require(Blobs()==0 && File.ReadAllBytes(FloorPath()).SequenceEqual(floor1)); break;
                case "missing floor":
                    File.Delete(FloorPath());
                    Reject(()=>cache.RemoveCached(expected,bytes,signature,receipt));
                    Require(Blobs()==baseline && disk.Directory.GetFiles("floor-*.json").Length==0); break;
                case "older release":
                    Denied(()=>cache.RemoveCached(expected,bytes,signature,receipt),current);
                    Denied(()=>cache.RemoveCached(expected,next,nextSignature,receipt),current);
                    Denied(()=>cache.RemoveCached(expected,bytes,signature,receiptNext),current); break;
                case "unaccepted newer":
                    Denied(()=>cache.RemoveCached(expected,next,nextSignature,receipt));
                    Denied(()=>cache.RemoveCached(expected,next,nextSignature,receiptNext)); break;
                case "replayed floor":
                    Denied(()=>cache.RemoveCached(expected,next,nextSignature,receiptNext),current); break;
                case "malformed floor":
                    Overwrite("{"u8.ToArray()); Denied(()=>cache.RemoveCached(expected,bytes,signature,receipt),"{"u8.ToArray());
                    var forged=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(floor1).Replace("\"Sequence\":1","\"Sequence\":3"));
                    Overwrite(forged); Denied(()=>cache.RemoveCached(expected,bytes,signature,receipt),forged); break;
                case "tampered payload":
                    Denied(()=>cache.RemoveCached(expected,[..bytes,32],signature,receipt));
                    Denied(()=>cache.RemoveCached(expected,Bytes(initial with {Expires=Epoch.AddDays(9)}),signature,receipt)); break;
                case "tampered signature":
                    var bad=signature.ToArray(); bad[^1]^=1;
                    foreach(var invalid in new byte[][]{bad,signature[..8],[],[..signature,0]})Denied(()=>cache.RemoveCached(expected,bytes,invalid,receipt)); break;
                case "wrong signer":
                    Denied(()=>cache.RemoveCached(expected,bytes,other.Sign(bytes),receipt)); break;
                case "revoked signer":
                    Denied(()=>ProvisioningCache.RemoveCached(Make(true),expected,bytes,signature,receipt)); break;
                case "ownership conflict":
                    Denied(()=>cache.RemoveCached(expected,bytes,signature,new CachedRelease(receipt.LockSha256,receipt.RequestedView,receipt.Operations.ToDictionary(entry=>entry.Key,_=>Guid.NewGuid()))));
                    Denied(()=>cache.RemoveCached(expected,bytes,signature,new CachedRelease(receipt.LockSha256,receipt.RequestedView,receipt.Operations.Where(entry=>entry.Key!=Runtime.Id).ToDictionary()))); break;
                default:
                    File.Delete(Path.Combine(root,$"transaction-{Runtime.Id}.json"));
                    Denied(()=>cache.RemoveCached(expected,bytes,signature,receipt)); break;
            }
        });
        foreach (var scenario in new[] {"null cache authorized","null cache tampered","null cache wrong signer","null cache missing floor","null cache unaccepted newer","null cache older release","concurrent advance blocked","nested root reentry","floor changed under lease","thread affinity"})
        Check("4B removal lease " + scenario, () =>
        {
            using var disk = new StageFixture(TimeSpan.FromSeconds(10)); using var other = new TestSigner(3072);
            var bytes=Bytes(initial); var signature=signer.Sign(bytes); var root=disk.Directory.FullName; var clock=new Clock();
            var next=Bytes(initial with {Sequence=2}); var nextSignature=signer.Sign(next);
            var authority=new ReleaseAuthority(root,"kit","development",Digest(bytes),[new(signer.Pin,1,2)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),clock);
            var cache=new ProvisioningCache(authority,disk.Downloader,new JsonDiagnostics(disk.Output)); var expected=ProvisioningCache.InspectRootIdentity(root);
            var receipt=cache.PrepareAsync(expected,bytes,signature,ModelView.Publisher,integration,policy,[],(_,_)=>{},machine,_=>new(2048,12L<<30,12L<<30)).GetAwaiter().GetResult();
            string FloorPath()=>disk.Directory.GetFiles("floor-*.json").Single().FullName;
            void Overwrite(byte[] data){using var file=new FileStream(FloorPath(),FileMode.Open,FileAccess.Write,FileShare.None);file.SetLength(0);file.Write(data);file.Flush(true);}
            int Blobs()=>disk.Directory.GetFiles("*.blob").Length;
            // Pure fixture stand-in for the Preview profile/tree mutations.
            var profileFile=Path.Combine(root,"profile-fixture.txt"); File.WriteAllText(profileFile,"installed");
            var changes=0; void Change(){changes++;File.Delete(profileFile);}
            var floor1=File.ReadAllBytes(FloorPath()); Require(Blobs()==3);
            void Unchanged(byte[] floor){Require(changes==0 && File.Exists(profileFile) && Blobs()==3 && File.ReadAllBytes(FloorPath()).SequenceEqual(floor));}
            static void Busy(Action action){try{action();}catch(TransactionBusyException){return;}throw new InvalidOperationException("Expected busy release guard.");}
            static void OtherThread(Action action)
            {
                Exception? failure=null; var worker=new Thread(()=>{try{action();}catch(Exception error){failure=error;}});
                worker.Start(); worker.Join(); if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }
            void Lease(byte[] payload,byte[] sig){using var removal=ProvisioningCache.BeginRemoval(authority,expected,payload,sig,null);removal.Mutate(Change);}
            switch(scenario)
            {
                case "null cache authorized":
                    clock.Now=Epoch.AddDays(8);
                    Reject(()=>authority.Accept(bytes,signature));
                    using(var removal=ProvisioningCache.BeginRemoval(authority,expected,bytes,signature,null))
                    {
                        Require(removal.LockSha256==Digest(bytes));
                        try{removal.RemoveCached();throw new InvalidOperationException("Cache removed without receipt.");}catch(InvalidDataException){}
                        Unchanged(floor1);
                        removal.Mutate(Change);
                    }
                    Require(changes==1 && !File.Exists(profileFile) && Blobs()==3 && File.ReadAllBytes(FloorPath()).SequenceEqual(floor1)); break;
                case "null cache tampered":
                    var bad=signature.ToArray(); bad[^1]^=1;
                    foreach(var invalid in new byte[][]{bad,[],signature[..8]})Reject(()=>Lease(bytes,invalid));
                    Reject(()=>Lease([..bytes,32],signature));
                    Unchanged(floor1); break;
                case "null cache wrong signer":
                    Reject(()=>Lease(bytes,other.Sign(bytes))); Unchanged(floor1); break;
                case "null cache missing floor":
                    File.Delete(FloorPath());
                    Reject(()=>Lease(bytes,signature));
                    Require(changes==0 && File.Exists(profileFile) && Blobs()==3 && disk.Directory.GetFiles("floor-*.json").Length==0); break;
                case "null cache unaccepted newer":
                    Reject(()=>Lease(next,nextSignature)); Unchanged(floor1); break;
                case "null cache older release":
                    authority.Accept(next,nextSignature); var floor2=File.ReadAllBytes(FloorPath());
                    Reject(()=>Lease(bytes,signature)); Unchanged(floor2); break;
                case "concurrent advance blocked":
                    using(var removal=ProvisioningCache.BeginRemoval(authority,expected,bytes,signature,receipt))
                    {
                        OtherThread(()=>Busy(()=>authority.Accept(next,nextSignature)));
                        // Windows mutexes are recursive; same-thread reentry must still be refused.
                        Busy(()=>authority.Accept(next,nextSignature));
                        Unchanged(floor1);
                        removal.Mutate(Change); removal.RemoveCached();
                        Require(changes==1 && Blobs()==0 && File.ReadAllBytes(FloorPath()).SequenceEqual(floor1));
                    }
                    OtherThread(()=>authority.Accept(next,nextSignature));
                    Require(!File.ReadAllBytes(FloorPath()).SequenceEqual(floor1));
                    Reject(()=>Lease(bytes,signature)); Require(changes==1); break;
                case "floor changed under lease":
                    authority.Accept(next,nextSignature); var advanced=File.ReadAllBytes(FloorPath()); Overwrite(floor1);
                    using(var removal=ProvisioningCache.BeginRemoval(authority,expected,bytes,signature,receipt))
                    {
                        Overwrite(advanced);
                        try{removal.Mutate(Change);throw new InvalidOperationException("Mutation after floor change.");}catch(InvalidDataException){}
                        try{removal.RemoveCached();throw new InvalidOperationException("Cache removal after floor change.");}catch(InvalidDataException){}
                    }
                    Unchanged(advanced); break;
                case "nested root reentry":
                    using(var secondDisk=new StageFixture(TimeSpan.FromSeconds(10)))
                    {
                        var secondRoot=secondDisk.Directory.FullName;
                        var secondAuthority=new ReleaseAuthority(secondRoot,"kit","development",Digest(bytes),[new(signer.Pin,1,2)],initial.Targets.ToDictionary(target=>target.Id,target=>target.Policy),clock);
                        secondAuthority.Accept(bytes,signature);
                        var secondIdentity=ProvisioningCache.InspectRootIdentity(secondRoot);
                        using(var removal=ProvisioningCache.BeginRemoval(authority,expected,bytes,signature,null))
                        {
                            removal.Mutate(()=>{
                                using(var nested=ProvisioningCache.BeginRemoval(secondAuthority,secondIdentity,bytes,signature,null))
                                    Busy(()=>authority.Accept(next,nextSignature));
                                Busy(()=>authority.Accept(next,nextSignature));
                            });
                            Unchanged(floor1);
                        }
                    }
                    break;
                default:
                    var session=new RemovalSession(authority,expected,bytes,signature,receipt);
                    try
                    {
                        OtherThread(()=>{try{session.Mutate(Change);}catch(InvalidOperationException){return;}throw new InvalidOperationException("Cross-thread mutation accepted.");});
                        OtherThread(()=>{try{session.RemoveCached();}catch(InvalidOperationException){return;}throw new InvalidOperationException("Cross-thread removal accepted.");});
                        OtherThread(()=>{try{session.Dispose();}catch(InvalidOperationException){return;}throw new InvalidOperationException("Cross-thread release accepted.");});
                        Unchanged(floor1);
                    }
                    finally{session.Dispose();}
                    OtherThread(()=>authority.Accept(next,nextSignature));
                    Require(changes==0 && Blobs()==3 && !File.ReadAllBytes(FloorPath()).SequenceEqual(floor1)); break;
            }
        });
    }
}