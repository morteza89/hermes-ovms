using System.Diagnostics;
using System.Text.Json;
using HermesOvms.Configuration;

var profile=IntegrationProfile.Load("config/integration-v1.json");var assets=Path.GetFullPath("plugins/intel-ovms-stt");
void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
void Denied(Action operation,string label){try{operation();}catch(IOException){Check(true,label);return;}throw new Exception(label);}
void Apply(ConfigurationManager manager,IntegrationAction action)=>manager.Apply(manager.Preview(action));
if(args is ["--check-hermes-1-package"])
{
    var scratch=Directory.CreateTempSubdirectory("ovms-hermes1-detect-");
    try
    {
        var pin=new HermesPackagePin("NousResearch.HermesBundled_2026.8192.2543.0_x64__e60prshbsznhj","1.0.0","90630CBFFB2D20F428E459CBDE745EFFBC2AFC067141E896C5935D3535CA805E");
        var candidate=profile with {AdditionalHermesPackages=[pin]};
        var found=HermesInstallation.Detect(candidate,scratch.FullName);
        Check(found.MatchedPackage==pin && found.Home==scratch.FullName,"Hermes 1.0.0 candidate package, launcher hash, CLI version and isolated config");
        try { HermesInstallation.Detect(candidate with {AdditionalHermesPackages=[pin with {CliSha256=new string('0',64)}]},scratch.FullName); throw new Exception("Unexpected launcher accepted"); }
        catch(InvalidDataException error) when(error.Message=="Unqualified launcher.") { Check(true,"altered candidate launcher pin refused"); }
    }
    finally {scratch.Delete(true);}
    return;
}
if(args is ["--isolated",var operation])
{
    var home=Path.GetFullPath("experiments/2C.1/obj/home-01");var detected=HermesInstallation.Detect(profile,home);var manager=new ConfigurationManager(detected,profile,assets);
    var action=Enum.Parse<IntegrationAction>(operation.TrimStart('?'));var plan=manager.Preview(action);Console.WriteLine(JsonSerializer.Serialize(plan));if(!operation.StartsWith('?'))manager.Apply(plan);return;
}
if(args is ["--interrupt",var target])
{
    var manager=new ConfigurationManager(new("fixture",target),profile,assets){BeforeCommit=()=>Environment.Exit(37)};
    Apply(manager,IntegrationAction.Register);return;
}
var root=Directory.CreateTempSubdirectory("ovms-config-").FullName;
var previousRuntime="0761D346A9A6B18CA027D84F3350CB8957E63EFF80C065B506167AA6B5F58976";
Check(ConfigurationManager.CanUpgradeLlmRuntime("runtime.py",previousRuntime,true) && !ConfigurationManager.CanUpgradeLlmRuntime("runtime.py",previousRuntime,false) && !ConfigurationManager.CanUpgradeLlmRuntime("runtime.py",new string('0',64),true) && !ConfigurationManager.CanUpgradeLlmRuntime("other.py",previousRuntime,true),"provider upgrade accepts only the registered prior runtime");
{
    var parent=Directory.CreateTempSubdirectory("ovms-deployment-").FullName;
    try
    {
        string identity;using(var tx=new ProfileTransaction(parent))identity=tx.DirectoryIdentity(parent);
        var directory=Path.Combine(parent,"ovms-deployment-v1");
        void Write(DeploymentWriter writer)=>writer.Write("model/weights.bin",new MemoryStream([1,2,3]),3,null,default);
        try{DeploymentTree.Create(parent,identity,writer=>{Write(writer);throw new EndOfStreamException();});throw new Exception();}catch(EndOfStreamException){}
        Check(!Directory.Exists(directory),"4B interrupted population rolls back files and directories");
        try{DeploymentTree.Create(parent,identity,writer=>writer.Directory("../outside"));throw new Exception();}catch(InvalidDataException){}
        Check(!Directory.Exists(directory),"4B unsafe relative path refused before commit");
        foreach(var scenario in new[]{"traversal","collision","device","link"})
        {
            using var bytes=new MemoryStream();using(var archive=new System.IO.Compression.ZipArchive(bytes,System.IO.Compression.ZipArchiveMode.Create,true))
            {archive.CreateEntry("ovms/data");var entry=archive.CreateEntry(scenario switch {"traversal"=>"ovms/../other","collision"=>"ovms/DATA","device"=>"ovms/nul.txt",_=>"ovms/link"});if(scenario=="link")entry.ExternalAttributes=unchecked((int)0xA0000000);}
            bytes.Position=0;try{DeploymentTree.Create(parent,identity,writer=>ModelDeployment.Extract(bytes,writer,default));throw new Exception();}catch(InvalidDataException){}
            Check(!Directory.Exists(directory),"4B archive refuses "+scenario);
        }
        var receipt=DeploymentTree.Create(parent,identity,Write); DeploymentTree.Check(parent,receipt);Check(File.Exists(Path.Combine(directory,"model/weights.bin")),"4B atomic installation and verified reuse");
        Denied(()=>DeploymentTree.Create(parent,identity,Write),"4B existing tree never overwritten");
        var ownedFile=Path.Combine(directory,"model/weights.bin");File.Move(ownedFile,ownedFile+".original");File.Copy(ownedFile+".original",ownedFile);File.Delete(ownedFile+".original");
        try{DeploymentTree.Check(parent,receipt);throw new Exception("Replacement accepted");}catch(IOException error){Check(error.Message.Contains("model/weights.bin",StringComparison.Ordinal),"4B replacement diagnostic identifies member");}
        Directory.Delete(directory,true);receipt=DeploymentTree.Create(parent,identity,Write);
        var model=Path.Combine(directory,"model");Directory.Move(model,model+"-original");Directory.CreateDirectory(model);
        Denied(()=>DeploymentTree.Check(parent,receipt,true),"4B replacement directory preserved");Directory.Delete(model);Directory.Move(model+"-original",model);
        var foreign=Path.Combine(model,"user.txt");File.WriteAllText(foreign,"keep");Denied(()=>DeploymentTree.Check(parent,receipt,true),"4B foreign member prevents whole removal");
        Denied(()=>DeploymentTree.Check(parent,receipt),"4B foreign member prevents reuse");
        Check(File.Exists(foreign)&&File.Exists(Path.Combine(model,"weights.bin")),"4B failed removal is atomic");File.Delete(foreign);
        DeploymentTree.Check(parent,receipt,true);Check(!Directory.Exists(directory),"4B verified tree removed");
        var ticket=DeploymentTree.Enroll(parent,identity);var first=DeploymentTree.Reconcile(parent,ticket,"profile:B",Write);
        var second=DeploymentTree.Reconcile(parent,ticket,"profile:B",_=>throw new Exception("Unexpected restaging"));Check(first==second,"4B restart reads atomic installation receipt");
        Denied(()=>DeploymentTree.Reconcile(parent,ticket,"profile:A",Write),"4B profile change requires explicit removal");
        IDisposable Inspect()=>DeploymentTree.HoldForInspection(parent,ticket,"profile:B",first);
        Denied(()=>{using var probe=DeploymentTree.HoldForInspection(parent,ticket,"profile:B",first,requireServingLayout:true);},"4B.4 valid receipt without serving roles refused");
        var heldFile=Path.Combine(model,"weights.bin");
        using(Inspect())
        {
            Denied(()=>File.WriteAllBytes(heldFile,[9]),"4B.1 held member denies writes");
            Denied(()=>File.Move(heldFile,heldFile+".old"),"4B.1 held member denies rename");
            Denied(()=>Directory.Move(parent,parent+".old"),"4B.1 held parent denies rename");
            Denied(()=>DeploymentTree.Withdraw(parent,ticket,first),"4B.1 concurrent withdrawal denied");
            File.WriteAllText(foreign,"inert");Denied(()=>{using var probe=Inspect();},"4B.1 new member possible during hold; fresh inspection denies");File.Delete(foreign);
        }
        File.WriteAllBytes(heldFile,[3,2,1]);Denied(()=>{using var probe=Inspect();},"4B.1 edited bytes denied before inspection");File.WriteAllBytes(heldFile,[1,2,3]);
        File.Move(heldFile,heldFile+".old");File.Copy(heldFile+".old",heldFile);Denied(()=>{using var probe=Inspect();},"4B.1 identical bytes on foreign identity denied");File.Delete(heldFile);File.Move(heldFile+".old",heldFile);
        Denied(()=>{using var probe=DeploymentTree.HoldForInspection(parent,ticket,"profile:A",first);},"4B.1 different plan denied");
        Denied(()=>{using var probe=DeploymentTree.HoldForInspection(parent,ticket with {FileIdentity="foreign"},"profile:B",first);},"4B.1 foreign enrollment denied");
        Denied(()=>{using var probe=DeploymentTree.HoldForInspection(parent,ticket,"profile:B",first with {RootIdentity="stale"});},"4B.1 stale receipt denied");
        using(Inspect())Check(true,"4B.1 restored generation can be inspected again");
        var digest=new string('A',64);var state=new HermesOvms.Installer.GenerationState(1,new(1,digest,HermesOvms.Installer.ModelView.Publisher),first.ManifestSha256);
        bool Allowed(string descriptor)=>ProtectedLocation.ReadOnlyForOrdinaryUsers(new System.Security.AccessControl.RawSecurityDescriptor(descriptor));
        Check(Allowed("O:BAD:(A;;FA;;;BA)(A;;FRFX;;;BU)"),"4B.2 protected descriptor policy (synthetic)");
        Check(!Allowed("O:BAD:(A;;0x40;;;BU)"),"4B.2 ancestor delete-child permission denied (synthetic)");
        Check(ProtectedLocation.ReadOnlyForOrdinaryUsers(new System.Security.AccessControl.RawSecurityDescriptor("O:BAD:(A;;0x2;;;BU)"),true) && !Allowed("O:BAD:(A;;0x2;;;BU)") && !ProtectedLocation.ReadOnlyForOrdinaryUsers(new System.Security.AccessControl.RawSecurityDescriptor("O:BAD:(A;;0x40;;;BU)"),true),"4B.2 sibling creation distinguished from replacing protected child (synthetic)");
        Check(!Allowed("O:BAD:(A;;WD;;;BU)") && !Allowed("O:BUD:(A;;FR;;;BU)"),"4B.2 writable file or untrusted owner denied (synthetic)");
        bool Boundary(string descriptor)=>ProtectedLocation.ReadOnlyForOrdinaryUsers(new System.Security.AccessControl.RawSecurityDescriptor(descriptor),ownedBoundary:true);
        Check(Boundary("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FRFX;;;BU)"),"4B.4 Users RX on sealed machine boundary");
        Check(!Boundary("O:BAD:(A;OICI;FRFX;;;BU)"),"4B.4 owned boundary open to ancestor inheritance refused");
        Check(!Allowed("O:BAD:(A;ID;0x2;;;BU)"),"4B.4 inherited add-file right on DLL directory refused");
        Check(!ProtectedLocation.ReadOnlyForOrdinaryUsers(new System.Security.AccessControl.RawSecurityDescriptor("O:BAD:(A;;SD;;;AU)"),true),"4B.4 deletable intermediate parent refused");
        try{ProtectedLocation.RequireProtected(model,true);throw new Exception("Writable fixture accepted");}catch(UnauthorizedAccessException){Check(true,"4B.2 real user-owned NTFS directory refused");}
        Check(ProtectedLocation.Inspect(parent,ticket,first,state,state with {Epoch=2})==LaunchBlocker.StaleGeneration,"4B.2 stale activation epoch refused");
        Check(ProtectedLocation.Inspect(parent,ticket,first,state,state with {LedgerSha256=""})==LaunchBlocker.StaleGeneration,"4B.2 missing observed ledger refused");
        Check(ProtectedLocation.Inspect(parent,ticket,first,state,state)==LaunchBlocker.UnprotectedLocation,"4B.2 unprotected ancestry blocks launch");
        DeploymentTree.Withdraw(parent,ticket,second);Check(!Directory.Exists(directory),"4B enrollment and deployment removed together");
        Check(ProfileTransaction.MayAddFile(parent),"4B.2 Windows grants current fixture token FILE_ADD_FILE without mutation");
        var sibling=Path.Combine(parent,"unrelated.yaml");File.WriteAllText(sibling,"untouched");
        var nextTicket=DeploymentTree.Enroll(parent,identity);var planKey=digest+":Publisher";
        var next=DeploymentTree.Reconcile(parent,nextTicket,planKey,writer=>{
            writer.Write("runtime/module.dll",new MemoryStream([1]),1,null,default);
            writer.Write("llm.json",new MemoryStream([2]),1,null,default);
            foreach(var name in new[]{"ovms/ovms.exe","whisper.json","llm/graph.pbtxt","whisper/graph.pbtxt","selection.json"})writer.Write(name,new MemoryStream([0]),1,null,default);
        });
        void Inventory(){using var held=DeploymentTree.HoldForInspection(parent,nextTicket,planKey,next,requireServingLayout:true);}
        var junction=Path.Combine(root,"inspection-link");
        using(var setup=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe"),$"/d /c mklink /J \"{junction}\" \"{parent}\""){UseShellExecute=false,RedirectStandardOutput=true})!){setup.WaitForExit();if(setup.ExitCode!=0)throw new IOException("Junction fixture setup failed.");}
        try{Denied(()=>{using var held=DeploymentTree.HoldForInspection(junction,nextTicket,planKey,next,requireServingLayout:true);},"4B.4 inspection refuses junction to correct enrolled parent");}finally{Directory.Delete(junction);}
        Inventory();File.WriteAllBytes(Path.Combine(directory,"llm.json"),[3]);Denied(Inventory,"4B.2 edited serving profile denied");File.WriteAllBytes(Path.Combine(directory,"llm.json"),[2]);
        var extra=Path.Combine(directory,"runtime","unexpected.dll");File.WriteAllBytes(extra,[4]);Denied(Inventory,"4B.2 unexpected inert DLL denied");File.Delete(extra);
        var module=Path.Combine(directory,"runtime","module.dll");File.WriteAllBytes(module,[5]);Denied(Inventory,"4B.2 edited inert module denied");File.WriteAllBytes(module,[1]);
        File.Move(module,module+".held");try{Denied(Inventory,"4B.4 missing ledger DLL refused");}finally{File.Move(module+".held",module);}
        Inventory();DeploymentTree.Withdraw(parent,nextTicket,next);Check(File.ReadAllText(sibling)=="untouched" && !Directory.Exists(directory),"4B.2 rollback preserves unrelated sibling");
    } finally {Directory.Delete(parent,true);}
}
try
{
    var config=Path.Combine(root,"config.yaml");var journal=Path.Combine(root,".hermes-ovms-ownership-v1.json");var manager=new ConfigurationManager(new("fixture",root),profile,assets);
    const string baseline="# Keep this comment\r\nproviders:\r\n  cloud: {api_key: 'fixture-private-value'} # keep exact\r\n  nvidia: {base_url: 'http://localhost:9000/v1'}\r\nmodel:\r\n  provider: 'cloud' # selected\r\n  default: old-model\r\nstt:\r\n  provider: previous\r\nplugins:\r\n  enabled:\r\n    - other\r\ntools:\r\n  tool_search: {enabled: auto}\r\n";
    File.WriteAllText(config,baseline);var plan=manager.Preview(IntegrationAction.Register);
    Check(File.ReadAllText(config)==baseline && !File.Exists(journal) && !Directory.Exists(Path.Combine(root,"plugins")),"preview has zero writes");Check(!JsonSerializer.Serialize(plan).Contains("fixture-private"),"preview excludes credentials");
    using(var child=Process.Start(Environment.ProcessPath!,["--interrupt",root])!){child.WaitForExit();Check(child.ExitCode==37,"abrupt process exit before commit");}
    Check(File.ReadAllText(config)==baseline && !File.Exists(journal) && !Directory.Exists(Path.Combine(root,"plugins")),"NTFS restart recovery, no partial install");
    manager.Apply(plan);Check(manager.Preview(IntegrationAction.Register).Changes.Length==0,"registration idempotent");
    Check(File.ReadAllText(config).Contains("provider: 'cloud' # selected") && File.ReadAllText(config).Contains("nvidia: {base_url"),"registration leaves selections and providers intact");
    File.WriteAllText(config,File.ReadAllText(config).Replace("\"base_url\":", "\"base_url\": "));
    Check(manager.Preview(IntegrationAction.ActivateLlm).Changes.Length>0,"activation accepts equivalent provider JSON formatting");
    Apply(manager,IntegrationAction.ActivateLlm);Apply(manager,IntegrationAction.ActivateStt);Check(File.ReadAllText(config).Contains("provider: custom:intel-ovms-local") && File.ReadAllText(config).Contains("provider: intel-ovms-stt"),"independent LLM and STT activation");
    Apply(manager,IntegrationAction.RestoreSelections);Check(File.ReadAllText(config).Contains("provider: 'cloud' # selected"),"restore original selection and comment");
    Apply(manager,IntegrationAction.Remove);Check(File.ReadAllText(config)==baseline && !File.Exists(journal),"byte-exact removal with unrelated plugins/tools and credentials");
    plan=manager.Preview(IntegrationAction.Register);File.AppendAllText(config,"# user change\r\n");Denied(()=>manager.Apply(plan),"stale preview rejected");
    Apply(manager,IntegrationAction.Register);var registered=File.ReadAllText(config);
    File.AppendAllText(config,"fallback_model: [{provider: cloud, model: retained}]\r\n");Denied(()=>manager.Preview(IntegrationAction.ActivateLlm),"nonempty fallback preserved; activation blocked");
    File.WriteAllText(config,registered+"auxiliary: {compression: {provider: cloud}}\r\n");Denied(()=>manager.Preview(IntegrationAction.ActivateLlm),"explicit auxiliary route preserved; activation blocked");File.WriteAllText(config,registered);
    Apply(manager,IntegrationAction.ActivateLlm);File.WriteAllText(config,File.ReadAllText(config).Replace("default: qwen3.5-4b-int4-ov","default: user-model").Replace("- intel-ovms-stt","- intel-ovms-stt\r\n    - later-plugin"));
    var same=Path.Combine(root,"plugins","intel-ovms-stt","provider.py");File.Copy(same,same+".new");File.Move(same+".new",same,true);
    File.AppendAllText(Path.Combine(root,"plugins","intel-ovms-stt","audio.py"),"# user edit");Apply(manager,IntegrationAction.Remove);
    Check(File.ReadAllText(config).Contains("default: user-model") && File.ReadAllText(Path.Combine(root,"plugins","intel-ovms-stt","audio.py")).EndsWith("# user edit"),"user changes survive removal");
    Check(File.Exists(same) && File.ReadAllText(config).Contains("- later-plugin") && !File.ReadAllText(config).Contains("- intel-ovms-stt"),"equivalent replacement file and later plugin preserved");
    Check(File.ReadAllText(config).Contains("provider: custom:intel-ovms-local") && File.ReadAllText(config).Contains("intel-ovms-local: {"),"edited model retains its selected provider registration");
    File.WriteAllText(config,"custom_providers:\n  - name: Intel OVMS Local\n");Denied(()=>manager.Preview(IntegrationAction.Register),"normalized legacy provider collision denied");
    File.WriteAllText(config,"providers:\n  other: {name: Intel OVMS Local}\n");Denied(()=>manager.Preview(IntegrationAction.Register),"provider display alias collision denied");
    File.WriteAllText(config,"# existing comment without newline");Denied(()=>manager.Preview(IntegrationAction.Register),"unrepresentable append rejected before writes");
    File.WriteAllText(config,"providers:\n  intel-ovms-local: {}\n");Denied(()=>manager.Preview(IntegrationAction.Register),"provider collision denied");
    var fresh=Directory.CreateDirectory(Path.Combine(root,"fresh")).FullName;var empty=new ConfigurationManager(new("fixture",fresh),profile,assets);Apply(empty,IntegrationAction.Register);Apply(empty,IntegrationAction.Remove);Check(!Directory.EnumerateFileSystemEntries(fresh).Any(),"fresh profile fully removed");
    var nativeAssets=Path.GetFullPath("plugins/intel-ovms-llm");
    foreach(var scenario in new[]{"fresh","overrides","owned-upgrade","later-edits","replaced","unmanaged","legacy"})
    {
        var home=Directory.CreateDirectory(Path.Combine(root,"native-"+scenario)).FullName;
        var nativeManager=new ConfigurationManager(new("fixture",home),profile,assets,nativeAssets);
        var env=Path.Combine(home,".env");var nativeFolder=Path.Combine(home,"plugins","model-providers","intel-ovms-llm");
        const string before="# keep formatting\r\nHERMES_OVMS_API_KEY=previous-key\r\n\r\nHERMES_OVMS_BASE_URL=https://old.example/v1\r\nOTHER=original\r\n";
        if(scenario!="fresh")File.WriteAllText(env,before);
        if(scenario=="unmanaged"){Directory.CreateDirectory(nativeFolder);File.Copy(Path.Combine(nativeAssets,"runtime.py"),Path.Combine(nativeFolder,"runtime.py"));}
        Apply(nativeManager,IntegrationAction.Register);
        if(scenario=="owned-upgrade")
        {
            var updated=Directory.CreateDirectory(Path.Combine(root,"updated-native-assets")).FullName;
            foreach(var file in Directory.EnumerateFiles(nativeAssets))File.Copy(file,Path.Combine(updated,Path.GetFileName(file)));
            File.AppendAllText(Path.Combine(updated,"factory.py"),"\n# fixture upgrade\n");
            var upgrading=new ConfigurationManager(new("fixture",home),profile,assets,updated);
            var upgradePlan=upgrading.Preview(IntegrationAction.Register);
            File.AppendAllText(Path.Combine(updated,"factory.py"),"# later fixture payload edit\n");
            Denied(()=>upgrading.Apply(upgradePlan),"changed native upgrade payload invalidates approval");
            Apply(upgrading,IntegrationAction.Register);
        }
        if(scenario=="later-edits")
        {
            File.AppendAllText(env,"# user-added\r\n");
            File.WriteAllText(env,File.ReadAllText(env).Replace("HERMES_OVMS_API_KEY=no-key-required","HERMES_OVMS_API_KEY=user-key"));
            File.AppendAllText(Path.Combine(nativeFolder,"runtime.py"),"# user edit");
        }
        if(scenario=="replaced")
        {
            File.Move(env,env+".old");File.Copy(env+".old",env);
            var plugin=Path.Combine(nativeFolder,"runtime.py");File.Move(plugin,plugin+".old");File.Copy(plugin+".old",plugin);
        }
        if(scenario=="legacy")
        {
            var receiptPath=Path.Combine(home,".hermes-ovms-ownership-v1.json");
            var legacy=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(receiptPath))!.AsObject();
            foreach(var key in new[]{"NativeOwnershipVersion","Environment","LlmFiles","LlmDirectory","ModelProvidersDirectory","LegacyNativeHistoryUnknown"})legacy.Remove(key);
            File.WriteAllText(receiptPath,legacy.ToJsonString());
            Check(nativeManager.Preview(IntegrationAction.Remove).Notices.Any(note=>note.Contains("unknown prior values")),"legacy native history is explicitly unrecoverable");
        }
        Apply(nativeManager,IntegrationAction.Remove);
        if(scenario=="fresh")Check(!Directory.EnumerateFileSystemEntries(home).Any(),"fresh native plugin and environment fully removed");
        if(scenario=="overrides")Check(File.ReadAllText(env)==before && !Directory.Exists(nativeFolder),"prior environment overrides restored byte-exactly");
        if(scenario=="owned-upgrade")Check(File.ReadAllText(env)==before && !Directory.Exists(nativeFolder),"owned native upgrade retains original removal ownership");
        if(scenario=="later-edits")Check(File.ReadAllText(env).Contains("HERMES_OVMS_API_KEY=user-key") && File.ReadAllText(env).Contains("HERMES_OVMS_BASE_URL=https://old.example/v1") && File.ReadAllText(env).Contains("# user-added") && File.ReadAllText(Path.Combine(nativeFolder,"runtime.py")).EndsWith("# user edit"),"later native edits preserved while unchanged owned values restore");
        if(scenario is "replaced" or "unmanaged" or "legacy")Check(File.Exists(Path.Combine(nativeFolder,"runtime.py")) && File.Exists(env),"native "+scenario+" files not adopted or deleted");
    }
}
finally {Directory.Delete(root,true);}