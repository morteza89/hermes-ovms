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

    internal static string Identity(SafeFileHandle file, bool directory = false)
    {
        if (!GetFileInformationByHandle(file, out var info) || ((FileAttributes)info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (!directory && (info.Links != 1 || ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)))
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

    private static void RequireOwner(SafeFileHandle file, string path, Guid operation, string role, string? expectedIdentity)
    {
        var identity = Identity(file);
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
}