using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HermesOvms.Configuration;
using HermesOvms.Installer;

namespace HermesOvms.Setup;

// Re-checks the bundled developer lock independently of Preview; Preview still enforces the same pins on every command.
internal sealed class DeveloperLockVerifier(TimeProvider? clock = null) : IPinnedLockVerifier
{
    // Same values as Inputs.Bootstrap/Signer in src/Preview/Program.cs; a test keeps them in step.
    internal const string ReleaseSha256 = "1915A85F2529671E098065D4F14FE408CEC528AD113B3704076B55C29D6874C2";
    internal const string SignerSpkiSha256 = "745F9DF0175004FECF8219CBA28C1702DE113A69D266D6EE63304883FF3025BC";
    private const int MaximumAssetBytes = 65536;
    private readonly TimeProvider clock = clock ?? TimeProvider.System;

    public LockVerification Verify(string bundleDirectory)
    {
        var evidence = new List<string>();
        try
        {
            var release = Read(bundleDirectory, "experiments/4B/release.json", ReleaseSha256);
            evidence.Add("release.json matches pinned SHA-256 " + ReleaseSha256[..12] + "...");
            var signature = Convert.FromBase64String(Encoding.ASCII.GetString(Read(bundleDirectory, "experiments/4B/release.cms.b64")));
            var document = JsonSerializer.Deserialize<ReleaseDocument>(release) ?? throw new InvalidDataException("Release document is empty.");
            var profile = document.Provisioning ?? throw new InvalidDataException("Release has no provisioning profile.");

            // A root that does not exist keeps this a read-only signature, signer, freshness and bootstrap-digest check.
            var absentRoot = Path.Combine(Path.GetTempPath(), "hermes-ovms-setup-lock-" + Guid.NewGuid().ToString("N"));
            new ReleaseAuthority(absentRoot, "hermes-ovms", "development", ReleaseSha256, [new SigningWindow(SignerSpkiSha256, 1, 1)],
                document.Targets.ToDictionary(target => target.Id, target => target.Policy), clock).Preflight(release, signature);
            evidence.Add($"CMS signature verified against pinned signer {SignerSpkiSha256[..12]}...; sequence {document.Sequence}, expires {document.Expires:yyyy-MM-dd}, {document.Targets.Length} signed targets.");

            var gpu = profile.Version == 1 ? "experiments/4B/gpu-development.json" : "config/capability-v2.json";
            Read(bundleDirectory, gpu, profile.GpuPolicySha256);
            var integrationBytes = Read(bundleDirectory, "config/integration-v1.json", profile.IntegrationProfileSha256);
            var integration = JsonSerializer.Deserialize<IntegrationProfile>(integrationBytes) ?? throw new InvalidDataException("Integration profile is empty.");
            Read(bundleDirectory, "config/graphs/llm.pbtxt", profile.Llm.GraphSha256);
            Read(bundleDirectory, "config/graphs/whisper.pbtxt", profile.Whisper.GraphSha256);
            foreach (var member in integration.PluginFiles)
            {
                if (Path.GetFileName(member.Key) != member.Key) throw new InvalidDataException("Plugin member name is not a plain file name.");
                Read(bundleDirectory, "plugins/intel-ovms-stt/" + member.Key, member.Value);
            }
            evidence.Add($"GPU policy, integration profile, 2 graphs and {integration.PluginFiles.Count} plugin files match the signed digests.");

            if (profile.HermesVersion != integration.CliVersion || profile.RuntimeVersion != integration.OvmsVersion ||
                profile.Llm.Alias != integration.Llm.Alias || profile.Whisper.Alias != integration.Whisper.Alias ||
                profile.Llm.Revision != integration.Llm.Revision || profile.Whisper.Revision != integration.Whisper.Revision)
                throw new InvalidDataException("Signed provisioning profile and integration profile disagree.");
            evidence.Add($"Hermes {integration.CliVersion}, OVMS {integration.OvmsVersion}, {integration.Llm.Alias}, {integration.Whisper.Alias}.");
            evidence.Add("Developer demo also accepts the locally pinned Hermes 1.0.0 launcher.");
            return new(true, "Bundled developer lock verified.", evidence, integration.ForDeveloperDemo());
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or FormatException or UnauthorizedAccessException or CryptographicException)
        {
            // Messages here carry file names and reasons only, never file content.
            return new(false, error is CryptographicException ? "Release signature was rejected." : error.Message, evidence, null);
        }
    }

    private static byte[] Read(string root, string relative, string? digest = null)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaximumAssetBytes) throw new IOException("Invalid input size: " + relative);
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (digest != null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Input pin mismatch: " + relative);
        return bytes;
    }
}
