using System.Runtime.InteropServices;

namespace HermesOvms.Installer;

public record Adapter(string HardwareId, string DriverVersion);
public static class GpuPolicy
{
    public static IReadOnlyCollection<Adapter> Load(Stream input)
    {
        var pairs = System.Text.Json.JsonSerializer.Deserialize<Adapter[]>(input);
        if (pairs == null || pairs.Any(pair => pair == null || string.IsNullOrWhiteSpace(pair.HardwareId) || !Version.TryParse(pair.DriverVersion, out _)))
            throw new InvalidDataException("Expected GPU hardware IDs and exact driver versions.");
        return Array.AsReadOnly(pairs);
    }
}
public record Machine(bool WindowsClient, Version Version, Architecture Architecture, IReadOnlyList<Adapter> Adapters);
public interface IMachineInventory { Machine Read(); }
public interface IPrerequisiteDetector { PrerequisiteResult Inspect(); }
public enum PrerequisiteResult { UnsupportedWindows, UnsupportedArchitecture, MissingIntelGpu, IntelGpuNotQualified, MatchesConfiguredPolicy, IntelGpuUnqualifiedPreview }

public static class ProvisioningAdmission
{
    public static bool Admitted(PrerequisiteResult result) =>
        result is PrerequisiteResult.MatchesConfiguredPolicy or PrerequisiteResult.IntelGpuUnqualifiedPreview;

    public static PrerequisiteResult Inspect(ProvisioningProfile profile, IMachineInventory inventory, byte[] policy)
    {
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(policy)).Equals(profile.GpuPolicySha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Compatibility policy digest mismatch.");
        if(profile.Version==1)
        {
            return new Prerequisites(inventory,GpuPolicy.Load(new MemoryStream(policy))).Inspect(
                string.Equals(Environment.GetEnvironmentVariable("HERMES_OVMS_DEMO"),"1",StringComparison.Ordinal));
        }
        var requirements=System.Text.Json.JsonSerializer.Deserialize<CapabilityRequirements>(policy,ReleaseAuthority.Json);
        if(profile.Version!=2 || requirements!=new CapabilityRequirements(2,profile.RuntimeVersion,"windows-x64","GPU","explicit-stable-identity","per-model-execution"))
            throw new InvalidDataException("Unsupported capability requirements.");
        return Prerequisites.Host(inventory.Read());
    }
    public sealed record CapabilityRequirements(int Version,string RuntimeVersion,string ProvisioningHost,string ServingBackend,string Selection,string Qualification);
}

public sealed class Prerequisites(IMachineInventory inventory, IReadOnlyCollection<Adapter> approvedPairs) : IPrerequisiteDetector
{
    internal static PrerequisiteResult Host(Machine machine)
    {
        if (!machine.WindowsClient || machine.Version < new Version(10, 0, 22621)) return PrerequisiteResult.UnsupportedWindows;
        if (machine.Architecture != Architecture.X64) return PrerequisiteResult.UnsupportedArchitecture;
        return PrerequisiteResult.MatchesConfiguredPolicy;
    }
    public PrerequisiteResult Inspect() => Inspect(false);

    internal PrerequisiteResult Inspect(bool allowUnqualified)
    {
        var machine = inventory.Read();
        var host=Host(machine); if(host!=PrerequisiteResult.MatchesConfiguredPolicy)return host;
        var intel = machine.Adapters.Where(adapter => adapter.HardwareId.StartsWith(@"PCI\VEN_8086&DEV_", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (intel.Length == 0) return PrerequisiteResult.MissingIntelGpu;
        var qualified = intel.Any(adapter => approvedPairs.Any(pair =>
            string.Equals(pair.HardwareId, adapter.HardwareId, StringComparison.OrdinalIgnoreCase) &&
            Version.TryParse(pair.DriverVersion, out var approved) && Version.TryParse(adapter.DriverVersion, out var actual) && approved == actual));
        if (qualified) return PrerequisiteResult.MatchesConfiguredPolicy;
        // Inventory is a minimum presence check, not proof of OpenVINO support or a driver qualification.
        return allowUnqualified && intel.Any(adapter =>
            System.Text.RegularExpressions.Regex.IsMatch(adapter.HardwareId, @"^PCI\\VEN_8086&DEV_[0-9A-F]{4}(?:&|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            Version.TryParse(adapter.DriverVersion, out var driver) && driver > new Version(0,0,0,0))
            ? PrerequisiteResult.IntelGpuUnqualifiedPreview : PrerequisiteResult.IntelGpuNotQualified;
    }
}