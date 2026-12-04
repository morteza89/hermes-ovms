using System.Diagnostics;
using System.Text.Json;
using HermesOvms.Configuration;

var profile=IntegrationProfile.Load("config/integration-v1.json");var assets=Path.GetFullPath("plugins/intel-ovms-stt");
void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
void Denied(Action operation,string label){try{operation();}catch(IOException){Check(true,label);return;}throw new Exception(label);}
void Apply(ConfigurationManager manager,IntegrationAction action)=>manager.Apply(manager.Preview(action));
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
}
finally {Directory.Delete(root,true);}