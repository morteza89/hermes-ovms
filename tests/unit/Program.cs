using HermesOvms.Installer;
using System.Runtime.InteropServices;

internal static partial class Tests
{
    private static int passed, failed;
    private static void Check(string name, Action test)
    {
        try { test(); passed++; Console.WriteLine($"PASS {name}"); }
        catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error.GetType().Name}"); }
    }
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException(); }
    private sealed record Fixture(Machine Machine) : IMachineInventory { public Machine Read() => Machine; }
    private static int Main(string[] args)
    {
        if (args is ["--trust-probe", var probeRoot, var mode, var value]) return TrustProbe(probeRoot, mode, value);
        if (args is ["--transaction-probe", var root, var point, var phase] && OperatingSystem.IsWindows())
            return TransactionProbe(root, point, phase);
        if (args is ["--inventory-smoke"] && OperatingSystem.IsWindows())
        {
            var snapshot = new WindowsInventory().Read();
            Console.WriteLine($"Windows client={snapshot.WindowsClient}; build={snapshot.Version.Build}; arch={snapshot.Architecture}; video controllers={snapshot.Adapters.Count}");
            Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    await Task.Delay(10);
                    var repeated = new WindowsInventory().Read();
                    Require(repeated.WindowsClient == snapshot.WindowsClient && repeated.Version == snapshot.Version &&
                        repeated.Architecture == snapshot.Architecture &&
                        repeated.Adapters.OrderBy(adapter => adapter.HardwareId).SequenceEqual(snapshot.Adapters.OrderBy(adapter => adapter.HardwareId)));
                }
            }).GetAwaiter().GetResult();
            Console.WriteLine("PASS repeated inventory after asynchronous continuations");
            return 0;
        }
        if (args.Length != 0) return 2;
        var gpu = new Adapter(@"PCI\VEN_8086&DEV_FFFF", "1.2.3.4");
        var machine = new Machine(true, new Version(10, 0, 22621), Architecture.X64, [gpu]);
        PrerequisiteResult Inspect(Machine input, params Adapter[] policy) => new Prerequisites(new Fixture(input), policy).Inspect();
        Check("Windows x64 at floor with fixture policy", () => Require(Inspect(machine, gpu) == PrerequisiteResult.MatchesConfiguredPolicy));
        Check("old Windows and non-client rejected", () => Require(Inspect(machine with { Version = new(10, 0, 22620) }) == PrerequisiteResult.UnsupportedWindows && Inspect(machine with { WindowsClient = false }) == PrerequisiteResult.UnsupportedWindows));
        Check("ARM64 rejected", () => Require(Inspect(machine with { Architecture = Architecture.Arm64 }) == PrerequisiteResult.UnsupportedArchitecture));
        Check("missing Intel GPU", () => Require(Inspect(machine with { Adapters = [new Adapter(@"PCI\VEN_FFFF&DEV_0000", "1.0")] }) == PrerequisiteResult.MissingIntelGpu));
        Check("detected Intel GPU is not automatically qualified", () => Require(Inspect(machine) == PrerequisiteResult.IntelGpuNotQualified && Inspect(machine, gpu with { DriverVersion = "2.0" }) == PrerequisiteResult.IntelGpuNotQualified));
        Check("video inventory preserves full PCI policy identity", () =>
        {
            var parsed = WindowsInventory.ParseVideoController(@"PCI\VEN_8086&DEV_B080&SUBSYS_891E1043&REV_04\instance", "32.0.101.8860");
            Require(parsed == new Adapter(@"PCI\VEN_8086&DEV_B080&SUBSYS_891E1043&REV_04", "32.0.101.8860"));
            Require(WindowsInventory.ParseVideoController(null, null) == null && WindowsInventory.ParseVideoController("PCI", null) == null);
            var virtualDisplay = WindowsInventory.ParseVideoController(@"ROOT\DISPLAY\0000", null)!;
            Require(virtualDisplay == new Adapter(@"ROOT\DISPLAY", "") && Inspect(machine with { Adapters = [virtualDisplay] }) == PrerequisiteResult.MissingIntelGpu);
            Require(Inspect(machine with { Adapters = [parsed! with { DriverVersion = "" }] }, parsed!) == PrerequisiteResult.IntelGpuNotQualified);
        });
        ManifestTests();
        TrustCases();
        ArtifactTests();
        Check("external policy selects only its configured driver pair", () =>
        {
            using var input = new MemoryStream("""[{"HardwareId":"PCI\\VEN_8086&DEV_FFFF","DriverVersion":"1.2.3.4"}]"""u8.ToArray());
            var policy = GpuPolicy.Load(input);
            Require(new Prerequisites(new Fixture(machine), policy).Inspect() == PrerequisiteResult.MatchesConfiguredPolicy);
            Require(new Prerequisites(new Fixture(machine with { Adapters = [gpu with { DriverVersion = "0.1" }] }), policy).Inspect() == PrerequisiteResult.IntelGpuNotQualified);
        });
        Check("diagnostics exclude credentials, paths and transcript", () =>
        {
            using var output = new StringWriter();
            var failure = new InvalidDataException(@"Bearer seeded-key; C:\Users\private; transcript=private speech", new Exception("secret-inner"));
            ((IDiagnostics)new JsonDiagnostics(output)).Write(DiagnosticEvent.ManifestRead, failure);
            Require(output.ToString().TrimEnd() == "{\"eventId\":\"ManifestRead\",\"success\":false,\"category\":\"invalid_data\"}");
        });
        Check("deferred installer, Hermes and OVMS interfaces use only in-memory fakes", () => ExerciseFakes(new ArtifactFixture(), new ArtifactFixture(), new StateFixture(), new HermesFixture(), new RuntimeFixture()).GetAwaiter().GetResult());
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }
}