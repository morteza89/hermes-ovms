using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HermesOvms.Configuration;

public sealed record ModelPin(string Repository,string Revision,string Alias);
public sealed record HermesPackagePin(string PackageFullName,string CliVersion,string CliSha256);
public sealed record IntegrationProfile(int Version,string PackageFamily,string PackageFullName,string CliVersion,string CliSha256,string Provider,string BaseUrl,string OvmsVersion,string Device,Dictionary<string,string> Platforms,int MinimumAvailableGiB,int MinimumCommitGiB,ModelPin Llm,ModelPin Whisper,Dictionary<string,string> PluginFiles)
{
    internal static readonly string[] Members=["__init__.py","audio.py","manager.py","provider.py","plugin.yaml"];
    public HermesPackagePin[] AdditionalHermesPackages { get; init; } = [];
    public IntegrationProfile ForDeveloperDemo() => this with { AdditionalHermesPackages = [..AdditionalHermesPackages, new("NousResearch.HermesBundled_2026.8192.2543.0_x64__e60prshbsznhj", "1.0.0", "90630CBFFB2D20F428E459CBDE745EFFBC2AFC067141E896C5935D3535CA805E")] };
    public static IntegrationProfile Load(string path)=>JsonSerializer.Deserialize<IntegrationProfile>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Invalid profile.");
    internal void Validate()
    {
        if(Version!=1 || !Regex.IsMatch(Provider,@"\A[a-z][a-z0-9-]{0,62}\z") || !Uri.TryCreate(BaseUrl,UriKind.Absolute,out var uri) || BaseUrl!=$"http://127.0.0.1:{uri.Port}/v1" || !Members.ToHashSet().SetEquals(PluginFiles.Keys) || PluginFiles.Values.Any(hash=>!Regex.IsMatch(hash,@"\A[A-F0-9]{64}\z")) || new[]{Llm,Whisper}.Any(model=>!Regex.IsMatch(model.Alias,@"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]{0,127}\z") || !Regex.IsMatch(model.Revision,@"\A[0-9a-f]{40}\z")))throw new InvalidDataException("Unsupported integration profile.");
    }
}

public sealed class HermesPackageUnavailableException(string message):InvalidOperationException(message);

public sealed record HermesInstallation(string Cli,string Home)
{
    public HermesPackagePin? MatchedPackage { get; private init; }
    public static HermesInstallation Detect(IntegrationProfile profile,string? explicitHome=null)
    {
        profile.Validate();
        HermesPackagePin[] approved=[new(profile.PackageFullName,profile.CliVersion,profile.CliSha256),..profile.AdditionalHermesPackages];
        foreach(var pin in approved)
        {
            if(!pin.PackageFullName.StartsWith(profile.PackageFamily.Split('_')[0]+"_",StringComparison.Ordinal) || !pin.PackageFullName.EndsWith("_"+profile.PackageFamily.Split('_')[^1],StringComparison.Ordinal))throw new InvalidDataException("Invalid Hermes package family in profile.");
            uint length=0;
            var result=GetPackagePathByFullName(pin.PackageFullName,ref length,null);
            if(result==15700 || result==1168)continue;
            if(result!=122 || length is 0 or >32768)throw new IOException($"Hermes package lookup failed ({result}).");
            var path=new StringBuilder((int)length); if(GetPackagePathByFullName(pin.PackageFullName,ref length,path)!=0)throw new IOException("Package lookup failed.");
            return CheckCli(path.ToString(),pin,explicitHome);
        }
        throw new HermesPackageUnavailableException("No supported Hermes package registered for this user. Expected: "+string.Join(", ",approved.Select(pin=>pin.PackageFullName))+". A Hermes update may require a newer preview release.");
    }

    private static HermesInstallation CheckCli(string path,HermesPackagePin pin,string? explicitHome)
    {
        var cli=Path.Combine(path,@"app\resources\agent-payload\bin\hermes.exe");
        using(var file=File.OpenRead(cli))if(Convert.ToHexString(SHA256.HashData(file))!=pin.CliSha256)throw new InvalidDataException("Unqualified launcher.");
        string Run(params string[] args)
        {
            var start=new ProcessStartInfo(cli){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
            start.Environment["HERMES_DISABLE_LAZY_INSTALLS"]="1";
            if(explicitHome!=null)start.Environment["HERMES_HOME"]=Path.GetFullPath(explicitHome);
            foreach(var arg in args)start.ArgumentList.Add(arg);
            using var proc=Process.Start(start) ?? throw new IOException("CLI unavailable."); proc.StandardInput.Close();
            var output=proc.StandardOutput.ReadToEndAsync(); var errors=proc.StandardError.ReadToEndAsync();
            if(!proc.WaitForExit(30000)){proc.Kill(true);throw new TimeoutException("Hermes query timed out.");}
            if(proc.ExitCode!=0 || !string.IsNullOrWhiteSpace(errors.Result))throw new IOException("Hermes query failed or emitted diagnostics; review locally.");
            return output.Result.Trim();
        }
        if(!Run("--version").Split('\n')[0].Split(' ').Contains("v"+pin.CliVersion))throw new InvalidDataException("Hermes version mismatch.");
        var config=Run("config","path"); if(!Path.IsPathFullyQualified(config) || !Path.GetFileName(config).Equals("config.yaml",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unexpected Hermes config path.");
        var home=Path.GetDirectoryName(Path.GetFullPath(config))!;
        if(explicitHome!=null && !home.Equals(Path.GetFullPath(explicitHome),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Incorrect selected profile.");
        return new(cli,home){MatchedPackage=pin};
    }
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int GetPackagePathByFullName(string name,ref uint length,StringBuilder? path);
}