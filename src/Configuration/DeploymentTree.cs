using System.Security.Cryptography;
using System.Text.Json;

namespace HermesOvms.Configuration;

public sealed record DeploymentReceipt(string ParentIdentity,string RootIdentity,string ManifestIdentity,string ManifestSha256);
public sealed record DeploymentEnrollment(string ParentIdentity,string FileIdentity);

public sealed class DeploymentWriter
{
    private readonly ProfileTransaction tx;
    private readonly string root;
    internal sealed record Owned(string Path,string Identity,string? Hash);
    private readonly Dictionary<string,Owned> entries=new(StringComparer.OrdinalIgnoreCase);
    internal DeploymentWriter(ProfileTransaction transaction,string directory){tx=transaction;root=directory;}
    internal static void Validate(string name)
    {
        if(name.Length is 0 or > 768 || name.Split('/').Any(part=>part.Length is 0 or > 160 || part.EndsWith('.') || part.EndsWith(' ') || part.Any(character=>!(char.IsAsciiLetterOrDigit(character)||character is '.' or '-' or '_' or '+' or ' ' or '@' or '!' or '(' or ')')) ||
            System.Text.RegularExpressions.Regex.IsMatch(part,@"^(?:CON|NUL|AUX|PRN|COM[1-9]|LPT[1-9])(?:\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant)))throw new InvalidDataException("Unsafe deployment member.");
    }
    private void Parent(string name){var separator=name.LastIndexOf('/');if(separator>=0) Directory(name[..separator]);}
    public void Directory(string name)
    {
        Validate(name);if(entries.TryGetValue(name,out var existing)){if(existing.Path!=name || existing.Hash!=null)throw new InvalidDataException("Ambiguous directory.");return;}
        Parent(name);var path=Path.Combine(root,name);tx.MakeDirectory(path);entries.Add(name,new(name,tx.DirectoryIdentity(path),null));
    }
    public void Write(string name,Stream source,long size,string? expectedHash,CancellationToken cancellation)
    {
        Validate(name);if(name.Equals("ownership.json",StringComparison.OrdinalIgnoreCase) || entries.ContainsKey(name) || size<0)throw new InvalidDataException("Unexpected deployment member.");
        Parent(name);var path=Path.Combine(root,name);using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using(var file=tx.NewFile(path))
        {
            var buffer=new byte[128*1024];long remaining=size;int count;
            while((count=source.Read(buffer))!=0){cancellation.ThrowIfCancellationRequested();if(count>remaining)throw new InvalidDataException("Oversize deployment member.");remaining-=count;hash.AppendData(buffer,0,count);file.Write(buffer,0,count);}
            if(remaining!=0)throw new EndOfStreamException();file.Flush(true);
        }
        var digest=Convert.ToHexString(hash.GetHashAndReset());if(expectedHash!=null && !digest.Equals(expectedHash,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Deployment digest mismatch.");
        entries.Add(name,new(name,tx.Identity(path)!,digest));
    }
    internal byte[] Manifest()=>JsonSerializer.SerializeToUtf8Bytes(entries.Values.ToArray());
}

public static class DeploymentTree
{
    private const string Name="ovms-deployment-v1";
    private const string EnrollmentName=".hermes-ovms-deployment-v1.json";
    private sealed record Installed(string Plan,DeploymentReceipt Receipt);
    private sealed class Inspection : IDisposable
    {
        internal readonly Stack<IDisposable> Held=new();
        public void Dispose(){while(Held.TryPop(out var item))item.Dispose();}
    }
    internal static IDisposable HoldForInspection(string parent,DeploymentEnrollment ticket,string plan,DeploymentReceipt expected,Action<string,bool>? inspectAccess=null,bool requireServingLayout=false)
    {
        if(!Path.IsPathFullyQualified(parent) || parent!=Path.GetFullPath(parent) || expected.ParentIdentity!=ticket.ParentIdentity)
            throw new IOException("Unexpected inspection parent.");
        var volume=new DriveInfo(Path.GetPathRoot(parent)!);
        if(volume.DriveType!=DriveType.Fixed || volume.DriveFormat!="NTFS")throw new IOException("Local NTFS required.");
        var lease=new Inspection();
        void DirectoryHold(string path,string? identity){lease.Held.Push(ProfileTransaction.HoldExisting(path,true,identity));inspectAccess?.Invoke(path,true);}
        FileStream FileHold(string path,string identity)
        {
            var handle=ProfileTransaction.HoldExisting(path,false,identity);lease.Held.Push(handle);
            inspectAccess?.Invoke(path,false);
            var stream=new FileStream(handle,FileAccess.Read);lease.Held.Push(stream);return stream;
        }
        static byte[] Metadata(FileStream stream){if(stream.Length>4_000_000)throw new IOException("Oversize metadata.");var bytes=new byte[(int)stream.Length];stream.ReadExactly(bytes);return bytes;}
        try
        {
            var chain=new Stack<DirectoryInfo>();for(var dir=new DirectoryInfo(parent);dir!=null;dir=dir.Parent)chain.Push(dir);
            foreach(var dir in chain)DirectoryHold(dir.FullName,dir.FullName==parent?ticket.ParentIdentity:null);
            var record=JsonSerializer.Deserialize<Installed>(Metadata(FileHold(Path.Combine(parent,EnrollmentName),ticket.FileIdentity)));
            if(record!=new Installed(plan,expected))throw new IOException("Inspection generation not enrolled.");
            var root=Path.Combine(parent,Name);DirectoryHold(root,expected.RootIdentity);
            var bytes=Metadata(FileHold(Path.Combine(root,"ownership.json"),expected.ManifestIdentity));
            if(Convert.ToHexString(SHA256.HashData(bytes))!=expected.ManifestSha256)throw new IOException("Edited inspection ledger.");
            var entries=JsonSerializer.Deserialize<DeploymentWriter.Owned[]>(bytes)??throw new InvalidDataException();
            foreach(var entry in entries)DeploymentWriter.Validate(entry.Path);
            if(requireServingLayout)
            {
                var files=entries.Where(entry=>entry.Hash!=null).Select(entry=>entry.Path).ToHashSet(StringComparer.Ordinal);
                if(!files.IsSupersetOf(["ovms/ovms.exe","llm.json","whisper.json","llm/graph.pbtxt","whisper/graph.pbtxt","selection.json"]))
                    throw new IOException("Serving layout lacks required ledger members.");
            }
            foreach(var entry in entries.Where(item=>item.Hash==null).OrderBy(item=>item.Path.Length))DirectoryHold(Path.Combine(root,entry.Path),entry.Identity);
            foreach(var entry in entries.Where(item=>item.Hash!=null))
                if(Convert.ToHexString(SHA256.HashData(FileHold(Path.Combine(root,entry.Path),entry.Identity)))!=entry.Hash)throw new IOException("Edited inspection member.");
            var names=entries.Select(entry=>entry.Path.Replace('/','\\')).Append("ownership.json").ToLookup(path=>Path.GetDirectoryName(path)??"",StringComparer.OrdinalIgnoreCase);
            foreach(var name in entries.Where(entry=>entry.Hash==null).Select(entry=>entry.Path).Prepend(""))
                if(!names[name.Replace('/','\\')].Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Directory.EnumerateFileSystemEntries(Path.Combine(root,name)).Select(Path.GetFileName)))throw new IOException("Unexpected inspection member.");
            return lease;
        }
        catch{lease.Dispose();throw;}
    }
    public static DeploymentEnrollment Enroll(string parent,string identity)
    {
        using var tx=new ProfileTransaction(parent);if(tx.DirectoryIdentity(parent)!=identity)throw new IOException("Replaced enrollment parent.");
        var path=Path.Combine(parent,EnrollmentName);tx.Change(path,null,[]);var ticket=new DeploymentEnrollment(identity,tx.Identity(path)!);tx.Commit();return ticket;
    }
    public static IDisposable HoldPublisherPreview(string parent,DeploymentEnrollment enrollment,string releaseDigest,DeploymentReceipt receipt)
    {
        return HoldForInspection(parent,enrollment,releaseDigest+":Publisher",receipt,requireServingLayout:true);
    }
    private static byte[] Enrollment(ProfileTransaction tx,string parent,DeploymentEnrollment ticket)
    {
        var path=Path.Combine(parent,EnrollmentName);
        if(tx.DirectoryIdentity(parent)!=ticket.ParentIdentity || tx.Identity(path)!=ticket.FileIdentity)throw new IOException("Replaced deployment enrollment.");
        return tx.Read(path)??throw new IOException("Missing enrollment.");
    }
    public static DeploymentReceipt Reconcile(string parent,DeploymentEnrollment ticket,string plan,Action<DeploymentWriter> populate)
    {
        using var tx=new ProfileTransaction(parent);var prior=Enrollment(tx,parent,ticket);
        if(prior.Length!=0)
        {
            var stored=JsonSerializer.Deserialize<Installed>(prior)??throw new InvalidDataException();
            if(stored.Plan!=plan || stored.Receipt.ParentIdentity!=ticket.ParentIdentity)throw new IOException("Another plan already installed.");
            Check(tx,parent,stored.Receipt,false);return stored.Receipt;
        }
        var receipt=Create(tx,parent,ticket.ParentIdentity,populate);
        tx.Change(Path.Combine(parent,EnrollmentName),prior,JsonSerializer.SerializeToUtf8Bytes(new Installed(plan,receipt)));tx.Commit();return receipt;
    }
    public static void Withdraw(string parent,DeploymentEnrollment ticket,DeploymentReceipt? expected)
    {
        using var tx=new ProfileTransaction(parent);var bytes=Enrollment(tx,parent,ticket);
        if(bytes.Length!=0){var installed=JsonSerializer.Deserialize<Installed>(bytes)??throw new InvalidDataException();if(installed.Receipt!=expected || installed.Receipt.ParentIdentity!=ticket.ParentIdentity)throw new IOException("Unexpected enrollment state.");Check(tx,parent,installed.Receipt,true);}
        else if(expected!=null)throw new IOException("Missing installed receipt.");
        tx.Change(Path.Combine(parent,EnrollmentName),bytes,null);tx.Commit();
    }
    public static DeploymentReceipt Create(string privateParent,string expectedIdentity,Action<DeploymentWriter> populate)
    {
        using var tx=new ProfileTransaction(privateParent);var receipt=Create(tx,privateParent,expectedIdentity,populate);tx.Commit();return receipt;
    }
    private static DeploymentReceipt Create(ProfileTransaction tx,string privateParent,string expectedIdentity,Action<DeploymentWriter> populate)
    {
        if(tx.DirectoryIdentity(privateParent)!=expectedIdentity)throw new IOException("Replaced deployment parent.");
        var root=Path.Combine(privateParent,Name);tx.MakeDirectory(root);var writer=new DeploymentWriter(tx,root);populate(writer);
        var bytes=writer.Manifest();if(bytes.Length>4_000_000)throw new InvalidDataException();tx.Change(Path.Combine(root,"ownership.json"),null,bytes);
        return new(expectedIdentity,tx.DirectoryIdentity(root),tx.Identity(Path.Combine(root,"ownership.json"))!,Convert.ToHexString(SHA256.HashData(bytes)));
    }
    public static void Check(string privateParent,DeploymentReceipt receipt,bool remove=false)
    {
        using var tx=new ProfileTransaction(privateParent);Check(tx,privateParent,receipt,remove);if(remove)tx.Commit();
    }
    private static void Check(ProfileTransaction tx,string privateParent,DeploymentReceipt receipt,bool remove)
    {
        if(tx.DirectoryIdentity(privateParent)!=receipt.ParentIdentity)throw new IOException("Replaced deployment parent.");
        var root=Path.Combine(privateParent,Name);if(tx.DirectoryIdentity(root)!=receipt.RootIdentity)throw new IOException("Replaced deployment directory.");
        var journal=Path.Combine(root,"ownership.json");if(tx.Identity(journal)!=receipt.ManifestIdentity)throw new IOException("Replaced deployment ledger.");var bytes=tx.Read(journal)??throw new IOException("Missing deployment ledger.");
        if(Convert.ToHexString(SHA256.HashData(bytes))!=receipt.ManifestSha256)throw new IOException("Edited deployment ledger.");
        var entries=JsonSerializer.Deserialize<DeploymentWriter.Owned[]>(bytes)??throw new InvalidDataException();
        foreach(var directory in entries.Where(entry=>entry.Hash==null)){DeploymentWriter.Validate(directory.Path);if(tx.DirectoryIdentity(Path.Combine(root,directory.Path))!=directory.Identity)throw new IOException("Replaced owned directory.");}
        var children=entries.Select(entry=>entry.Path).Append("ownership.json").ToLookup(path=>Path.GetDirectoryName(path.Replace('/','\\'))??"",path=>Path.GetFileName(path.Replace('/','\\')),StringComparer.OrdinalIgnoreCase);
        foreach(var directory in entries.Where(entry=>entry.Hash==null).Select(entry=>entry.Path.Replace('/','\\')).Prepend(""))
        {
            var actual=Directory.EnumerateFileSystemEntries(Path.Combine(root,directory)).Select(path=>Path.GetFileName(path)!);
            if(!children[directory].ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(actual))throw new IOException("Deployment member set changed.");
        }
        foreach(var entry in entries.Reverse())
        {
            DeploymentWriter.Validate(entry.Path);var path=Path.Combine(root,entry.Path);
            if(entry.Hash==null){if(tx.DirectoryIdentity(path)!=entry.Identity)throw new IOException("Replaced owned directory.");if(remove)tx.DeleteEmptyDirectory(path);}
            else {if(tx.Identity(path)!=entry.Identity)throw new IOException($"Replaced owned file: {entry.Path}.");using(var file=tx.ExistingFile(path))if(Convert.ToHexString(SHA256.HashData(file))!=entry.Hash)throw new IOException("Edited owned file.");if(remove)tx.DeleteFile(path);}
        }
        if(remove){tx.DeleteFile(journal);tx.DeleteEmptyDirectory(root);}
    }
}