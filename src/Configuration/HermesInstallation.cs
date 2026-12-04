using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HermesOvms.Configuration;

public sealed record ModelPin(string Repository,string Revision,string Alias);
public sealed record IntegrationProfile(int Version,string PackageFamily,string PackageFullName,string CliVersion,string CliSha256,string Provider,string BaseUrl,string OvmsVersion,string Device,Dictionary<string,string> Platforms,int MinimumAvailableGiB,int MinimumCommitGiB,ModelPin Llm,ModelPin Whisper,Dictionary<string,string> PluginFiles)
{
    internal static readonly string[] Members=["__init__.py","audio.py","manager.py","provider.py","plugin.yaml"];
    public static IntegrationProfile Load(string path)=>JsonSerializer.Deserialize<IntegrationProfile>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Invalid profile.");
    internal void Validate()
    {
        if(Version!=1 || !Regex.IsMatch(Provider,@"\A[a-z][a-z0-9-]{0,62}\z") || !Uri.TryCreate(BaseUrl,UriKind.Absolute,out var uri) || BaseUrl!=$"http://127.0.0.1:{uri.Port}/v1" || !Members.ToHashSet().SetEquals(PluginFiles.Keys) || PluginFiles.Values.Any(hash=>!Regex.IsMatch(hash,@"\A[A-F0-9]{64}\z")) || new[]{Llm,Whisper}.Any(model=>!Regex.IsMatch(model.Alias,@"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]{0,127}\z") || !Regex.IsMatch(model.Revision,@"\A[0-9a-f]{40}\z")))throw new InvalidDataException("Unsupported integration profile.");
    }
}

public sealed record HermesInstallation(string Cli,string Home)
{
    public static HermesInstallation Detect(IntegrationProfile profile,string? explicitHome=null)
    {
        profile.Validate(); uint length=0;
        var result=GetPackagePathByFullName(profile.PackageFullName,ref length,null);
        if(result!=122 || length>32768 || !profile.PackageFullName.StartsWith(profile.PackageFamily.Split('_')[0]+"_",StringComparison.Ordinal) || !profile.PackageFullName.EndsWith("_"+profile.PackageFamily.Split('_')[^1],StringComparison.Ordinal))throw new InvalidOperationException("Qualified MSIX not available for current user.");
        var path=new StringBuilder((int)length); if(GetPackagePathByFullName(profile.PackageFullName,ref length,path)!=0)throw new IOException("Package lookup failed.");
        var cli=Path.Combine(path.ToString(),@"app\resources\agent-payload\bin\hermes.exe");
        using(var file=File.OpenRead(cli))if(Convert.ToHexString(SHA256.HashData(file))!=profile.CliSha256)throw new InvalidDataException("Unqualified launcher.");
        string Run(params string[] args)
        {
            var start=new ProcessStartInfo(cli){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
            if(explicitHome!=null)start.Environment["HERMES_HOME"]=Path.GetFullPath(explicitHome);
            foreach(var arg in args)start.ArgumentList.Add(arg);
            using var proc=Process.Start(start) ?? throw new IOException("CLI unavailable."); proc.StandardInput.Close();
            var output=proc.StandardOutput.ReadToEndAsync(); var errors=proc.StandardError.ReadToEndAsync();
            if(!proc.WaitForExit(30000)){proc.Kill(true);throw new TimeoutException("Hermes query timed out.");}
            if(proc.ExitCode!=0 || !string.IsNullOrWhiteSpace(errors.Result))throw new IOException("Hermes query failed or emitted diagnostics; review locally.");
            return output.Result.Trim();
        }
        if(!Run("--version").Contains("Hermes Agent v"+profile.CliVersion,StringComparison.Ordinal))throw new InvalidDataException("Hermes version mismatch.");
        var config=Run("config","path"); if(!Path.IsPathFullyQualified(config) || !Path.GetFileName(config).Equals("config.yaml",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unexpected Hermes config path.");
        var home=Path.GetDirectoryName(Path.GetFullPath(config))!;
        if(explicitHome!=null && !home.Equals(Path.GetFullPath(explicitHome),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Incorrect selected profile.");
        return new(cli,home);
    }
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int GetPackagePathByFullName(string name,ref uint length,StringBuilder? path);
}