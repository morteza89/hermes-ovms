using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.RepresentationModel;

namespace HermesOvms.Configuration;

public enum IntegrationAction { Register, ActivateLlm, ActivateStt, RestoreSelections, Remove }
public sealed record RoutingSummary(int ProviderCount,bool TargetRegistered,bool MainSelected,bool SttSelected,bool ExplicitFallback,bool AuxiliaryConfigured);
public sealed record ConfigurationPlan(int Version, IntegrationAction Action, string Approval, RoutingSummary Current, string[] Changes, string[] Notices);
internal sealed record OwnedValue(string? Before,string After);
internal sealed class Receipt
{
    public int Version {get;set;}=1;
    public string Provider {get;set;}="";
    public string WhisperAlias {get;set;}="";
    public Dictionary<string,OwnedValue> Values {get;set;}=[];
    public Dictionary<string,string> Files {get;set;}=[];
    public Dictionary<string,string> Identities {get;set;}=[];
    public List<string> Parents {get;set;}=[];
    public bool PluginDirectory {get;set;}
    public bool PluginsDirectory {get;set;}
    public bool ConfigCreated {get;set;}
}

public sealed class ConfigurationManager
{
    private const string Plugin="intel-ovms-stt";
    private const string PreviousLlmRuntimeSha256="0761D346A9A6B18CA027D84F3350CB8957E63EFF80C065B506167AA6B5F58976";
    internal static bool CanUpgradeLlmRuntime(string name,string digest,bool registered) =>
        name=="runtime.py" && registered && digest==PreviousLlmRuntimeSha256;
    private readonly string home, assets, llmProviderAssets;
    private readonly IntegrationProfile profile;
    internal Action? BeforeCommit {get;set;}
    public ConfigurationManager(HermesInstallation installation,IntegrationProfile profile,string pluginAssets,string? llmProviderAssets=null)
    { profile.Validate(); this.profile=profile;home=Path.GetFullPath(installation.Home);assets=Path.GetFullPath(pluginAssets);llmProviderAssets=llmProviderAssets??Path.Combine(AppContext.BaseDirectory,"plugins","intel-ovms-llm");this.llmProviderAssets=Path.GetFullPath(llmProviderAssets); }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static bool SameJson(string? left,string? right)
    {
        if(left==null || right==null)return left==right;
        try{return JsonNode.DeepEquals(JsonNode.Parse(left),JsonNode.Parse(right));}
        catch(JsonException){return false;}
    }
    public ConfigurationPlan Preview(IntegrationAction action)=>Process(action,null);
    public void Apply(ConfigurationPlan approved)=>Process(approved.Action,approved);

    private ConfigurationPlan Process(IntegrationAction action,ConfigurationPlan? approved)
    {
        using var tx=new ProfileTransaction(home);
        var config=Path.Combine(home,"config.yaml"); var journal=Path.Combine(home,".hermes-ovms-ownership-v1.json");
        var plugins=Path.Combine(home,"plugins"); var folder=Path.Combine(plugins,Plugin);
        var hasPlugins=Directory.Exists(plugins);var hasFolder=Directory.Exists(folder);
        if(hasPlugins)tx.Pin(plugins);if(hasFolder)tx.Pin(folder);
        var raw=tx.Read(config);var stored=tx.Read(journal);
        var receipt=stored==null?new Receipt{Provider=profile.Provider,WhisperAlias=profile.Whisper.Alias,ConfigCreated=raw==null}:JsonSerializer.Deserialize<Receipt>(stored)??throw new InvalidDataException("Invalid ownership record.");
        string providerPath="providers."+profile.Provider;
        string[] allowed=[providerPath,"plugins.enabled","model.provider","model.default","stt.provider"];
        if(receipt.Version!=1 || receipt.Provider!=profile.Provider || receipt.WhisperAlias!=profile.Whisper.Alias || receipt.Values.Keys.Except(allowed).Any() || receipt.Files.Keys.Except(IntegrationProfile.Members).Any() || receipt.Parents.Except(["plugins","providers","model","stt"]).Any())throw new InvalidDataException("Ownership record incompatible.");
        var input=raw??[];var bom=input.AsSpan().StartsWith(new byte[]{239,187,191});var utf8=new UTF8Encoding(false,true);
        var doc=new ProfileDocument(utf8.GetString(input,bom?3:0,input.Length-(bom?3:0)));
        var current=new RoutingSummary((doc.Node("providers") as YamlMappingNode)?.Children.Count??0,doc.Node(providerPath)!=null,(doc.Node("model.provider") as YamlScalarNode)?.Value=="custom:"+profile.Provider,(doc.Node("stt.provider") as YamlScalarNode)?.Value==Plugin,doc.Node("fallback_model") is not (null or YamlSequenceNode {Children.Count:0}),doc.Node("auxiliary")!=null);
        var changes=new List<string>();var notes=new List<string>();var writes=new Dictionary<string,(byte[]? Before,byte[]? After)>();
        var observations=new List<string>{home,action.ToString(),JsonSerializer.Serialize(profile),Hash(input),stored==null?"absent":Hash(stored),hasFolder.ToString(),hasPlugins.ToString()};
        var registration=JsonSerializer.Serialize(new {base_url=profile.BaseUrl,default_model=profile.Llm.Alias,api_mode="chat_completions",api_key="no-key-required"});
        void Set(string key,string after)
        {
            var before=doc.Raw(key);
            if(receipt.Values.TryGetValue(key,out var existing) && !SameJson(before,existing.After) && before!=existing.After)throw new IOException("User changed owned setting: "+key);
            if(before==after || SameJson(before,after))return;
            var parent=key.Split('.')[0]; if(doc.Node(parent)==null && !receipt.Parents.Contains(parent))receipt.Parents.Add(parent);
            doc.Set(key,after);receipt.Values[key]=new(existing?.Before??before,doc.Raw(key)!);changes.Add("set "+key);
        }
        void Restore(string key)
        {
            if(!receipt.Values.TryGetValue(key,out var value))return;
            if(doc.Raw(key)!=value.After && !SameJson(doc.Raw(key),value.After)){if(key=="plugins.enabled" && doc.RemoveMember(key,Plugin))changes.Add("remove STT enable entry only");notes.Add("Preserved user edit: "+key);receipt.Values.Remove(key);return;}
            doc.Set(key,value.Before);receipt.Values.Remove(key);changes.Add("restore "+key);
        }
        bool Listed(string key)
        {
            if(doc.Node(key)==null)return false;
            if(doc.Node(key) is not YamlSequenceNode list || list.Children.Any(child=>child is not YamlScalarNode))throw new InvalidDataException("Unexpected plugin list format.");
            return list.Children.OfType<YamlScalarNode>().Any(item=>item.Value==Plugin);
        }
        if(action==IntegrationAction.Register)
        {
            bool Matches(YamlNode node)=>node is YamlScalarNode scalar && string.Equals(scalar.Value?.Trim().Replace(' ','-'),profile.Provider,StringComparison.OrdinalIgnoreCase);
            bool Alias(YamlNode entry)=>entry is YamlMappingNode map && new[]{"name","provider_key"}.Any(field=>map.Children.TryGetValue(new YamlScalarNode(field),out var value) && Matches(value));
            if(doc.Node("providers") is YamlMappingNode modern && modern.Children.Any(entry=>Matches(entry.Key) && entry.Key.ToString()!=profile.Provider || Alias(entry.Value)) || doc.Node("custom_providers") switch {
                null=>false, YamlMappingNode legacy=>legacy.Children.Keys.Any(Matches),
                YamlSequenceNode list=>list.Children.Any(Alias), _=>true})throw new IOException("Provider identity conflicts with existing configuration.");
            if(doc.Node(providerPath)!=null && !receipt.Values.ContainsKey(providerPath))throw new IOException("Provider name is already user-owned.");
            if(Listed("plugins.disabled"))throw new IOException("STT plugin explicitly disabled; review before registering.");
            Set(providerPath,registration);
            if(!Listed("plugins.enabled"))
            {
                var previous=doc.Raw("plugins.enabled");
                if(previous==null || previous=="[]")Set("plugins.enabled","["+Plugin+"]");
                else if(doc.Node("plugins.enabled") is YamlSequenceNode list && list.Style==YamlDotNet.Core.Events.SequenceStyle.Flow && previous.EndsWith(']'))Set("plugins.enabled",previous[..^1]+", "+Plugin+"]");
                else if(doc.Node("plugins.enabled") is YamlSequenceNode block && previous.StartsWith('-'))Set("plugins.enabled",previous+(doc.Text.Contains("\r\n")?"\r\n":"\n")+new string(' ',(int)block.Start.Column-1)+"- "+Plugin);
                else throw new InvalidDataException("Unsupported enabled-plugin list layout.");
            }
            if(!hasPlugins){receipt.PluginsDirectory=true;changes.Add("create plugins directory");}
            if(!hasFolder){receipt.PluginDirectory=true;changes.Add("create STT directory");}

            var envPath=Path.Combine(home,".env");
            var envExisting=tx.Read(envPath);
            var envUtf8=new UTF8Encoding(false,true);
            var envText=envExisting==null?"":envUtf8.GetString(envExisting).Replace("\r\n","\n").Replace('\r','\n');
            var envLines=envText.Split('\n').ToList();
            void SetEnv(string key,string value)
            {
                var prefix=key+"=";
                var index=envLines.FindIndex(line=>line.StartsWith(prefix,StringComparison.Ordinal));
                if(index>=0)envLines[index]=prefix+value;else envLines.Add(prefix+value);
            }
            SetEnv("HERMES_OVMS_API_KEY","no-key-required");
            SetEnv("HERMES_OVMS_BASE_URL","http://127.0.0.1:18082/v1");
            var envNext=envUtf8.GetBytes(string.Join("\n",envLines.Where(line=>line.Length>0))+"\n");
            if(!envNext.AsSpan().SequenceEqual(envExisting??[]))writes[envPath]=(envExisting,envNext);

            if(Directory.Exists(llmProviderAssets))
            {
                var modelProviders=Path.Combine(home,"plugins","model-providers");
                var llmProviderFolder=Path.Combine(modelProviders,"intel-ovms-llm");
                foreach(var payloadPath in Directory.EnumerateFiles(llmProviderAssets,"*",SearchOption.TopDirectoryOnly))
                {
                    var name=Path.GetFileName(payloadPath);
                    if(name is "__pycache__")continue;
                    var target=Path.Combine(llmProviderFolder,name);
                    var payload=File.ReadAllBytes(payloadPath);
                    var existing=tx.Read(target);
                    observations.Add("llm:"+name+":"+(existing==null?"absent":Hash(existing)));
                    if(existing!=null && !existing.AsSpan().SequenceEqual(payload))
                    {
                        if(!CanUpgradeLlmRuntime(name,Hash(existing),stored!=null && receipt.Values.ContainsKey(providerPath)))throw new IOException("Existing OVMS model-provider plugin differs: "+name);
                        writes[target]=(existing,payload);changes.Add("upgrade OVMS model provider "+name);
                    }
                    if(existing==null){writes[target]=(null,payload);changes.Add("install OVMS model provider "+name);}
                }
            }
        }
        foreach(var name in IntegrationProfile.Members)
        {
            var target=Path.Combine(folder,name);var existing=hasFolder?tx.Read(target):null;var digest=existing==null?null:Hash(existing);observations.Add(digest??"absent");
            if(action==IntegrationAction.Register)
            {
                var payload=File.ReadAllBytes(Path.Combine(assets,name));if(Hash(payload)!=profile.PluginFiles[name])throw new InvalidDataException("Unverified STT plugin input.");
                if(existing!=null && (digest!=profile.PluginFiles[name] || receipt.Files.ContainsKey(name) && receipt.Identities.GetValueOrDefault(name)!=tx.Identity(target)) || existing==null && hasFolder && !receipt.PluginDirectory)throw new IOException("Existing plugin is different or incomplete.");
                if(existing==null){writes[target]=(null,payload);receipt.Files[name]=Hash(payload);changes.Add("install "+name);}
            }
            if(action==IntegrationAction.ActivateStt && digest!=profile.PluginFiles[name])throw new IOException("STT plugin verification failed.");
            if(action==IntegrationAction.Remove && receipt.Files.TryGetValue(name,out var owned))
            {if(digest==owned && receipt.Identities.GetValueOrDefault(name)==tx.Identity(target)){writes[target]=(existing,null);changes.Add("remove "+name);}else notes.Add("Preserved changed, replaced or absent plugin member: "+name);receipt.Files.Remove(name);receipt.Identities.Remove(name);}
        }
        if(action is IntegrationAction.ActivateLlm or IntegrationAction.ActivateStt)
        {
            if(stored==null || !SameJson(doc.Raw(providerPath),registration))throw new InvalidOperationException("Register the reviewed integration first.");
            if(action==IntegrationAction.ActivateStt)
            {
                if(!Listed("plugins.enabled") || Listed("plugins.disabled") || doc.Node("stt.enabled") is YamlScalarNode {Value:"false"})throw new IOException("STT disabled by user.");
                Set("stt.provider",Plugin);
            }
            else
            {
                if(doc.Node("fallback_model") is not (null or YamlSequenceNode {Children.Count:0}) || doc.Node("model.base_url")!=null || doc.Node("model.api_key")!=null || doc.Node("model.api_mode")!=null)throw new IOException("Existing main-route override or fallback; left unchanged.");
                if(doc.Node("auxiliary") is YamlMappingNode aux && aux.Children.Values.OfType<YamlMappingNode>().Any(task=>task.Children.Any(entry=>entry.Key.ToString() is "base_url" or "api_key" or "model" or "provider" or "fallback_chain" && entry.Value.ToString() is not ("" or "auto" or "[]"))))throw new IOException("Explicit auxiliary route requires review; left unchanged.");
                Set("model.provider","custom:"+profile.Provider);Set("model.default",profile.Llm.Alias);
                notes.Add("Main route only. Auxiliary auto-discovery is independent; configuration is not an egress boundary.");
            }
        }
        if(action is IntegrationAction.RestoreSelections or IntegrationAction.Remove)
        {
            var pair=new[]{"model.provider","model.default"};
            if(pair.Any(key=>receipt.Values.TryGetValue(key,out var value) && doc.Raw(key)!=value.After)){
                foreach(var key in pair)receipt.Values.Remove(key);
                notes.Add("Preserved user-edited model selection as a pair.");
            } else foreach(var key in pair)Restore(key);
            Restore("stt.provider");
            if(action==IntegrationAction.Remove){Restore("plugins.enabled");if(doc.Node("model") is YamlMappingNode && doc.Node("model.provider") is YamlScalarNode selected && string.Equals(selected.Value?.Trim().Replace(' ','-'),"custom:"+profile.Provider,StringComparison.OrdinalIgnoreCase))notes.Add("Preserved provider referenced by current model selection.");else Restore(providerPath);}
            foreach(var key in receipt.Parents.ToArray())
                if(doc.Node(key) is YamlScalarNode {Value:null or ""}){doc.Set(key,null);receipt.Parents.Remove(key);}
        }
        if(action is IntegrationAction.Register or IntegrationAction.ActivateStt)notes.Add("Hermes 0.22 reads stt.provider at runtime; config set can warn that this key is unrecognized. Whisper alias comes from manager enrollment.");
        byte[]? nextConfig=bom?[239,187,191,..utf8.GetBytes(doc.Text)]:utf8.GetBytes(doc.Text);
        if((action==IntegrationAction.Remove && receipt.ConfigCreated || raw==null) && nextConfig.Length==0)nextConfig=null;
        byte[]? nextReceipt=action==IntegrationAction.Remove || stored==null && action==IntegrationAction.RestoreSelections?null:JsonSerializer.SerializeToUtf8Bytes(receipt);
        bool Different(byte[]? old,byte[]? next)=>old==null?next!=null:next==null || !old.AsSpan().SequenceEqual(next);
        if(Different(raw,nextConfig))writes[config]=(raw,nextConfig);
        var plan=new ConfigurationPlan(1,action,Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(observations))),current,changes.ToArray(),notes.ToArray());
        if(approved==null)return plan;
        if(approved.Version!=1 || approved.Approval!=plan.Approval)throw new IOException("Preview expired; review current configuration.");
        if(action==IntegrationAction.Register)
        {
            if(!hasPlugins)tx.MakeDirectory(plugins);
            if(!hasFolder)tx.MakeDirectory(folder);
            if(Directory.Exists(llmProviderAssets))
            {
                var modelProviders=Path.Combine(home,"plugins","model-providers");
                var llmProviderFolder=Path.Combine(modelProviders,"intel-ovms-llm");
                if(!Directory.Exists(modelProviders))tx.MakeDirectory(modelProviders);
                if(!Directory.Exists(llmProviderFolder))tx.MakeDirectory(llmProviderFolder);
            }
        }
        foreach(var (path,write) in writes)tx.Change(path,write.Before,write.After);
        if(action==IntegrationAction.Register){foreach(var name in receipt.Files.Keys)receipt.Identities[name]=tx.Identity(Path.Combine(folder,name))??throw new IOException("Cannot establish plugin ownership.");nextReceipt=JsonSerializer.SerializeToUtf8Bytes(receipt);}
        if(Different(stored,nextReceipt))tx.Change(journal,stored,nextReceipt);
        if(action==IntegrationAction.Remove){if(hasFolder && receipt.PluginDirectory)tx.DropDirectory(folder);if(hasPlugins && receipt.PluginsDirectory)tx.DropDirectory(plugins);}
        BeforeCommit?.Invoke();tx.Commit();return plan;
    }
}