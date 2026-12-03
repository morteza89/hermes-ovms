using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using Windows.Management.Deployment;

internal static class Probe
{
    private const string StoreFamily = "NousResearchInc.HermesAgent_sznbd6dv1j3v4";
    private const string NousPublisher = "CN=Nous Research Inc., O=Nous Research Inc., L=Austin, S=Texas, C=US";
    private const string Descriptor = "https://hermes-assets.nousresearch.com/releases/win32/stable/stable.appinstaller";

    private static int Main(string[] args)
    {
        bool trial = args.Length == 1 && args[0] == "--approved-clean-vm-native-install";
        bool checkGuest = args.Length == 1 && args[0] == "--check-guest";
        if (args.Length != 0 && !trial && !checkGuest) return 2;
        try
        {
            if (trial || checkGuest)
            {
                bool recognized = false;
                using (var query = new ManagementObjectSearcher("SELECT Manufacturer,Model FROM Win32_ComputerSystem"))
                using (var systems = query.Get())
                foreach (ManagementObject system in systems)
                    recognized = (string)system["Manufacturer"] == "Microsoft Corporation" && (string)system["Model"] == "Virtual Machine";
                if (!recognized || !Environment.Is64BitOperatingSystem)
                {
                    Console.Error.WriteLine("Refused: not a recognized x64 Hyper-V guest. No deployment requested.");
                    return 8;
                }
                Console.WriteLine("Guest hardware recognized; snapshot, clean account and operator approval still required.");
                if (checkGuest) return 0;
            }
            var count = 0;
            var manager = new PackageManager();
            foreach (var package in manager.FindPackagesForUser(""))
            {
                var id = package.Id;
                if (id.Name.IndexOf("Hermes", StringComparison.OrdinalIgnoreCase) < 0 && id.Publisher != NousPublisher) continue;
                var kind = id.FamilyName == StoreFamily ? "store-family" :
                    id.Name == "NousResearch.HermesBundled" && id.Publisher == NousPublisher ? "descriptor-identity" : "unqualified-candidate";
                Console.WriteLine("{0}: {1}; publisher={2}; signature={3}; architecture={4}",
                    kind, id.FullName, id.Publisher, package.SignatureKind, id.Architecture);
                if (kind != "unqualified-candidate")
                {
                    var source = package.GetAppInstallerInfo();
                    Console.WriteLine("Registered App Installer URI: {0}", source == null ? "not reported" : source.Uri.ToString());
                }
                count++;
            }
            Console.WriteLine("Current-user Hermes/Nous package candidates: {0}", count);
            var dirs = new List<string>((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps"));
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                var path = Path.Combine(dir.Trim('"'), "hermes.exe");
                if (Path.IsPathRooted(path) && File.Exists(path)) paths.Add(path);
            }
            foreach (var path in paths) Console.WriteLine("Launcher candidate (not executed): {0}", path);
            Console.WriteLine("Visible hermes.exe paths: {0}", paths.Count);
            Console.WriteLine("HERMES_HOME override: {0}", string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HERMES_HOME")) ? "unset" : "set (value omitted)");
            if (trial)
            {
                if (count != 0 || paths.Count != 0 || Environment.GetEnvironmentVariable("HERMES_HOME") != null) return 3;
                Console.WriteLine("Fresh disposable VM only. Type INSTALL to request Windows deployment:");
                if (Console.ReadLine() != "INSTALL") return 4;
                var operation = manager.AddPackageByAppInstallerFileAsync(new Uri(Descriptor), AddPackageByAppInstallerOptions.None, null);
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (operation.Status == Windows.Foundation.AsyncStatus.Started && elapsed.Elapsed < TimeSpan.FromMinutes(15))
                    System.Threading.Thread.Sleep(250);
                if (operation.Status == Windows.Foundation.AsyncStatus.Started)
                {
                    operation.Cancel();
                    Console.Error.WriteLine("Timeout: cancellation requested; inspect deployment state before resetting VM.");
                    return 5;
                }
                Console.WriteLine("Deployment status: {0}; HRESULT: {1:X8}", operation.Status, operation.ErrorCode == null ? 0 : operation.ErrorCode.HResult);
                if (operation.Status != Windows.Foundation.AsyncStatus.Completed) return 6;
                var result = operation.GetResults();
                Console.WriteLine("Activity: {0}; extended error: {1}", result.ActivityId, result.ExtendedErrorCode);
                if (result.ExtendedErrorCode != null && result.ExtendedErrorCode.HResult != 0) return 7;
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Inventory failed: {0} (0x{1:X8})", error.GetType().Name, error.HResult);
            return 1;
        }
    }
}