using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.Configuration;

internal sealed class ProfileTransaction : IDisposable
{
    private readonly SafeFileHandle transaction;
    private readonly List<SafeFileHandle> directories = [];
    internal ProfileTransaction(string home)
    {
        transaction = CreateTransaction(0,0,0,0,0,0,null);
        if (transaction.IsInvalid) Fail();
        try
        {
            var chain = new Stack<DirectoryInfo>();
            for (var dir=new DirectoryInfo(home);dir!=null;dir=dir.Parent) chain.Push(dir);
            foreach(var dir in chain) Pin(dir.FullName);
        }
        catch { Dispose(); throw; }
    }
    internal void Pin(string directory)
    {
        var handle=CreateFileW(directory,0x80,3,0,3,0x02200000,0); directories.Add(handle);
        if(handle.IsInvalid || !GetFileInformationByHandle(handle,out var info) || (info.Attributes & 0x410)!=0x10) throw new IOException("Unsafe profile directory.");
    }
    private static void Fail() => throw new IOException($"Profile transaction unavailable or conflicted (Win32 {Marshal.GetLastWin32Error()}).");
    private FileStream? Open(string path, bool write, bool create=false)
    {
        var file=CreateFileTransactedW(path,write?0xC0000000u:0x80000000u,write?0u:1u,0,create?1u:3u,0x00200080,0,transaction,0,0);
        if(file.IsInvalid){var code=Marshal.GetLastWin32Error(); file.Dispose(); if(!write && code is 2 or 3)return null; throw new IOException($"Cannot access transaction member (Win32 {code}).");}
        if(!GetFileInformationByHandle(file,out var info) || (info.Attributes & 0x450)!=0 || info.Links!=1){file.Dispose(); throw new IOException("Unsafe profile file.");}
        return new FileStream(file,write?FileAccess.ReadWrite:FileAccess.Read);
    }
    internal byte[]? Read(string path)
    {
        using var stream=Open(path,false); if(stream==null)return null;
        if(stream.Length>4_000_000) throw new InvalidDataException("Oversize transaction member.");
        var bytes=new byte[(int)stream.Length]; stream.ReadExactly(bytes); return bytes;
    }
    internal string? Identity(string path)
    {
        using var stream=Open(path,false);if(stream==null)return null;
        if(!GetFileInformationByHandle(stream.SafeFileHandle,out var info))Fail();
        return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}{info.CreatedHigh:X8}{info.CreatedLow:X8}";
    }
    internal void Change(string path, byte[]? expected, byte[]? next)
    {
        using(var stream=Open(path,true,expected==null)!)
        {
            if(expected!=null){if(stream.Length!=expected.Length)throw new IOException("Concurrent change."); var current=new byte[expected.Length]; stream.ReadExactly(current); if(!current.AsSpan().SequenceEqual(expected))throw new IOException("Concurrent change.");}
            if(next!=null){stream.Position=0; stream.Write(next); stream.SetLength(next.Length); stream.Flush(true);}
        }
        if(next==null && !DeleteFileTransactedW(path,transaction))Fail();
    }
    internal void MakeDirectory(string path){if(!CreateDirectoryTransactedW(null,path,0,transaction))Fail();}
    internal void DropDirectory(string path){if(!RemoveDirectoryTransactedW(path,transaction) && Marshal.GetLastWin32Error()!=145)Fail();}
    internal void Commit(){if(!CommitTransaction(transaction))Fail();}
    public void Dispose(){transaction.Dispose();foreach(var dir in directories)dir.Dispose();}
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo {public uint Attributes,CreatedLow,CreatedHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("kernel32",SetLastError=true)] private static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInfo info);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("KtmW32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateTransaction(nint security,nint guid,uint options,uint isolation,uint flags,uint timeout,string? description);
    [DllImport("KtmW32",SetLastError=true)] private static extern bool CommitTransaction(SafeFileHandle transaction);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileTransactedW(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template,SafeFileHandle transaction,nint miniVersion,nint parameter);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool DeleteFileTransactedW(string path,SafeFileHandle transaction);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool CreateDirectoryTransactedW(string? template,string path,nint security,SafeFileHandle transaction);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern bool RemoveDirectoryTransactedW(string path,SafeFileHandle transaction);
}