using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HermesOvms.Installer;

if (args is not ["--issue-development-snapshot"]) return 2;
const string output = "experiments/4B/";
if (File.Exists(output+"release.json") || File.Exists(output+"release.cms.b64")) throw new IOException("Existing snapshot preserved.");
const string llmRevision="f2377291372c62c0114ee20a094261fa3b193b0b", whisperRevision="0250c28d68c7c10d6b5cb39707e876c0c66ab6f8";
const string llmRepo="OpenVINO/Qwen3.5-4B-int4-ov", whisperRepo="OpenVINO/whisper-large-v3-turbo-fp16-ov";
const string llmDir="experiments/3A.1/obj/"+llmRevision, whisperDir="experiments/2B/obj/v2026.5.0/models/"+whisperRevision;
static string Hash(string path) { using var file=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
static void Match(string expected,string actual) { if(!expected.Equals(actual,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Baseline digest mismatch."); }
var targets=new List<ReleaseTarget>();
void Member(string prefix,string repo,string revision,string dir,string name,long size,string algorithm,string digest,string license)
{
    if(Path.GetFileName(name)!=name)throw new InvalidDataException();
    var file=new FileInfo(Path.Combine(dir,name)); if(file.Length!=size)throw new InvalidDataException();
    var sha=Hash(file.FullName);
    if(algorithm=="sha256") Match(digest,sha);
    else if(algorithm=="git-blob-sha1") {using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA1);hash.AppendData(Encoding.ASCII.GetBytes($"blob {size}\0"));hash.AppendData(File.ReadAllBytes(file.FullName));Match(digest,Convert.ToHexString(hash.GetHashAndReset()));}
    else throw new InvalidDataException();
    targets.Add(new(prefix+name.Replace('.','-'),revision,1,size,sha,new("model",$"https://huggingface.co/{repo}/resolve/{revision}/{name}","","","","","","",repo,revision,name,license,true,false)));
}
var zip="experiments/2B/obj/v2026.5.0/ovms_windows.zip"; var zipHash=Hash(zip);
Match("94744157f0a6a82185b16a8682a859e0ccba0a5b424a1f39cef3ccd8d7a4b846",zipHash);
targets.Add(new("ovms","2026.5.0",1,147065554,zipHash,new("ovms","https://github.com/openvinotoolkit/model_server/releases/download/v2026.5.0/ovms_windows.zip","","","x64","","","","","","","",true,false)));
using var llm=JsonDocument.Parse(File.ReadAllBytes("experiments/3A.1/publisher-inventory.json"));
if(llm.RootElement.GetProperty("revision").GetString()!=llmRevision || llm.RootElement.GetProperty("repository").GetString()!=llmRepo)throw new InvalidDataException();
foreach(var item in llm.RootElement.GetProperty("files").EnumerateArray())Member("llm-",llmRepo,llmRevision,llmDir,item.GetProperty("name").GetString()!,item.GetProperty("bytes").GetInt64(),item.GetProperty("algorithm").GetString()!,item.GetProperty("digest").GetString()!,"Apache-2.0");
using var whisper=JsonDocument.Parse(File.ReadAllBytes("experiments/2B/verified-model.json"));
foreach(var item in whisper.RootElement.EnumerateObject()) {if(item.Value.GetProperty("revision").GetString()!=whisperRevision)throw new InvalidDataException();Member("stt-",whisperRepo,whisperRevision,whisperDir,item.Name,item.Value.GetProperty("bytes").GetInt64(),"sha256",item.Value.GetProperty("sha256").GetString()!,"MIT");}
if(targets.Count!=46)throw new InvalidDataException();
var profile=new ProvisioningProfile(1,"0.4.0","0.22.0",Hash("config/integration-v1.json"),"ovms","2026.5.0",new(llmRepo,llmRevision,"qwen3.5-4b-int4-ov",Hash(llmDir+"/graph.pbtxt")),new(whisperRepo,whisperRevision,"whisper-large-v3-turbo-fp16-ov",Hash(whisperDir+"/graph.pbtxt")),Hash(output+"gpu-development.json"),"0.1.0","qwen35-eos-v1",Hash(llmDir+"/generation_config.json"),Hash("experiments/4A.2/qwen35-eos-v1/generation_config.json"),24L<<30,10L<<30,10L<<30,"private-ntfs-v1");
Match("FEFEFCFFDFB0E0815BD92C5F6B4D224967888F24F01B7FD85481B46310EA0E2D",profile.Llm.GraphSha256);
Match("FFE48D46E26CF002C962CAD9589D6DA9F9ADBE312F554AADEC39A9B7BA3ED63C",profile.Whisper.GraphSha256);
Match("DA3D924DC66D183425E82C89BF43ECBDDAE398689F11D67C5A72C723F6A1C62E",profile.CandidateGenerationSha256);
var now=DateTimeOffset.UtcNow;var doc=new ReleaseDocument(2,"hermes-ovms","development",1,now,now.AddDays(14),targets.ToArray()){Provisioning=profile};
var payload=JsonSerializer.SerializeToUtf8Bytes(doc,new JsonSerializerOptions{WriteIndented=true});var digest=Convert.ToHexString(SHA256.HashData(payload));
using var key=RSA.Create(3072);using var cert=new CertificateRequest("CN=Hermes OVMS development snapshot",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddDays(-1),doc.Expires);
var pin=Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));var cms=new SignedCms(new ContentInfo(payload),true);cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber,cert,key){IncludeOption=X509IncludeOption.EndCertOnly,DigestAlgorithm=new Oid("2.16.840.1.101.3.4.2.1")},true);
var temp=Directory.CreateTempSubdirectory();try {var authority=new ReleaseAuthority(temp.FullName,doc.Product,doc.Channel,digest,[new(pin,1,1)],targets.ToDictionary(target=>target.Id,target=>target.Policy),TimeProvider.System);if(authority.Accept(payload,cms.Encode()).Count!=46)throw new InvalidDataException();}finally{temp.Delete(true);}
using(var file=new FileStream(output+"release.json",FileMode.CreateNew))file.Write(payload);
using(var file=new FileStream(output+"release.cms.b64",FileMode.CreateNew))file.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(cms.Encode())));
Console.WriteLine($"46 verified targets, lock SHA-256 {digest}, development SPKI {pin}, expires {doc.Expires:O}");return 0;