using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class Fixture4B3
{
    const string Drive = @"C:\", Parent = @"C:\Program Files", Root = Parent + @"\HermesOvms-4B3-Test";
    const string Domain = "S-1-5-21-2448627465-857488020-3484701403-", Runtime = Domain + "1002";
    const string Exe = Root + @"\whoami.exe", Dll = Root + @"\fixture-payload.dll", Config = Root + @"\serving.json", Slot = Root + @"\slot";
    const string Bin = @"C:\Windows\System32\", ImageHash = "23240EF9F8B0A9A324110B1C2331DE31DC1B0E08F5359CB707E51A939AF56CD3", LibraryHash = "CEA99F212AF557A9613150C5509631403ED0F05F5D9A06AC42039BD59B40E39A";
    const string First = "696DEA90BD313F0D4B4B319058968FF5D0A07DFA6A76C78B2C52523A4C02207C", Second = "C17F733C2FD17C7D1EBFF73EC885533C46E6398F15E163615668F6196C862FA4";
    const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000, Inspect = 0x20080, Flags = 0x02200000;
    static readonly string[] Names = { Root, Slot, Exe, Dll, Config };
    static readonly Dictionary<string,string> Receipts = new Dictionary<string,string>();
    static string generation = First;
    static bool started, updated;

    [StructLayout(LayoutKind.Sequential)] struct Info { public uint attr, ctLo, ctHi, atLo, atHi, wtLo, wtHi, serial, sizeHi, sizeLo, links, idHi, idLo; }
    [StructLayout(LayoutKind.Sequential)] struct SA { public int size; public IntPtr sd; public int inherit; }
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CreateDirectoryW(string path,ref SA security);
    [DllImport("kernel32", SetLastError=true)] static extern bool GetFileInformationByHandle(SafeFileHandle h,out Info info);
    [DllImport("kernel32", SetLastError=true)] static extern bool SetFileInformationByHandle(SafeFileHandle h,int kind,ref byte disposition,uint size);
    [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool GetVolumeNameForVolumeMountPointW(string root,StringBuilder name,int length);
    [DllImport("kernel32", SetLastError=true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h,int kind,IntPtr data,uint size);
    [DllImport("advapi32")] static extern uint GetSecurityInfo(SafeFileHandle h,int kind,uint parts,IntPtr owner,IntPtr group,IntPtr dacl,IntPtr sacl,out IntPtr sd);
    [DllImport("advapi32")] static extern uint GetSecurityDescriptorLength(IntPtr sd);
    [DllImport("kernel32")] static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("advapi32", SetLastError=true)] static extern bool GetTokenInformation(IntPtr token,int kind,out int value,int size,out int returned);

    static void Check(bool ok,string message) { if (!ok) throw new InvalidOperationException(message); }
    static void Native(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    static string Hash(byte[] bytes) { using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""); }
    static byte[] Content(int number) { return Encoding.ASCII.GetBytes("{\"fixture\":true,\"generation\":" + (number==1 ? "1" : "2") + "}"); }
    static bool Dir(string path) { return path==Root || path==Slot; }
    static string Sddl(bool dir) { string flags=dir ? "OICI" : ""; return "O:BAG:BAD:P(A;"+flags+";FA;;;SY)(A;"+flags+";FA;;;BA)(A;"+flags+";0x1200a9;;;"+Runtime+")"; }
    const AccessControlSections Parts = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
    static string Security(string path,bool dir) { return (dir ? (FileSystemSecurity)Directory.GetAccessControl(path) : File.GetAccessControl(path)).GetSecurityDescriptorSddlForm(Parts); }
    static SafeFileHandle Open(string path,uint access,uint share,uint mode) { var h=CreateFileW(path,access,share,IntPtr.Zero,mode,Flags,IntPtr.Zero); Native(!h.IsInvalid); return h; }
    static string Identity(SafeFileHandle h,bool directory) {
        Info info; Native(GetFileInformationByHandle(h,out info));
        Check(info.serial==0x3A3003EB && (info.attr & 0x410)==(directory ? 16 : 0) && (directory || info.links==1),"Wrong volume/type, reparse point or linked file");
        return info.idHi.ToString("X8")+info.idLo.ToString("X8")+":"+info.ctHi.ToString("X8")+info.ctLo.ToString("X8");
    }
    static void Anchors(Action body) {
        Check(Environment.Is64BitProcess,"Use x64 Windows PowerShell");
        var volume=new StringBuilder(80); Native(GetVolumeNameForVolumeMountPointW(Drive,volume,80)); var drive=new DriveInfo(Drive);
        Check(volume.ToString().Equals(@"\\?\Volume{4dc3b715-3356-426e-ac0c-3fe94ae1db3c}\",StringComparison.OrdinalIgnoreCase) && drive.DriveType==DriveType.Fixed && drive.DriveFormat=="NTFS","Volume mismatch");
        using(var root=Open(Drive,Inspect,3,3)) using(var parent=Open(Parent,Inspect,3,3)) {
            Check(Identity(root,true).StartsWith("0005000000000005:") && Identity(parent,true).StartsWith("000300000000121B:"),"Ancestor ID mismatch");
            Check(Hash(Encoding.UTF8.GetBytes(Security(Drive,true)))=="4E31904D04E9B6D57BC631A067E17C5EE2A1F1404C38394441C1C2984A7736B7" && Hash(Encoding.UTF8.GetBytes(Security(Parent,true)))=="76DF4D7BFFD291B13D653FDDA9EC51E51B101B1E2964D023F2F2CE023557724B","Ancestor security changed");
            foreach(var pair in new[]{new[]{@"MORTEZA\m67he",Domain+"1001"},new[]{@"MORTEZA\m67helocal",Runtime}}) Check(new NTAccount(pair[0]).Translate(typeof(SecurityIdentifier)).Value==pair[1],"Account mismatch");
            body();
        }
    }
    static void Absent() { Check(!Directory.GetFileSystemEntries(Parent).Contains(Root,StringComparer.OrdinalIgnoreCase),"Fixture name already present"); }
    static byte[] Source(string name,string expected) { var bytes=File.ReadAllBytes(Bin+name); Check(Hash(bytes)==expected,"Source hash: "+name); return bytes; }
    public static void Preflight() { Anchors(delegate { Absent(); Source("whoami.exe",ImageHash); Source("version.dll",LibraryHash); using(var sample=Open(Bin+"whoami.exe",Read,7,3)) { Check(HandleHash(sample)==ImageHash && new RawSecurityDescriptor(HandleSecurity(sample)).Owner.Value=="S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464","Handle read control"); Streams(sample,false); } Check(Hash(Content(1))==First && Hash(Content(2))==Second,"Configuration bytes"); Console.WriteLine("PASS read-only preflight"); }); }
    static string Run(string image,string args) { using(var process=new Process()) { process.StartInfo=new ProcessStartInfo(image,args){UseShellExecute=false, RedirectStandardOutput=true, WorkingDirectory=Bin}; process.Start(); string text=process.StandardOutput.ReadToEnd(); process.WaitForExit(); Check(process.ExitCode==0,"Nonzero exit: "+image); return text; } }
    static void Token(bool installer) {
        using(var id=WindowsIdentity.GetCurrent()) {
            int elevated,returned; Native(GetTokenInformation(id.Token,20,out elevated,4,out returned)); Check(returned==4 && elevated==(installer ? 1 : 0),"TokenElevation mismatch");
            string groups=Run(Bin+"whoami.exe","/groups /fo csv /nh");
            Check(id.User.Value==(installer ? Domain+"1001" : Runtime) && new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)==installer && groups.Contains(installer ? "S-1-16-12288" : "S-1-16-8192") && (installer || !groups.Contains("S-1-5-32-544")),"Wrong execution token");
            Console.WriteLine("UTC {0:o} PID {1} created {2:o}\n{3}",DateTime.UtcNow,Process.GetCurrentProcess().Id,Process.GetCurrentProcess().StartTime.ToUniversalTime(),Run(Bin+"whoami.exe","/all"));
        }
    }
    static void Streams(SafeFileHandle handle,bool directory) {
        IntPtr data=Marshal.AllocHGlobal(4096); try {
            if(!GetFileInformationByHandleEx(handle,7,data,4096)) { int err=Marshal.GetLastWin32Error(); if(directory && err==38) return; throw new Win32Exception(err); }
            int length=Marshal.ReadInt32(data,4); Check(Marshal.ReadInt32(data)==0 && length==14 && Marshal.PtrToStringUni(IntPtr.Add(data,24),7)=="::$DATA","Unexpected stream inventory");
        } finally { Marshal.FreeHGlobal(data); }
    }
    static string HandleSecurity(SafeFileHandle handle) { IntPtr sd; uint err=GetSecurityInfo(handle,1,7,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,out sd); if(err!=0) throw new Win32Exception((int)err); try { byte[] raw=new byte[GetSecurityDescriptorLength(sd)]; Marshal.Copy(sd,raw,0,raw.Length); return new RawSecurityDescriptor(raw,0).GetSddlForm(Parts); } finally { LocalFree(sd); } }
    static string HandleHash(SafeFileHandle handle) { using(var alias=new SafeFileHandle(handle.DangerousGetHandle(),false)) using(var file=new FileStream(alias,FileAccess.Read)) using(var sha=SHA256.Create()) { file.Position=0; return BitConverter.ToString(sha.ComputeHash(file)).Replace("-",""); } }
    static string Expected(string path) { return path==Exe ? ImageHash : path==Dll ? LibraryHash : generation; }
    static void Verify(string path,SafeFileHandle handle,bool owner) {
        string id=Identity(handle,Dir(path)); if(owner) Check(Receipts[path]==id,"Receipt mismatch: "+path);
        string sd=HandleSecurity(handle); Check(sd==new RawSecurityDescriptor(Sddl(Dir(path))).GetSddlForm(Parts),"Descriptor mismatch: "+path+" "+sd);
        Streams(handle,Dir(path)); if(!Dir(path)) Check(HandleHash(handle)==Expected(path),"Digest mismatch: "+path);
        Console.WriteLine("{0} {1} {2}",path,id,sd);
    }
    static void Inventory() { Check(new HashSet<string>(Directory.GetFileSystemEntries(Root),StringComparer.Ordinal).SetEquals(Names.Skip(1)) && Directory.GetFileSystemEntries(Slot).Length==0,"Unexpected or missing entry"); }
    static void Make(string path,byte[] bytes) {
        var descriptor=new RawSecurityDescriptor(Sddl(Dir(path))); var raw=new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(raw,0); var pin=GCHandle.Alloc(raw,GCHandleType.Pinned); IntPtr ptr=IntPtr.Zero;
        try { var sa=new SA{size=Marshal.SizeOf(typeof(SA)),sd=pin.AddrOfPinnedObject()}; SafeFileHandle handle;
            if(Dir(path)) { Native(CreateDirectoryW(path,ref sa)); handle=Open(path,Inspect,1,3); }
            else { ptr=Marshal.AllocHGlobal(sa.size); Marshal.StructureToPtr(sa,ptr,false); handle=CreateFileW(path,Read|Write,1,ptr,1,Flags,IntPtr.Zero); Native(!handle.IsInvalid); }
            using(handle) { Receipts.Add(path,Identity(handle,Dir(path))); Console.WriteLine("CREATED {0} {1}",path,Receipts[path]); if(bytes!=null) WriteBytes(handle,bytes); }
            using(var h=Open(path,Read,1,3)) Verify(path,h,true);
        } finally { if(ptr!=IntPtr.Zero) Marshal.FreeHGlobal(ptr); pin.Free(); }
    }
    static void WriteBytes(SafeFileHandle handle,byte[] bytes) { using(var alias=new SafeFileHandle(handle.DangerousGetHandle(),false)) using(var file=new FileStream(alias,FileAccess.Write)) { file.Position=0; file.Write(bytes,0,bytes.Length); file.Flush(true); } }
    public static void Create() { Token(true); Check(!started,"One attempt per installer console"); Preflight(); Anchors(delegate { Absent(); var image=Source("whoami.exe",ImageHash); var library=Source("version.dll",LibraryHash); started=true; Make(Root,null); Make(Slot,null); Make(Exe,image); Make(Dll,library); Make(Config,Content(1)); Inventory(); }); }
    static void Deny(string path,uint access,uint mode) { using(var h=CreateFileW(path,access,7,IntPtr.Zero,mode,Flags,IntPtr.Zero)) { int err=Marshal.GetLastWin32Error(); Console.WriteLine("{0} access=0x{1:X} disposition={2} win32={3}",path,access,mode,h.IsInvalid ? err : 0); Check(h.IsInvalid && err==5,"Expected ERROR_ACCESS_DENIED (5); stop"); } }
    public static void RuntimeChecks() { Token(false); Anchors(delegate {
        Inventory(); foreach(string path in Names) using(var h=Open(path,Read,7,3)) Verify(path,h,false);
        string output=Run(Exe,"/user /fo csv /nh"); Check(output.Contains(Runtime),"Fixture execution did not report runtime SID"); Console.WriteLine(output);
        Deny(Root+@"\insertion-test.dll",Write,1);
        foreach(string path in new[]{Exe,Dll,Config}) { Deny(path,2,3); Deny(path,4,3); Deny(path,Delete,3); }
        foreach(string path in new[]{Root,Slot}) foreach(uint access in new uint[]{2,4,0x40,Delete,0x100,0x40000,0x80000}) Deny(path,access,3);
        Deny(Config,0x40000,3); Deny(Config,0x80000,3); Inventory(); Console.WriteLine("PASS runtime checks");
    }); }
    public static void UpdateAndRollback() { Token(true); Check(started && !updated,"Unexpected phase"); Anchors(delegate { Inventory(); foreach(var path in Names) using(var h=Open(path,Read,1,3)) Verify(path,h,true);
        using(var handle=Open(Config,Read|Write,1,3)) { Check(Identity(handle,false)==Receipts[Config],"Update target mismatch"); foreach(int number in new[]{2,1}) { WriteBytes(handle,Content(number)); generation=number==1 ? First : Second; using(var alias=new SafeFileHandle(handle.DangerousGetHandle(),false)) using(var file=new FileStream(alias,FileAccess.Read)) { file.Position=0; using(var buffer=new MemoryStream()) { file.CopyTo(buffer); Check(Hash(buffer.ToArray())==generation,"Update digest"); } } Console.WriteLine("Verified generation {0} {1}",number,generation); } } updated=true;
    }); }
    public static void Cleanup() { Token(true); Check(started && Receipts.Count==Names.Length,"No complete in-memory receipt set; manual review required"); Anchors(delegate {
        var held=new Dictionary<string,SafeFileHandle>(); try {
            foreach(string path in Names) { var h=Open(path,Read|Delete,1,3); held.Add(path,h); Check(Identity(h,Dir(path))==Receipts[path],"Cleanup receipt mismatch"); }
            Inventory(); foreach(string path in Names) Verify(path,held[path],true);
            foreach(string path in Names.Reverse()) { byte remove=1; Native(SetFileInformationByHandle(held[path],4,ref remove,1)); held[path].Dispose(); Console.WriteLine("Removed receipted object: "+path); }
        } finally { foreach(var handle in held.Values) handle.Dispose(); } Absent();
    }); Preflight(); }
}