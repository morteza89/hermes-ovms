using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using HermesOvms.Installer;

internal static class RuntimeDiscovery
{
    private const string Api="openvino_c.dll";
    private static readonly string[] Libraries=[Api,"openvino.dll","tbb12.dll","openvino_intel_cpu_plugin.dll","openvino_intel_gpu_plugin.dll","openvino_intel_npu_plugin.dll","openvino_intel_npu_compiler.dll","openvino_intel_npu_compiler_loader.dll","openvino_intel_npu_vm_runtime.dll"];
    [StructLayout(LayoutKind.Sequential)] private struct Devices { public IntPtr Names; public nuint Count; }
    [StructLayout(LayoutKind.Sequential)] private struct VersionInfo { public IntPtr Build,Description; }
    [DllImport(Api)] private static extern int ov_get_openvino_version(out VersionInfo version);
    [DllImport(Api)] private static extern void ov_version_free(ref VersionInfo version);
    [DllImport(Api)] private static extern int ov_core_create(out IntPtr core);
    [DllImport(Api)] private static extern void ov_core_free(IntPtr core);
    [DllImport(Api)] private static extern int ov_core_get_available_devices(IntPtr core,out Devices devices);
    [DllImport(Api)] private static extern void ov_available_devices_free(ref Devices devices);
    [DllImport(Api)] private static extern int ov_core_get_property(IntPtr core,string device,string property,out IntPtr value);
    [DllImport(Api)] private static extern void ov_free(IntPtr value);
    [DllImport("kernel32",ExactSpelling=true)] private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern IntPtr AddDllDirectory(string path);
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern IntPtr LoadLibraryExW(string path,IntPtr file,uint flags);
    internal sealed record Gpu(string Name,string? Uuid,bool CapabilitiesReported);
    internal static byte[] GraphProposal(Inputs inputs,bool llm,Gpu gpu)
    {
        if(!Regex.IsMatch(gpu.Name,@"\AGPU(?:\.[0-9]+)*\z"))throw new InvalidDataException("Invalid OpenVINO GPU device name.");
        var template=Inputs.Read(inputs.Graph(llm),llm?inputs.Profile.Llm.GraphSha256:inputs.Profile.Whisper.GraphSha256);
        var text=System.Text.Encoding.UTF8.GetString(template);var field=llm?"device":"target_device";
        var slot=$"\n            {field}: \"GPU\"";
        if(text.Split(slot,StringSplitOptions.None).Length!=2)throw new InvalidDataException("Expected exactly one pinned GPU graph slot.");
        return System.Text.Encoding.UTF8.GetBytes(text.Replace(slot,$"\n            {field}: \"{gpu.Name}\"",StringComparison.Ordinal));
    }
    internal static Gpu Select(IReadOnlyList<Gpu> devices,string? requested)
    {
        static string? Key(string? raw)
        {
            if(raw==null)return null;
            var hex=raw.Replace("-","").Trim();return hex.Length==32 && hex.All(Uri.IsHexDigit) && hex.Any(ch=>ch!='0')?hex.ToUpperInvariant():null;
        }
        if(requested==null && devices.Count!=1)throw new IOException($"{devices.Count} GPU candidates. Specify a unique reported DEVICE_UUID; no automatic fallback.");
        var key=Key(requested??devices.Single().Uuid)??throw new IOException("No usable stable GPU UUID.");
        var matches=devices.Where(device=>Key(device.Uuid)==key).ToArray();
        if(matches.Length!=1)throw new IOException("GPU UUID absent or ambiguous in this runtime.");
        if(!matches[0].CapabilitiesReported)throw new IOException("Selected GPU capabilities unavailable in this runtime.");
        return matches[0];
    }

    internal static void Report(Inputs inputs,string archive,string directory,string? requested)
    {
        if(!Environment.Is64BitProcess || !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(archive))throw new IOException("Expected absolute diagnostic input paths in an x64 process.");
        directory=Path.GetFullPath(directory);
        var temp=Directory.CreateTempSubdirectory("ovms-discovery-lock-");
        var held=new Stack<FileStream>();
        try
        {
            var target=inputs.Authority(temp.FullName).Accept(inputs.Payload,inputs.Signature).Single(item=>item.Artifact.Id==inputs.Profile.RuntimeId).Artifact;
            using var file=File.OpenRead(archive);
            if(file.Length!=target.SizeBytes || !Convert.ToHexString(SHA256.HashData(file)).Equals(target.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Runtime archive does not match signed release.");
            file.Position=0;using var zip=new ZipArchive(file,ZipArchiveMode.Read);
            ProvisioningCache.InspectRootIdentity(directory);
            if(!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                foreach(var name in Libraries)
                {
                    var member=zip.GetEntry("ovms/"+name)??throw new InvalidDataException("Missing runtime library: "+name);
                    using var source=member.Open();using var output=new FileStream(Path.Combine(directory,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    source.CopyTo(output);output.Flush(true);
                }
            }
            if(!Libraries.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Directory.GetFileSystemEntries(directory).Select(path=>Path.GetFileName(path)!)))throw new InvalidDataException("Expected only the diagnostic DLL set.");
            foreach(var name in Libraries)
            {
                var path=Path.Combine(directory,name);
                if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Unexpected linked runtime member.");
                var actual=File.OpenRead(path);held.Push(actual);
                var member=zip.GetEntry("ovms/"+name)??throw new InvalidDataException("Missing runtime library: "+name);
                using var expected=member.Open();
                if(member.Length!=actual.Length || !SHA256.HashData(actual).SequenceEqual(SHA256.HashData(expected)))throw new InvalidDataException("Unexpected runtime library: "+name);
            }
            if(!SetDefaultDllDirectories(0xC00) || AddDllDirectory(directory)==IntPtr.Zero)throw new IOException("Restricted DLL search unavailable.");
            var library=LoadLibraryExW(Path.Combine(directory,Api),IntPtr.Zero,0xD00);
            if(library==IntPtr.Zero)throw new IOException("Verified OpenVINO C runtime could not load; check its Windows runtime dependencies.");
            NativeLibrary.SetDllImportResolver(typeof(RuntimeDiscovery).Assembly,(name,_,_)=>name==Api?library:IntPtr.Zero);
            Check(ov_get_openvino_version(out var version),"runtime version");
            try{Console.WriteLine("OpenVINO build: "+Marshal.PtrToStringUTF8(version.Build));}finally{ov_version_free(ref version);}
            Check(ov_core_create(out var core),"core creation");
            try
            {
                Check(ov_core_get_available_devices(core,out var list),"device discovery");
                var gpus=new List<Gpu>();
                try
                {
                    for(var index=0;index<checked((int)list.Count);index++)
                    {
                        var device=Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list.Names,index*IntPtr.Size))!;
                        string? Property(string name)
                        {
                            if(ov_core_get_property(core,device,name,out var value)!=0)return null;
                            try{return Marshal.PtrToStringUTF8(value);}finally{ov_free(value);}
                        }
                        var uuid=Property("DEVICE_UUID");var capabilities=Property("OPTIMIZATION_CAPABILITIES");
                        Console.WriteLine(JsonSerializer.Serialize(new{Device=device,Name=Property("FULL_DEVICE_NAME"),Uuid=uuid,Luid=Property("DEVICE_LUID"),Capabilities=capabilities,TotalMemory=Property("GPU_DEVICE_TOTAL_MEM_SIZE")}));
                        if(Regex.IsMatch(device,@"\AGPU(?:\.[0-9]+)*\z"))gpus.Add(new(device,uuid,!string.IsNullOrWhiteSpace(capabilities)));
                    }
                }finally{ov_available_devices_free(ref list);}
                var choice=Select(gpus,requested);
                foreach(var llm in new[]{true,false})
                {
                    var model=llm?inputs.Profile.Llm:inputs.Profile.Whisper;
                    Console.WriteLine(JsonSerializer.Serialize(new{ProposalOnly=true,RuntimeArchive=target.Sha256,model.Revision,Template=model.GraphSha256,choice.Uuid,Device=choice.Name,GraphSha256=Convert.ToHexString(SHA256.HashData(GraphProposal(inputs,llm,choice)))}));
                }
                Console.WriteLine($"Runtime candidate: {choice.Name}, UUID {choice.Uuid}. Device for inference: none. Neither model was initialized or executed.");
            }finally{ov_core_free(core);}
        }
        finally{while(held.TryPop(out var stream))stream.Dispose();temp.Delete(true);}
    }
    private static void Check(int status,string operation){if(status!=0)throw new IOException($"OpenVINO {operation} failed (status {status}).");}
}