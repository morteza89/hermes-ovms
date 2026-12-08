using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using HermesOvms.Configuration;
using HermesOvms.Installer;

var command=args.FirstOrDefault();
if (args is not ["plan" or "verify-inputs" or "self-test" or "discover" or "draft-policy" or "prepare-offline-inputs"] and not ["review-successor", _, _] and not ["discover-runtime", "--developer-preview", _, _] and not ["discover-runtime", "--developer-preview", _, _, _] and not ["install" or "repair" or "verify-installed" or "rollback" or "uninstall" or "provision-whisper", "--developer-preview"] and not ["run-llm" or "run-whisper", "--developer-preview", "--approve-launch"] and not ["run-llm" or "run-whisper", "--developer-preview", "--approve-launch", "--ephemeral-ports"] and not ["chat-whisper", "--developer-preview", "--approve-launch", _, ..])
{ Console.WriteLine("Developer preview: discover | discover-runtime --developer-preview <zip> <probe-directory> [GPU-UUID] | plan | verify-inputs | self-test | install/repair/verify-installed/rollback/uninstall --developer-preview | provision-whisper --developer-preview | run-llm/run-whisper --developer-preview --approve-launch | chat-whisper --developer-preview --approve-launch <whisper-alias> [Hermes chat arguments]"); return args.Length==0 ? 0 : 2; }
try
{
    using var token=WindowsIdentity.GetCurrent();
    if(new WindowsPrincipal(token).IsInRole(WindowsBuiltInRole.Administrator))throw new InvalidOperationException("Use an unelevated console.");
    var inputs=new Inputs();
    if(command=="prepare-offline-inputs"){await OfflineInputs.ExportAsync(inputs);return 0;}
    if(command=="review-successor"){inputs.ReviewSuccessor(args[1],args[2]);return 0;}
    if(command=="draft-policy")
    {
        var temp=Directory.CreateTempSubdirectory("ovms-policy-draft-");
        try
        {
            inputs.Authority(temp.FullName).Accept(inputs.Payload,inputs.Signature);
            var policy=Inputs.Read(Inputs.Asset("config/capability-v2.json"));
            var candidate=inputs.Document with {Sequence=checked(inputs.Document.Sequence+1),Provisioning=inputs.Profile with {Version=2,GpuPolicySha256=Convert.ToHexString(SHA256.HashData(policy))}};
            Console.Error.WriteLine("Unsigned review draft only. Issuance, successor SPKI/window and bootstrap approval required.");
            using var output=Console.OpenStandardOutput();output.Write(JsonSerializer.SerializeToUtf8Bytes(candidate));
        }finally{temp.Delete(true);}return 0;
    }
    if(command is "discover" or "discover-runtime")
    {
        var host=new WindowsInventory().Read();
        Console.WriteLine(JsonSerializer.Serialize(host));
        foreach(var device in WindowsInventory.ComputeDevices())Console.WriteLine($"Windows {device.Kind}: {device.Name} ({device.Vendor})");
        Console.WriteLine("Windows discovery only. Model initialization: untested. Inference: untested. Release qualification: not established.");
        if(command=="discover-runtime") RuntimeDiscovery.Report(inputs,args[2],args[3],args.ElementAtOrDefault(4));
        return 0;
    }
    if(command=="self-test"){Workflow.CheckSession(inputs);await SourceChecks.Run(inputs);return 0;}
    if(command=="verify-inputs"){await inputs.VerifyInputs();return 0;}
    if(command!="plan"){await Workflow.Execute(command!,inputs,command=="chat-whisper"?args[3]:null,command=="chat-whisper"?args[4..]:null,args is ["run-llm" or "run-whisper", "--developer-preview", "--approve-launch", "--ephemeral-ports"]);return 0;}
    var inventory=new Snapshot(new WindowsInventory().Read());
    foreach(var adapter in inventory.Read().Adapters)Console.WriteLine($"Adapter {adapter.HardwareId} driver {adapter.DriverVersion}");
    var gpu=ProvisioningAdmission.Inspect(inputs.Profile,inventory,inputs.Gpu);
    var resources=ProvisioningResources.Measure(Inputs.Root);
    Console.WriteLine($"GPU policy: {gpu}; OVMS {inputs.Profile.RuntimeVersion}; publisher view only\nLLM {inputs.Profile.Llm.Repository}@{inputs.Profile.Llm.Revision}\nSTT {inputs.Profile.Whisper.Repository}@{inputs.Profile.Whisper.Revision}");
    Console.WriteLine($"Destination: {Inputs.Root}\nVerified-input cache: {inputs.Size:N0} bytes; additional pinned Qwen 27B: {QwenProvisioningManifest.Size:N0} bytes; estimated conservative free-space requirement: {inputs.Disk:N0}; free: {resources.DiskBytes:N0}\nAvailable RAM: {resources.AvailableBytes:N0}; commit headroom: {resources.CommitBytes:N0}; signed minima: {inputs.Profile.MinimumAvailableBytes:N0}/{inputs.Profile.MinimumCommitBytes:N0}");
    if(gpu!=PrerequisiteResult.MatchesConfiguredPolicy)throw new InvalidOperationException("Not admitted by this release's provisioning policy. This is not a runtime capability result.");
    inputs.CheckSources();
    var scratch=Directory.CreateTempSubdirectory("ovms-preview-plan-");
    try
    {
        inputs.Authority(scratch.FullName).Accept(inputs.Payload,inputs.Signature);
        var detected=HermesInstallation.Detect(inputs.Integration,scratch.CreateSubdirectory("home").FullName);
        Console.WriteLine($"Stock Hermes {detected.MatchedPackage!.CliVersion}: {detected.Cli}");
    }
    finally {scratch.Delete(true);}
    var memoryReady=resources.AvailableBytes>=inputs.Profile.MinimumAvailableBytes && resources.CommitBytes>=inputs.Profile.MinimumCommitBytes;
    Console.WriteLine(resources.DiskBytes>=inputs.Disk && memoryReady ? "INSTALL READY (preflight; installer rechecks)" : "INSTALL BLOCKED: signed provisioning floors or required disk not met.");
    Console.WriteLine(memoryReady ? "INFERENCE READINESS: memory sufficient now; endpoint, deployment and runtime readiness not tested." : "INFERENCE BLOCKED: insufficient memory headroom; service not started.");
    Console.WriteLine("Plan only. No OVMS service started; stock chat HTTP is not authenticated."); return resources.DiskBytes>=inputs.Disk && memoryReady ? 0 : 1;
}
catch(Exception error){Console.Error.WriteLine($"Preview failed: {error.GetType().Name} {error.Message}\n{error.StackTrace}");return 1;}

internal sealed record Snapshot(Machine Machine):IMachineInventory { public Machine Read()=>Machine; }

internal sealed class Inputs
{
    internal const string Bootstrap="1915A85F2529671E098065D4F14FE408CEC528AD113B3704076B55C29D6874C2", Signer="745F9DF0175004FECF8219CBA28C1702DE113A69D266D6EE63304883FF3025BC";
    internal static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HermesOvms-DeveloperPreview-2026.5.0-v1");
    internal readonly byte[] Payload,Signature,Gpu,IntegrationBytes;
    internal readonly ReleaseDocument Document;
    internal readonly ProvisioningProfile Profile;
    internal readonly IntegrationProfile Integration;
    internal long Size=>Document.Targets.Sum(member=>member.Size);
    internal long Disk=>checked(Math.Max(Profile.MinimumDiskBytes,checked(2*Size+(3L<<30)))+QwenProvisioningManifest.Size);
    internal static string? ImportDirectory()
    {
        if(Environment.GetEnvironmentVariable("HERMES_OVMS_IMPORT") is {Length:>0} selected)return selected;
        var adjacent=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","offline-inputs"));
        return Directory.Exists(adjacent)?adjacent:null;
    }
    internal readonly string? Import=ImportDirectory();
    internal string Member(ReleaseTarget member)
    {
        var path=Path.Combine(Import??throw new InvalidOperationException("No local import selected."),member.Id);
        WhisperProvisioner.CheckPath(path);
        return path;
    }
    internal static string Asset(string path)=>Path.Combine(AppContext.BaseDirectory,path);
    internal string Graph(bool llm)=>Asset(llm ? "config/graphs/llm.pbtxt" : "config/graphs/whisper.pbtxt");
    internal ReleaseAuthority Authority(string root)=>new(root,"hermes-ovms","development",Bootstrap,[new(Signer,1,1)],Document.Targets.ToDictionary(member=>member.Id,member=>member.Policy),TimeProvider.System);
    internal void ReviewSuccessor(string cmsBase64Path,string publicPin)
    {
        const string digest="F9D4E21781AD0BA3444991C0D78105E458551152DF74285DF336C0B6A4E4FD14";
        if(publicPin.Length!=64 || !publicPin.All(Uri.IsHexDigit) || publicPin.Equals(Signer,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Expected independently authorized successor SPKI SHA-256, not the historical signer.");
        var candidate=Read(Asset("config/release-v2.unsigned.json"),digest);
        var next=JsonSerializer.Deserialize<ReleaseDocument>(candidate)!;
        Read(Asset("config/capability-v2.json"),next.Provisioning!.GpuPolicySha256);
        var signature=Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(Read(cmsBase64Path)));
        var temp=Directory.CreateTempSubdirectory("ovms-successor-review-");
        try
        {
            foreach(var migrate in new[]{false,true})
            {
                var root=temp.CreateSubdirectory(migrate?"existing":"fresh").FullName;
                var prior=Authority(root);
                if(migrate)prior.Accept(Payload,Signature);
                var authority=new ReleaseAuthority(root,"hermes-ovms","development",digest,[new(publicPin,2,2)],Document.Targets.ToDictionary(member=>member.Id,member=>member.Policy),TimeProvider.System);
                authority.Accept(candidate,signature);
                try{prior.Accept(Payload,Signature);throw new InvalidOperationException("Accepted sequence 1 after sequence 2.");}catch(InvalidDataException){}
            }
            Console.WriteLine("PASS successor CMS against supplied public pin; fresh and migrated review floors reject v1 replay. Review only: installer unchanged.");
        }
        finally{temp.Delete(true);}
    }
    internal async Task VerifyInputs()
    {
        CheckSources();var temp=Directory.CreateTempSubdirectory("ovms-preview-verify-");
        try
        {
            var targets=Authority(temp.FullName).Accept(Payload,Signature);
            using var downloader=new ArtifactDownloader(targets.Max(target=>target.Artifact.SizeBytes),TimeSpan.FromHours(2),new JsonDiagnostics(Console.Out),1,new PublisherSources(targets));
            foreach(var target in targets)
            {
                var member=Document.Targets.Single(entry=>entry.Id==target.Artifact.Id);
                byte[] digest;
                if(Import!=null)
                {
                    using var stream=File.OpenRead(Member(member));
                    if(stream.Length!=member.Size)throw new InvalidDataException("Import length mismatch: "+member.Id);
                    digest=SHA256.HashData(stream);
                }
                else
                {
                    using var hash=SHA256.Create();
                    using var sink=new CryptoStream(Stream.Null,hash,CryptoStreamMode.Write);
                    await downloader.DownloadAsync(target.Artifact,sink,default);sink.FlushFinalBlock();digest=hash.Hash!;
                }
                if(!Convert.ToHexString(digest).Equals(target.Artifact.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Snapshot verification failed: "+member.Id);
                Console.WriteLine($"Verified {member.Id}: {member.Size} bytes");
            }
            Console.WriteLine($"PASS signed release and {targets.Count} payload digests ({Size:N0} bytes); no deployment or launch.");
        }
        finally {temp.Delete(true);}
    }
    internal void CheckSources()
    {
        if(Import!=null && (!Path.IsPathFullyQualified(Import) || !Directory.Exists(Import)))throw new IOException("HERMES_OVMS_IMPORT must name an existing absolute import directory.");
        Read(Graph(true),Profile.Llm.GraphSha256);Read(Graph(false),Profile.Whisper.GraphSha256);
        foreach(var plugin in Integration.PluginFiles)Read(Path.Combine(Asset("plugins/intel-ovms-stt"),plugin.Key),plugin.Value);
        Console.WriteLine($"{Document.Targets.Length} targets; {(Import==null?"public publisher HTTPS sources":"local import, no network fallback")}; graph and plugin hashes checked. Signed artifact verification occurs during install.");
    }
    internal Inputs()
    {
        Payload=Read(Asset("experiments/4B/release.json"),Bootstrap);
        Document=JsonSerializer.Deserialize<ReleaseDocument>(Payload)!; Profile=Document.Provisioning!;
        Signature=Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(Read(Asset("experiments/4B/release.cms.b64"))));
        Gpu=Read(Asset(Profile.Version==1?"experiments/4B/gpu-development.json":"config/capability-v2.json"),Profile.GpuPolicySha256);
        IntegrationBytes=Read(Asset("config/integration-v1.json"),Profile.IntegrationProfileSha256);
        Integration=JsonSerializer.Deserialize<IntegrationProfile>(IntegrationBytes)!.ForDeveloperDemo();
    }
    internal static byte[] Read(string path,string? digest=null)
    {
        using var file=File.OpenRead(path); if(file.Length is <=0 or >65536)throw new IOException("Invalid input size: "+path);
        var bytes=new byte[(int)file.Length];file.ReadExactly(bytes);
        if(digest!=null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Input pin mismatch: "+path);
        return bytes;
    }
}