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
public enum PrerequisiteResult { UnsupportedWindows, UnsupportedArchitecture, MissingIntelGpu, IntelGpuNotQualified, MatchesConfiguredPolicy }

public sealed class Prerequisites(IMachineInventory inventory, IReadOnlyCollection<Adapter> approvedPairs) : IPrerequisiteDetector
{
    public PrerequisiteResult Inspect()
    {
        var machine = inventory.Read();
        if (!machine.WindowsClient || machine.Version < new Version(10, 0, 22621)) return PrerequisiteResult.UnsupportedWindows;
        if (machine.Architecture != Architecture.X64) return PrerequisiteResult.UnsupportedArchitecture;
        var intel = machine.Adapters.Where(adapter => adapter.HardwareId.StartsWith(@"PCI\VEN_8086&DEV_", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (intel.Length == 0) return PrerequisiteResult.MissingIntelGpu;
        return intel.Any(adapter => approvedPairs.Any(pair =>
            string.Equals(pair.HardwareId, adapter.HardwareId, StringComparison.OrdinalIgnoreCase) &&
            Version.TryParse(pair.DriverVersion, out var approved) && Version.TryParse(adapter.DriverVersion, out var actual) && approved == actual))
            ? PrerequisiteResult.MatchesConfiguredPolicy : PrerequisiteResult.IntelGpuNotQualified;
    }
}