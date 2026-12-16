using System.Diagnostics;
using System.Net;
using System.Text.Json;
using HermesOvms.Configuration;
using HermesOvms.Installer;
using HermesOvms.RuntimeManager;

internal static class Workflow
{
    private sealed record State(string RootId,string Digest,DeploymentEnrollment? Enrollment=null,CachedRelease? Cache=null,DeploymentReceipt? Tree=null,bool Removing=false,string? HomeId=null);
    private static readonly string Root=Inputs.Root, Journal=Path.Combine(Root,"preview-state.json"), Home=Path.Combine(Root,"hermes-home");
    private static void Save(State state,bool replace=true)=>WriteState(Journal,state,replace);
    private static void WriteState(string path,State state,bool replace)
    {
        var pending=path+".pending";
        using(var file=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(file,state);file.Flush(true);}
        File.Move(pending,path,replace);
    }
    private static FileStream Lock(string path,bool create)=>new(path,create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None);
    private static void Configure(ConfigurationManager config)
    {
        foreach(var action in new[]{IntegrationAction.Register,IntegrationAction.ActivateLlm,IntegrationAction.ActivateStt})config.Apply(config.Preview(action));
        var result=config.Preview(IntegrationAction.Register).Current;
        if(!result.TargetRegistered || !result.MainSelected || !result.SttSelected)throw new IOException("Isolated profile activation incomplete.");
    }
    internal static void CheckSession(Inputs inputs)
    {
        var temp=Directory.CreateTempSubdirectory("ovms-preview-session-");
        try
        {
            var lockPath=Path.Combine(temp.FullName,"preview.lock");var journal=Path.Combine(temp.FullName,"preview-state.json");
            var state=new State(ProvisioningCache.InspectRootIdentity(temp.FullName),Inputs.Bootstrap);
            using(var owner=Lock(lockPath,true))
            {
                try{using var other=Lock(lockPath,false);throw new InvalidOperationException("Concurrent preview operation accepted.");}catch(IOException){}
                WriteState(journal,state,false);
            }
            using var resumed=Lock(lockPath,false);
            if(JsonSerializer.Deserialize<State>(Inputs.Read(journal))!=state)throw new IOException("Session did not resume.");
            WriteState(journal,state with {Removing=true},true);
            File.WriteAllText(journal+".pending","preserve");
            try{WriteState(journal,state,true);throw new InvalidOperationException("Unexpected pending state overwritten.");}catch(IOException){}
            if(File.ReadAllText(journal+".pending")!="preserve" || JsonSerializer.Deserialize<State>(Inputs.Read(journal))!=state with {Removing=true})throw new IOException("Partial state changed.");
            Console.WriteLine("PASS first create, exclusion, resume, removal transition and pending-write preservation.");
            var home=Directory.CreateDirectory(Path.Combine(temp.FullName,"home")).FullName;
            var config=new ConfigurationManager(new HermesInstallation("unused",home),inputs.Integration,Inputs.Asset("plugins/intel-ovms-stt"),Inputs.Asset("plugins/intel-ovms-llm"));
            var sentinel=Path.Combine(home,"user-note.txt");File.WriteAllText(sentinel,"keep");
            for(var cycle=0;cycle<3;cycle++)
            {
            var enrollment=DeploymentTree.Enroll(temp.FullName,state.RootId);var plan=Inputs.Bootstrap+":Publisher";
            var tree=DeploymentTree.Reconcile(temp.FullName,enrollment,plan,writer=>{
                foreach(var name in new[]{"ovms/ovms.exe","llm.json","whisper.json","llm/graph.pbtxt","whisper/graph.pbtxt","selection.json"})writer.Write(name,new MemoryStream([0]),1,null,default);
            });
            Configure(config);Configure(config);
            if(DeploymentTree.Reconcile(temp.FullName,enrollment,plan,_=>throw new IOException("Unexpected restage"))!=tree)throw new IOException("Receipt changed");
            using(DeploymentTree.HoldPublisherPreview(temp.FullName,enrollment,Inputs.Bootstrap,tree))
                foreach(var action in new[]{IntegrationAction.Register,IntegrationAction.ActivateLlm,IntegrationAction.ActivateStt})
                    if(config.Preview(action).Changes.Length!=0)throw new IOException("Isolated profile not fully installed.");
            Console.WriteLine($"PASS cycle {cycle+1}: isolated registration, LLM/STT activation, repair reuse and inert launch inventory.");
            config.Apply(config.Preview(IntegrationAction.Remove));DeploymentTree.Withdraw(temp.FullName,enrollment,tree);
            if(File.Exists(Path.Combine(home,"config.yaml")) || File.ReadAllText(sentinel)!="keep" || Directory.Exists(Path.Combine(temp.FullName,"ovms-deployment-v1")))throw new IOException("Removal postcondition failed");
            Console.WriteLine($"PASS cycle {cycle+1}: isolated removal preserves unrelated profile state.");
            }
        }
        finally{temp.Delete(true);}
    }
    private sealed class LocalInputs(Inputs inputs):HttpMessageHandler
    {
        private readonly Dictionary<string,string> paths=inputs.Document.Targets.ToDictionary(member=>member.Policy.Source,inputs.Member);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if(request.Method!=HttpMethod.Get || !paths.TryGetValue(request.RequestUri!.AbsoluteUri,out var path))throw new IOException("Source outside local preview inventory.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(File.OpenRead(path))});
        }
    }
    internal static void RequireStockLaunchPolicy(int profileVersion)
    {
        if(profileVersion!=1)throw new IOException("Stock OVMS does not report the compiled graph's GPU UUID to this launcher. No generation-bound device evidence; capability launch refused.");
    }
    internal static async Task Execute(string command,Inputs inputs,string? whisperAlias=null,string[]? chatArguments=null,bool ephemeralPorts=false)
    {
        bool installing=command is "install" or "repair";
        bool removing=command is "rollback" or "uninstall";
        bool fresh=!Directory.Exists(Root);
        if(fresh && command!="install")throw new IOException("No developer preview installation.");
        var authority=inputs.Authority(Root);
        if(installing)authority.Preflight(inputs.Payload,inputs.Signature);
        if(installing)
        {
            var compatibility=ProvisioningAdmission.Inspect(inputs.Profile,new WindowsInventory(),inputs.Gpu);
            if(!ProvisioningAdmission.Admitted(compatibility))throw new IOException($"{compatibility}: see plan for detected hardware IDs and driver versions. No installation started.");
            inputs.CheckSources(); var budget=ProvisioningResources.Measure(Root);
            if(budget.DiskBytes<inputs.Disk || budget.AvailableBytes<inputs.Profile.MinimumAvailableBytes || budget.CommitBytes<inputs.Profile.MinimumCommitBytes)throw new IOException("Insufficient install resources; see plan. No installer state changed.");
        }
        if(fresh)Directory.CreateDirectory(Root);
        var identity=ProvisioningCache.InspectRootIdentity(Root);
        if(fresh && Directory.EnumerateFileSystemEntries(Root).Any() || !fresh && !File.Exists(Journal))throw new IOException("Refusing to adopt unknown preview directory.");
        var lockPath=Path.Combine(Root,"preview.lock");
        using var guard=Lock(lockPath,fresh);
        if(File.Exists(Journal+".pending"))throw new IOException("Unresolved state write; preserve for review.");
        var state=fresh ? new State(identity,Inputs.Bootstrap) : JsonSerializer.Deserialize<State>(Inputs.Read(Journal))??throw new InvalidDataException("Invalid preview receipt.");
        if(state.RootId!=identity || state.Digest!=Inputs.Bootstrap || state.Cache!=null && (state.Cache.RequestedView!=ModelView.Publisher || state.Cache.LockSha256!=Inputs.Bootstrap))throw new IOException("Preview identity mismatch.");
        if(fresh)Save(state,false);
        var targets=removing ? null : authority.Accept(inputs.Payload,inputs.Signature);
        var diagnostics=new JsonDiagnostics(Console.Out);
        using var downloader=targets==null ? null : new ArtifactDownloader(targets.Max(target=>target.Artifact.SizeBytes),TimeSpan.FromHours(2),diagnostics,3,
            inputs.Import==null ? new PublisherSources(targets) : new LocalInputs(inputs));
        var cache=downloader==null ? null : new ProvisioningCache(authority,downloader,diagnostics);
        if(state.HomeId==null && installing)
        {
            if(Directory.Exists(Home))throw new IOException("Unreceipted preview home; not adopted.");
            Directory.CreateDirectory(Home);Save(state=state with {HomeId=ProvisioningCache.InspectRootIdentity(Home)});
        }
        if(state.HomeId==null || ProvisioningCache.InspectRootIdentity(Home)!=state.HomeId)throw new IOException("Missing or replaced preview profile; not modified.");
        var detected=installing ? HermesInstallation.Detect(inputs.Integration,Home) : new HermesInstallation("",Home);
        var config=new ConfigurationManager(detected,inputs.Integration,Inputs.Asset("plugins/intel-ovms-stt"),Inputs.Asset("plugins/intel-ovms-llm"));
        void Apply(IntegrationAction action){var plan=config.Preview(action);config.Apply(plan);foreach(var notice in plan.Notices)Console.WriteLine(notice);}
        if(command=="verify-installed")
        {
            if(state.Removing || state.Tree==null || state.Enrollment==null || state.Cache==null)throw new IOException("No complete preview installation to verify.");
            var reader=new VerifiedReader(authority,diagnostics);
            if(state.Cache.Operations.Count!=targets!.Count)throw new InvalidDataException("Incomplete artifact receipts.");
            foreach(var target in targets){using var verified=await reader.OpenAsync(target,state.Cache.Operations[target.Artifact.Id],ArtifactUse.InspectBytes);}
            using var held=DeploymentTree.HoldPublisherPreview(Root,state.Enrollment,Inputs.Bootstrap,state.Tree);
            foreach(var action in new[]{IntegrationAction.Register,IntegrationAction.ActivateLlm,IntegrationAction.ActivateStt})
            {
                var plan=config.Preview(action);
                if(plan.Changes.Length!=0 || !plan.Current.TargetRegistered || !plan.Current.MainSelected || !plan.Current.SttSelected)throw new IOException("Isolated profile differs from installed plan.");
            }
            await QwenProvisioner.VerifyAsync(Root,CancellationToken.None);
            Console.WriteLine($"VERIFIED {targets.Count} signed artifacts, ledger {state.Tree.ManifestSha256}; pinned Qwen 27B snapshot and both LLM aliases; isolated home {Home}; provider, LLM and STT selections and plugin verified. No launch.");return;
        }
        if(command=="provision-whisper")
        {
            if(state.Removing || state.Tree==null || state.Enrollment==null || state.Cache==null)throw new IOException("No complete preview installation; install or repair first.");
            Console.WriteLine("Downloading or verifying the optional Whisper large-v3 INT4 model; this can take several minutes.");
            using var provisioningStop=new CancellationTokenSource();
            ConsoleCancelEventHandler handler=(_,eventArgs)=>{eventArgs.Cancel=true;provisioningStop.Cancel();};
            Console.CancelKeyPress+=handler;
            try {await WhisperProvisioner.EnsureAsync(Root,provisioningStop.Token);}
            finally {Console.CancelKeyPress-=handler;}
            Console.WriteLine("Optional Whisper large-v3 INT4 model is ready.");return;
        }
        if(command is "rollback" or "uninstall")
        {
            // Signed, floor-matched authorization is required even without a cache receipt; the mutex is held through the last receipt write.
            using var removal=ProvisioningCache.BeginRemoval(authority,identity,inputs.Payload,inputs.Signature,state.Cache);
            if(!removal.LockSha256.Equals(state.Digest,StringComparison.OrdinalIgnoreCase))throw new IOException("Removal release does not match preview receipt; not modified.");
            if(state.Tree!=null)DeploymentTree.Check(Root,state.Tree);
            if(!state.Removing)removal.Mutate(()=>Save(state=state with {Removing=true}));
            removal.Mutate(()=>Apply(IntegrationAction.Remove));
            if(state.Enrollment!=null)removal.Mutate(()=>{DeploymentTree.Withdraw(Root,state.Enrollment,state.Tree);Save(state=state with {Tree=null,Enrollment=null});});
            if(state.Cache!=null){removal.RemoveCached();removal.Mutate(()=>Save(state=state with {Cache=null}));}
            removal.Mutate(()=>Save(state with {Removing=false})); Console.WriteLine("Removed receipted preview content. Kept private control state, release floor and any user profile data. No main-profile changes.");return;
        }
        if(state.Removing)throw new IOException("Incomplete removal; resume uninstall or review receipts.");
        if(installing)
        {
            var cached=await cache!.PrepareAsync(identity,inputs.Payload,inputs.Signature,ModelView.Publisher,inputs.IntegrationBytes,inputs.Gpu,[],(approved,_)=>{
                if(approved.HermesVersion!=inputs.Integration.CliVersion || approved.RuntimeVersion!=inputs.Integration.OvmsVersion)throw new InvalidDataException("Profile version mismatch.");
            });
            Save(state=state with {Cache=cached});
            if(state.Enrollment==null)Save(state=state with {Enrollment=DeploymentTree.Enroll(Root,identity)});
            var tree=ModelDeployment.Install(Root,state.Enrollment!,authority,inputs.Payload,inputs.Signature,cached,[],Inputs.Read(inputs.Graph(true)),Inputs.Read(inputs.Graph(false)),diagnostics);
            if(state.Tree!=null && state.Tree!=tree)throw new IOException("Deployment receipt changed during repair.");
            Save(state=state with {Tree=tree});
            Console.WriteLine("Provisioning the default Qwen 27B model (about 16 GB); existing model catalogs are preserved.");
            await QwenProvisioner.EnsureAsync(Root,CancellationToken.None);
            Configure(config);
            Console.WriteLine($"INSTALLED: ledger {tree.ManifestSha256}; publisher view and pinned Qwen 27B. Isolated HERMES_HOME={Home}. Plugin enabled; no service or enrollment started.");return;
        }
        if(state.Tree==null || state.Enrollment==null || state.Cache==null)throw new IOException("Incomplete installation; run repair.");
        RequireStockLaunchPolicy(inputs.Profile.Version);
        if(!ProvisioningAdmission.Admitted(ProvisioningAdmission.Inspect(inputs.Profile,new WindowsInventory(),inputs.Gpu)))throw new IOException("GPU/driver failed admission; see plan for detected hardware and driver.");
        var dir=Path.Combine(Root,"ovms-deployment-v1");
        if(command=="chat-whisper")
        {
            var selectedHome=Home;
            var forwarded=chatArguments??[];
            if(forwarded is ["--isolated-home",var alternateHome,..var remaining])
            {
                if(!Path.IsPathFullyQualified(alternateHome) || !Directory.Exists(alternateHome))throw new IOException("Isolated Hermes home must be an existing absolute directory.");
                selectedHome=Path.GetFullPath(alternateHome);
                StockProfile.RequireIsolated(selectedHome,StockProfile.CandidateHomes(key=>key=="HERMES_HOME"?null:Environment.GetEnvironmentVariable(key)));
                forwarded=remaining;
            }
            if(forwarded.Any(argument=>argument is "--profile" or "-p" || argument.StartsWith("--profile=",StringComparison.Ordinal)))throw new ArgumentException("Profile overrides are not supported for enrolled Hermes.");
            var hermes=HermesInstallation.Detect(inputs.Integration,selectedHome);
            if(whisperAlias==WhisperModelSelection.Int4Alias)
            {
                Console.WriteLine("Verifying the optional Whisper large-v3 INT4 model.");
                await WhisperProvisioner.EnsureAsync(Root,CancellationToken.None);
            }
            var selection=WhisperModelSelection.Resolve(Root,whisperAlias!);
            using var whisperConfig=WhisperModelSelection.PrepareRuntimeConfig(Root,selection);
            var budget=ProvisioningResources.Measure(Root);
            if(Math.Min(budget.AvailableBytes,budget.CommitBytes)<(10L<<30))throw new IOException("Insufficient model startup headroom.");
            var executable=Path.Combine(dir,"ovms","ovms.exe");
            var whisperService=new ServiceDefinition(1,ServiceKind.Whisper,executable,whisperConfig.Path,new Uri(inputs.Integration.BaseUrl).Port+2,new Uri(inputs.Integration.BaseUrl).Port+3,selection.Alias,"GPU",TimeSpan.FromMinutes(2),TimeSpan.FromSeconds(4),0,TimeSpan.FromMilliseconds(100),"preview");
            var package=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(hermes.Cli)!,".."));
            var workers=Directory.EnumerateDirectories(Path.Combine(package,"tools"),"python-*").Select(path=>Path.Combine(path,"python.exe")).Where(File.Exists).ToArray();
            if(workers.Length!=1)throw new IOException("Cannot identify the packaged Hermes Python worker.");
            using var self=Process.GetCurrentProcess();
            var image=self.MainModule?.FileName??throw new IOException("Cannot identify the Whisper manager.");
            using var imageFile=File.OpenRead(image);
            var digest=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(imageFile));
            using var whisperLease=DeploymentTree.HoldPublisherPreview(Root,state.Enrollment,Inputs.Bootstrap,state.Tree);
            await using var supervisor=new ServiceSupervisor(whisperService,new PreviewApproval(whisperService),new RuntimeLog());
            using var startup=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await supervisor.StartAsync(startup.Token);
            var arguments=forwarded is ["--hermes-command",var hermesCommand,..var commandArguments]
                ? new[]{hermesCommand}.Concat(commandArguments).ToArray()
                : new[]{"chat"}.Concat(forwarded).ToArray();
            var launch=new WorkerLaunch(hermes.Cli,arguments,workers[0],selectedHome,digest,TimeSpan.FromMinutes(1)){InteractiveConsole=true};
            ConsoleCancelEventHandler handler=(_,eventArgs)=>eventArgs.Cancel=true;
            Console.CancelKeyPress+=handler;
            try
            {
                await using var enrollment=await WorkerEnrollment.StartAsync(supervisor,launch,startup.Token);
                if(enrollment.RecoveredRecord is {} recovered)Console.WriteLine($"Recovered stale worker enrollment; previous record saved to {recovered}.");
                Console.WriteLine($"Whisper {selection.Alias} ready; Hermes worker enrolled.");
                await enrollment.Completion;
            }
            finally {Console.CancelKeyPress-=handler;await supervisor.StopAsync(CancellationToken.None);}
            return;
        }
        var llm=command=="run-llm";int port=new Uri(inputs.Integration.BaseUrl).Port+(llm?0:2);
        var executablePath=Path.Combine(dir,"ovms","ovms.exe");
        var service=ephemeralPorts
            ? (llm?SequentialRuntime.Define(inputs.Profile,executablePath,Path.Combine(dir,"llm.json"),Path.Combine(dir,"whisper.json")).Llm:SequentialRuntime.Define(inputs.Profile,executablePath,Path.Combine(dir,"llm.json"),Path.Combine(dir,"whisper.json")).Whisper)
            : new ServiceDefinition(1,llm?ServiceKind.Llm:ServiceKind.Whisper,executablePath,Path.Combine(dir,llm?"llm.json":"whisper.json"),port,port+1,llm?inputs.Profile.Llm.Alias:inputs.Profile.Whisper.Alias,"GPU",TimeSpan.FromMinutes(2),TimeSpan.FromSeconds(4),0,TimeSpan.FromMilliseconds(100),"preview");
        Console.WriteLine($"Developer preview only: {service.Executable} --config_path {service.GraphConfig}; loopback REST {service.RestPort}, gRPC {service.GrpcPort}. Ctrl+C stops. No audio or prompts sent.");
        using var lease=DeploymentTree.HoldPublisherPreview(Root,state.Enrollment,Inputs.Bootstrap,state.Tree);
        using var stop=new CancellationTokenSource();ConsoleCancelEventHandler cancel=(_,eventArgs)=>{eventArgs.Cancel=true;stop.Cancel();};Console.CancelKeyPress+=cancel;
        var timer=Stopwatch.StartNew();var log=new RuntimeLog();
        try {await new SequentialRuntime().RunAsync(service,new PreviewApproval(service),log,()=>ProvisioningResources.Measure(Root),async (manager,token)=>{
            var endpoint=manager.Current??throw new IOException("No ready endpoint");var child=manager.ObserveReadyChild(endpoint);
            Console.WriteLine($"READY {endpoint} in {timer.ElapsedMilliseconds} ms; PID {child.Pid}, created {child.StartedUtc:o}, image {child.Image}; OVMS {inputs.Profile.RuntimeVersion}, model {Path.Combine(dir,llm?"llm":"whisper")}. Readiness is PID-linked; stock chat HTTP is not authenticated. No Whisper worker enrolled.");
            while(!token.IsCancellationRequested){await Task.Delay(250,token);if(manager.Current==null)throw new IOException("Service lost readiness.");}
        },stop.Token);}catch(OperationCanceledException) when(stop.IsCancellationRequested){Console.WriteLine("Preview stop requested.");}
        finally{Console.CancelKeyPress-=cancel;foreach(var row in log.Snapshot())Console.WriteLine(row.Event);}
    }
    private sealed class PreviewApproval(ServiceDefinition expected):IRuntimeApproval {public bool Allows(ServiceDefinition requested)=>requested==expected;}
}