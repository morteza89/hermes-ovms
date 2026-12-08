using System.Runtime.InteropServices;
using AppModel = Windows.ApplicationModel;
using Deployment = Windows.Management.Deployment;

namespace HermesOvms.HermesBootstrap;

// URI and policy fields are observation data only; they do not establish verified ownership.
public sealed record RegisteredPackage(string FullName, string Name, Version Version, string Architecture, string PublisherId,
    string? InstallLocation, Uri? UpdateDescriptorUri, Uri? PolicySourceUri = null, Uri? PolicyUpdateUri = null, Uri? PolicyRepairUri = null,
    int? PolicyUpdateCheckHours = null, string SignatureKind = "Unknown", bool StatusOk = false, string Status = "Unknown", bool StatusKnown = false,
    bool IsDevelopmentMode = false, bool IsFramework = false, bool IsResourcePackage = false, bool IsOptional = false, bool IsBundle = false,
    bool OwnershipPolicyKnown = false);

internal sealed record PackageObservation(string FamilyName, string FullName, string Name, Version Version, string Architecture, string PublisherId,
    string? InstallLocation, Uri? UpdateDescriptorUri, Uri? PolicySourceUri, Uri? PolicyUpdateUri, Uri? PolicyRepairUri,
    int? PolicyUpdateCheckHours, string SignatureKind, bool StatusOk, string Status, bool StatusKnown,
    bool IsDevelopmentMode, bool IsFramework, bool IsResourcePackage, bool IsOptional, bool IsBundle, bool OwnershipPolicyKnown);

internal interface IWindowsPackageSource
{
    IReadOnlyList<PackageObservation> FindByFamily(string familyName, CancellationToken cancellation);
}

public interface IPackageRegistry
{
    // Packages registered for the current user in the given family. Registration is evidence of deployment, not of usability.
    Task<IReadOnlyList<RegisteredPackage>> FindByFamilyAsync(string familyName, CancellationToken cancellation);
}

public sealed class Win32PackageRegistry : IPackageRegistry
{
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorSuccess = 0;
    internal delegate int FamilyQuery(string family, ref uint count, IntPtr pointers, ref uint length, IntPtr buffer);
    private readonly IWindowsPackageSource source;

    public Win32PackageRegistry() : this(new WinRtPackageSource()) { }
    internal Win32PackageRegistry(IWindowsPackageSource source) { this.source = source; }
    internal Win32PackageRegistry(FamilyQuery query) : this(new NativeFamilyQuerySource(query)) { }

    public Task<IReadOnlyList<RegisteredPackage>> FindByFamilyAsync(string familyName, CancellationToken cancellation) =>
        Task.Run<IReadOnlyList<RegisteredPackage>>(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows()) throw new BootstrapException(Rejection.RegistryUnavailable);
            RegisteredPackage[] packages;
            try
            {
                var observed = source.FindByFamily(familyName, cancellation);
                if (observed.Any(package => !string.Equals(package.FamilyName, familyName, StringComparison.OrdinalIgnoreCase)))
                    throw new BootstrapException(Rejection.RegistryUnavailable);
                packages = observed
                    .Select(observed => new RegisteredPackage(observed.FullName, observed.Name, observed.Version, observed.Architecture,
                        observed.PublisherId, observed.InstallLocation, observed.UpdateDescriptorUri, observed.PolicySourceUri,
                        observed.PolicyUpdateUri, observed.PolicyRepairUri, observed.PolicyUpdateCheckHours, observed.SignatureKind,
                        observed.StatusOk, observed.Status, observed.StatusKnown, observed.IsDevelopmentMode, observed.IsFramework,
                        observed.IsResourcePackage, observed.IsOptional, observed.IsBundle, observed.OwnershipPolicyKnown))
                    .ToArray();
            }
            catch (Exception error) when (error is not OperationCanceledException and not BootstrapException)
            {
                throw new BootstrapException(Rejection.RegistryUnavailable);
            }
            cancellation.ThrowIfCancellationRequested();
            return Array.AsReadOnly(packages);
        }, cancellation);

    // Full name format: Name_Version_Architecture_ResourceId_PublisherId. Resource packages are not the main package.
    internal static RegisteredPackage? Describe(string fullName)
    {
        var parts = fullName.Split('_');
        if (parts.Length != 5 || parts[3].Length != 0 || !Version.TryParse(parts[1], out var version)) return null;
        return new(fullName, parts[0], version, parts[2], parts[4], InstallLocation(fullName), null);
    }

    private static string? InstallLocation(string fullName)
    {
        uint length = 0;
        if (GetPackagePathByFullName(fullName, ref length, IntPtr.Zero) != ErrorInsufficientBuffer || length is 0 or > 32768) return null;
        var buffer = Marshal.AllocHGlobal((int)length * sizeof(char));
        try { return GetPackagePathByFullName(fullName, ref length, buffer) == ErrorSuccess ? Marshal.PtrToStringUni(buffer) : null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal sealed class NativeFamilyQuerySource(FamilyQuery query) : IWindowsPackageSource
    {
        public IReadOnlyList<PackageObservation> FindByFamily(string familyName, CancellationToken cancellation)
        {
            var names = FullNames(query, familyName, cancellation);
            var observed = new List<PackageObservation>(names.Length);
            foreach (var fullName in names)
            {
                var parsed = Describe(fullName) ?? throw new BootstrapException(Rejection.RegistryUnavailable);
                observed.Add(new(parsed.Name + "_" + parsed.PublisherId, parsed.FullName, parsed.Name, parsed.Version, parsed.Architecture,
                    parsed.PublisherId, parsed.InstallLocation, parsed.UpdateDescriptorUri, parsed.PolicySourceUri, parsed.PolicyUpdateUri,
                    parsed.PolicyRepairUri, parsed.PolicyUpdateCheckHours, parsed.SignatureKind, parsed.StatusOk, parsed.Status,
                    parsed.StatusKnown, parsed.IsDevelopmentMode, parsed.IsFramework, parsed.IsResourcePackage, parsed.IsOptional,
                    parsed.IsBundle, parsed.OwnershipPolicyKnown));
            }
            return observed;
        }
    }

    internal sealed class WinRtPackageSource : IWindowsPackageSource
    {
        internal delegate Deployment.PackageManager PackageManagerFactory();
        private readonly PackageManagerFactory managerFactory;

        public WinRtPackageSource() : this(() => new Deployment.PackageManager()) { }
        internal WinRtPackageSource(PackageManagerFactory managerFactory) { this.managerFactory = managerFactory; }

        public IReadOnlyList<PackageObservation> FindByFamily(string familyName, CancellationToken cancellation)
        {
            try
            {
                var manager = managerFactory();
                cancellation.ThrowIfCancellationRequested();
                var found = new List<PackageObservation>();
                foreach (var package in manager.FindPackagesForUser(string.Empty, familyName))
                {
                    cancellation.ThrowIfCancellationRequested();
                    found.Add(ObservePackage(package, familyName));
                }
                return found;
            }
            catch (Exception error) when (error is not OperationCanceledException and not BootstrapException)
            {
                throw new BootstrapException(Rejection.RegistryUnavailable);
            }
        }

        private static PackageObservation ObservePackage(AppModel.Package package, string familyName)
        {
            var id = package.Id ?? throw new BootstrapException(Rejection.RegistryUnavailable);
            var observedFamily = id.FamilyName;
            var fullName = id.FullName;
            var name = id.Name;
            var publisherId = id.PublisherId;
            if (string.IsNullOrWhiteSpace(observedFamily) || string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(publisherId))
                throw new BootstrapException(Rejection.RegistryUnavailable);
            if (!string.Equals(observedFamily, familyName, StringComparison.OrdinalIgnoreCase))
                throw new BootstrapException(Rejection.RegistryUnavailable);
            var architecture = NormalizeArchitecture(id.Architecture.ToString());
            var version = new Version((int)id.Version.Major, (int)id.Version.Minor, (int)id.Version.Build, (int)id.Version.Revision);
            var install = string.IsNullOrWhiteSpace(package.InstalledPath) ? null : package.InstalledPath;
            var status = DescribeStatus(package.Status, out var statusOk, out var statusKnown);
            var signature = package.SignatureKind.ToString();
            var sourceUri = package.GetAppInstallerInfo()?.Uri;
            return new(observedFamily, fullName, name, version, architecture, publisherId, install, sourceUri,
                sourceUri, null, null, null,
                signature, statusOk, status, statusKnown,
                package.IsDevelopmentMode, package.IsFramework, package.IsResourcePackage, package.IsOptional, package.IsBundle, false);
        }

        private static string NormalizeArchitecture(string architecture) => architecture switch
        {
            "X64" => "x64",
            "X86" => "x86",
            "Arm64" => "arm64",
            "Arm" => "arm",
            "Neutral" => "neutral",
            _ => architecture.ToLowerInvariant()
        };

        private static string DescribeStatus(AppModel.PackageStatus status, out bool ok, out bool known)
        {
            ok = status.VerifyIsOK();
            if (ok)
            {
                known = true;
                return "Ok";
            }
            var issues = status.GetType()
                .GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                .Where(property => property.PropertyType == typeof(bool) && property.CanRead)
                .Select(property => (property.Name, Value: (bool)(property.GetValue(status) ?? false)))
                .Where(item => item.Value)
                .Select(item => item.Name)
                .ToArray();
            known = issues.Length != 0;
            return known ? string.Join(",", issues) : "Unknown";
        }
    }

    private static string[] FullNames(FamilyQuery query, string family, CancellationToken cancellation)
    {
        uint count = 0, length = 0;
        var result = query(family, ref count, IntPtr.Zero, ref length, IntPtr.Zero);
        cancellation.ThrowIfCancellationRequested();
        if (result == ErrorSuccess && count == 0 && length == 0) return [];
        if (result != ErrorInsufficientBuffer || count is 0 or > 64 || length is 0 or > 32768) throw new BootstrapException(Rejection.RegistryUnavailable);
        var capacity = count;
        var characters = length;
        var pointers = Marshal.AllocHGlobal((int)count * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal((int)length * sizeof(char));
        try
        {
            result = query(family, ref count, pointers, ref length, buffer);
            cancellation.ThrowIfCancellationRequested();
            if (result != ErrorSuccess || count == 0 || count > capacity || length == 0 || length > characters)
                throw new BootstrapException(Rejection.RegistryUnavailable);
            var names = new string[count];
            for (int index = 0; index < count; index++)
            {
                var pointer = Marshal.ReadIntPtr(pointers, index * IntPtr.Size);
                var offset = pointer.ToInt64() - buffer.ToInt64();
                if (offset < 0 || offset % sizeof(char) != 0 || offset >= length * sizeof(char)) throw new BootstrapException(Rejection.RegistryUnavailable);
                var text = Marshal.PtrToStringUni(pointer, (int)length - (int)(offset / sizeof(char)))!;
                var end = text.IndexOf('\0');
                if (end <= 0) throw new BootstrapException(Rejection.RegistryUnavailable);
                names[index] = text[..end];
            }
            return names;
        }
        finally { Marshal.FreeHGlobal(pointers); Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string packageFamilyName, ref uint count, IntPtr packageFullNames, ref uint bufferLength, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, IntPtr path);
}
