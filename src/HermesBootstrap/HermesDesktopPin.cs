using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HermesOvms.HermesBootstrap;

public enum PinProvenance
{
    // Observed upstream evidence that no release authority has signed. Development use only.
    ReviewedEvidenceUnsigned,
    // Compatibility value only. Caller assertions do not establish release authority.
    ReleaseAuthority,
}

// Windows package identity derivation, so the publisher DN independently implies the family suffix.
public static class PackageIdentity
{
    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public static string PublisherId(string publisher)
    {
        var hash = SHA256.HashData(Encoding.Unicode.GetBytes(publisher));
        ulong bits = 0;
        for (int i = 0; i < 8; i++) bits = (bits << 8) | hash[i];
        var id = new char[13];
        for (int i = 0; i < 13; i++)
        {
            // 13 groups of 5 bits cover 64 bits plus one zero padding bit.
            int shift = 59 - 5 * i;
            id[i] = Alphabet[(int)(shift >= 0 ? (bits >> shift) & 31 : (bits << 1) & 31)];
        }
        return new string(id);
    }

    public static string Family(string name, string publisher) => name + "_" + PublisherId(publisher);
    public static string FullName(string name, Version version, string architecture, string publisher) =>
        $"{name}_{version}_{architecture}__{PublisherId(publisher)}";
}

public sealed class HermesDesktopPin
{
    public const int MaximumDescriptorBytes = 64 * 1024;
    public const long MaximumBundleBytes = 16L << 30;

    private HermesDesktopPin() { }

    public string PackageName { get; private init; } = "";
    public string Publisher { get; private init; } = "";
    public Version PackageVersion { get; private init; } = new();
    public string Architecture { get; private init; } = "";
    public Uri DescriptorUri { get; private init; } = null!;
    public long DescriptorSize { get; private init; }
    public string DescriptorSha256 { get; private init; } = "";
    public Uri BundleUri { get; private init; } = null!;
    public long BundleSize { get; private init; }
    public string BundleSha256 { get; private init; } = "";
    public int UpdateCheckHours { get; private init; }
    public int MinimumWindowsBuild { get; private init; }
    public PinProvenance Provenance { get; private init; }

    public string Host => DescriptorUri.Host;
    public string FamilyName => PackageIdentity.Family(PackageName, Publisher);
    public string FullName => PackageIdentity.FullName(PackageName, PackageVersion, Architecture, Publisher);

    // Descriptor bytes observed 2026-12-04 (592 bytes, unchanged since 0.5A); bundle evidence is experiments/0.5A (signtool-verified).
    // Not release-authorized: the stable feed targets rc.3-v0.22.0 and Nous has not confirmed that intent.
    public static HermesDesktopPin ReviewedStable { get; } = Create(
        "NousResearch.HermesBundled",
        "CN=Nous Research Inc., O=Nous Research Inc., L=Austin, S=Texas, C=US",
        "2026.6864.2132.0", "x64",
        "https://hermes-assets.nousresearch.com/releases/win32/stable/stable.appinstaller", 592,
        "60204D058A18ECA1AF2456A9F65CD30B23C6C95703B9EDF06A011E6FFB5FEB6E",
        "https://hermes-assets.nousresearch.com/releases/tag/rc.3-v0.22.0/HermesBundled-2026.6864.2132.0-win.msixbundle", 4333826858,
        "45FAA4E1846096F8D68A3F76E2FC70F505C9DF596D86C1190811A2E64BB148E4",
        12, 22621, PinProvenance.ReviewedEvidenceUnsigned);

    public static HermesDesktopPin Create(string packageName, string publisher, string version, string architecture,
        string descriptorUri, long descriptorSize, string descriptorSha256,
        string bundleUri, long bundleSize, string bundleSha256,
        int updateCheckHours, int minimumWindowsBuild, PinProvenance provenance)
    {
        static BootstrapException Invalid() => new(Rejection.InvalidPin);
        if (packageName is null || !Regex.IsMatch(packageName, @"\A[A-Za-z0-9][A-Za-z0-9.\-]{0,49}\z") ||
            publisher is not { Length: > 0 and <= 512 } || publisher.Any(char.IsControl) ||
            !Version.TryParse(version, out var parsed) || parsed.Revision < 0 || parsed.ToString() != version ||
            architecture != "x64" || descriptorSize is < 1 or > MaximumDescriptorBytes || bundleSize is < 1 or > MaximumBundleBytes ||
            !IsDigest(descriptorSha256) || !IsDigest(bundleSha256) || updateCheckHours is < 0 or > 168 ||
            minimumWindowsBuild < 22621 || !Enum.IsDefined(provenance)) throw Invalid();
        var descriptor = Origin(descriptorUri);
        var bundle = Origin(bundleUri);
        // Descriptor and bundle must share one exact host; a mirror or CDN hop needs its own review.
        if (!string.Equals(descriptor.Host, bundle.Host, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        return new HermesDesktopPin
        {
            PackageName = packageName, Publisher = publisher, PackageVersion = parsed, Architecture = architecture,
            DescriptorUri = descriptor, DescriptorSize = descriptorSize, DescriptorSha256 = descriptorSha256.ToUpperInvariant(),
            BundleUri = bundle, BundleSize = bundleSize, BundleSha256 = bundleSha256.ToUpperInvariant(),
            UpdateCheckHours = updateCheckHours,
            MinimumWindowsBuild = minimumWindowsBuild,
            Provenance = provenance,
        };
    }

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    // Descriptor/bundle URIs must be plain HTTPS: no credentials, query, fragment or custom port.
    internal static Uri Origin(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || !uri.IsDefaultPort ||
            uri.AbsolutePath.Length < 2 || uri.AbsoluteUri != text) throw new BootstrapException(Rejection.InvalidPin);
        return uri;
    }
}
