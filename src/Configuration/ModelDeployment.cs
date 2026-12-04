using System.IO.Compression;
using System.Text.Json;
using HermesOvms.Installer;

namespace HermesOvms.Configuration;

public static class ModelDeployment
{
    public static DeploymentReceipt Install(string parent,DeploymentEnrollment enrollment,ReleaseAuthority authority,byte[] payload,byte[] signature,
        CachedRelease cached,byte[] overlay,byte[] llmGraph,byte[] whisperGraph,IDiagnostics diagnostics,CancellationToken token=default)
    {
        if(ProvisioningCache.InspectRootIdentity(parent)!=enrollment.ParentIdentity)throw new IOException("Unapproved parent.");
        if(payload.Length is 0 or >65536)throw new InvalidDataException();payload=payload.ToArray();
        var targets=authority.Accept(payload,signature);var doc=JsonSerializer.Deserialize<ReleaseDocument>(payload)!;
        if(doc.Provisioning is not {} profile || cached.LockSha256!=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)) || !Enum.IsDefined(cached.RequestedView))throw new InvalidDataException("Invalid development deployment.");
        var members=doc.Targets.ToDictionary(target=>target.Id);var reader=new VerifiedReader(authority,diagnostics);
        return DeploymentTree.Reconcile(parent,enrollment,cached.LockSha256+":"+cached.RequestedView,writer=>{
            void Data(string name,byte[] bytes,string digest)=>writer.Write(name,new MemoryStream(bytes,false),bytes.Length,digest,token);
            foreach(var target in targets)
            {
                var member=members[target.Artifact.Id];
                reader.ReadForDevelopmentDeploymentAsync(target,cached.Operations[member.Id],stream=>{
                    if(member.Policy.Kind=="ovms") {Extract(stream,writer,token);return;}
                    var name=(member.Policy.Repository==profile.Llm.Repository?"llm/":"whisper/")+member.Policy.Member;
                    if(name=="llm/generation_config.json" && cached.RequestedView==ModelView.DevelopmentOverlay)Data(name,overlay,profile.CandidateGenerationSha256);
                    else writer.Write(name,stream,member.Size,member.Digest,token);
                },token).GetAwaiter().GetResult();
            }
            Data("llm/graph.pbtxt",llmGraph,profile.Llm.GraphSha256);Data("whisper/graph.pbtxt",whisperGraph,profile.Whisper.GraphSha256);
            void Json(string name,object value){var bytes=JsonSerializer.SerializeToUtf8Bytes(value);writer.Write(name,new MemoryStream(bytes),bytes.Length,null,token);}
            void Graph(string folder,string alias)=>Json(folder+".json",new {model_config_list=Array.Empty<object>(),mediapipe_config_list=new[]{new{name=alias,base_path=Path.Combine(parent,"ovms-deployment-v1",folder)}}});
            Graph("llm",profile.Llm.Alias);Graph("whisper",profile.Whisper.Alias);
            Json("selection.json",new {schema=1,release=cached.LockSha256,view=cached.RequestedView.ToString(),overlay=cached.RequestedView==ModelView.DevelopmentOverlay?profile.OverlayVersion:null});
            token.ThrowIfCancellationRequested();
        });
    }

    internal static void Extract(Stream stream,DeploymentWriter writer,CancellationToken token)
    {
        using var archive=new ZipArchive(stream,ZipArchiveMode.Read,true);if(archive.Entries.Count is 0 or > 6000)throw new InvalidDataException("Unsupported archive entry count.");
        long expanded=0;var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();var name=entry.FullName;bool directory=name.EndsWith('/');if(directory)name=name[..^1];
            DeploymentWriter.Validate(name);var type=(entry.ExternalAttributes>>16)&0xf000;
            if(!(name=="ovms"||name.StartsWith("ovms/",StringComparison.Ordinal)) || !seen.Add(name) || type is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint)!=0 || directory && entry.Length!=0 ||
                entry.Length>512L<<20 || (expanded=checked(expanded+entry.Length))>2L<<30)throw new InvalidDataException("Unsupported archive member.");
            if(directory)writer.Directory(name);else {using var content=entry.Open();writer.Write(name,content,entry.Length,null,token);}
        }
    }
}