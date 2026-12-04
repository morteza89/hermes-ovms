using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.Installer;

[SupportedOSPlatform("windows")]
internal static class TransactionFiles
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information information);

    internal static string Identity(SafeFileHandle file, bool directory = false) => Identity(file, directory, 1);

    private static string Identity(SafeFileHandle file, bool directory, uint links)
    {
        if (!GetFileInformationByHandle(file, out var info) || ((FileAttributes)info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (!directory && (info.Links != links || ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)))
            throw new InvalidDataException("Unsafe transaction file identity.");
        return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}{info.CreatedHigh:X8}{info.CreatedLow:X8}";
    }

    internal static bool Present(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Unsafe transaction entry.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static byte[] Receipt(Guid operation, string role, string identity) => Encoding.ASCII.GetBytes($"HermesOvms/1:{operation:N}:{role}:{identity}");
    internal static string MarkNew(FileStream file, Guid operation, string role)
    {
        var identity = Identity(file.SafeFileHandle);
        using var receipt = new FileStream(file.Name + ":hermes-transaction", FileMode.CreateNew, FileAccess.Write, FileShare.None);
        receipt.Write(Receipt(operation, role, identity)); receipt.Flush(true);
        return identity;
    }

    internal static void RequireOwner(FileStream file, Guid operation, string role, string? expectedIdentity = null)
        => RequireOwner(file.SafeFileHandle, file.Name, operation, role, expectedIdentity);

    private static void RequireOwner(SafeFileHandle file, string path, Guid operation, string role, string? expectedIdentity, uint links = 1)
    {
        var identity = Identity(file, false, links);
        if (expectedIdentity != null && identity != expectedIdentity) throw new InvalidDataException("Transaction file was replaced.");
        var expected = Receipt(operation, role, identity);
        try
        {
            using var receipt = new FileStream(path + ":hermes-transaction", FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (receipt.Length == expected.Length)
            {
                var bytes = new byte[expected.Length]; receipt.ReadExactly(bytes);
                if (bytes.AsSpan().SequenceEqual(expected)) return;
            }
        }
        catch (FileNotFoundException) { }
        throw new InvalidDataException("Transaction ownership not established.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, FileMode disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte disposition, uint size);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LinkHeader { public byte Replace; public IntPtr Root; public uint NameBytes; public char First; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public IntPtr Status; public nuint Information; }
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, IntPtr data, uint length, int informationClass);

    internal static bool HasPublicationPair(string staging)
    {
        using var file = File.OpenRead(staging);
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info)) throw new IOException("Cannot inspect staged file.");
        return info.Links == 2;
    }

    internal static void Publish(string staging, string destination, Guid operation, string role, string? expectedIdentity,
        bool replace, bool resume = false, Action? afterLink = null, Action<FileStream>? validatePair = null)
    {
        const uint deleteAndAttributes = 0x10180, openReparsePoint = 0x00200000;
        const int fileLinkInformation = 11;
        using var source = CreateFileW(staging, deleteAndAttributes, FileShare.Read, IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (source.IsInvalid) throw new IOException("Cannot lock staged publication.");
        RequireOwner(source, staging, operation, role, expectedIdentity, resume ? 2u : 1u);
        var identity = Identity(source, false, resume ? 2u : 1u);
        if (!resume)
        {
            var name = Encoding.Unicode.GetBytes(@"\??\" + destination);
            var offset = Marshal.OffsetOf<LinkHeader>(nameof(LinkHeader.First)).ToInt32();
            var length = checked(offset + name.Length);
            var buffer = Marshal.AllocHGlobal(Math.Max(length, Marshal.SizeOf<LinkHeader>()));
            try
            {
                Marshal.StructureToPtr(new LinkHeader { Replace = replace ? (byte)1 : (byte)0, NameBytes = (uint)name.Length }, buffer, false);
                Marshal.Copy(name, 0, buffer + offset, name.Length);
                var status = NtSetInformationFile(source, out _, buffer, (uint)length, fileLinkInformation);
                if (status != 0) throw new IOException($"NTFS link publication failed ({status:X8}).");
            }
            finally { Marshal.FreeHGlobal(buffer); }
            afterLink?.Invoke();
        }
        using var published = CreateFileW(destination, 0x80000080, FileShare.Read | FileShare.Delete, IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (published.IsInvalid || Identity(published, false, 2) != identity) throw new InvalidDataException("Unexpected publication pair.");
        using var contents = new FileStream(published, FileAccess.Read);
        validatePair?.Invoke(contents);
        byte delete = 1;
        if (!SetFileInformationByHandle(source, 4, ref delete, 1)) throw new IOException("Cannot retire staged publication name.");
    }

    internal static FileStream OpenOwnedRead(string path, Guid operation, string role, string expectedIdentity)
    {
        var handle = CreateFileW(path, 0x80000000, FileShare.Read, IntPtr.Zero, FileMode.Open, 0x00200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException("Cannot open verified read candidate.");
            RequireOwner(handle, path, operation, role, expectedIdentity);
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void DeleteOwned(string path, Guid operation, string role, string? expectedIdentity = null)
    {
        const uint deleteAndReadAttributes = 0x10080, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(path, deleteAndReadAttributes, FileShare.Read, IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Cannot lock cleanup candidate.");
        RequireOwner(handle, path, operation, role, expectedIdentity);
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1)) throw new IOException("Owned temporary cleanup failed.");
    }

    internal static void DeleteVerified(string path, Guid operation, string role, string identity, Artifact artifact)
    {
        using var handle=CreateFileW(path,0x80010000,FileShare.Read,IntPtr.Zero,FileMode.Open,0x00200000,IntPtr.Zero);
        if(handle.IsInvalid) throw new IOException("Cannot lock cache entry for removal.");
        RequireOwner(handle,path,operation,role,identity);
        using var stream=new FileStream(handle,FileAccess.Read);
        if(stream.Length!=artifact.SizeBytes || !new ArtifactVerifier().VerifyAsync(artifact,stream,default).GetAwaiter().GetResult()) throw new InvalidDataException("Modified cache entry preserved.");
        byte delete=1;
        if(!SetFileInformationByHandle(handle,4,ref delete,1)) throw new IOException("Cannot remove verified cache entry.");
    }
}