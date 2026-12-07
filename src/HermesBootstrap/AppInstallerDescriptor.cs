using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HermesOvms.HermesBootstrap;

public sealed record AppInstallerDescriptor(Uri SelfUri, string Version, string BundleName, string Publisher,
    string BundleVersion, Uri BundleUri, int UpdateCheckHours)
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/appx/appinstaller/2017/2";

    // Checks byte integrity and identity against the supplied pin; this does not authenticate the pin's release authority.
    public static AppInstallerDescriptor Verify(ReadOnlySpan<byte> bytes, HermesDesktopPin pin)
    {
        if (bytes.Length != pin.DescriptorSize) throw new BootstrapException(Rejection.SizeMismatch);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(pin.DescriptorSha256, StringComparison.Ordinal))
            throw new BootstrapException(Rejection.DescriptorDigestMismatch);
        var descriptor = Parse(bytes);
        if (descriptor.SelfUri != pin.DescriptorUri || descriptor.BundleUri != pin.BundleUri || descriptor.BundleName != pin.PackageName ||
            descriptor.Publisher != pin.Publisher || descriptor.Version != pin.PackageVersion.ToString() ||
            descriptor.BundleVersion != pin.PackageVersion.ToString() || descriptor.UpdateCheckHours != pin.UpdateCheckHours)
            throw new BootstrapException(Rejection.DescriptorUnexpected);
        return descriptor;
    }

    // Strict schema: unknown elements, attributes, dependencies, optional packages or update-policy options are rejected.
    public static AppInstallerDescriptor Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > HermesDesktopPin.MaximumDescriptorBytes) throw new BootstrapException(Rejection.DescriptorMalformed);
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = HermesDesktopPin.MaximumDescriptorBytes,
                IgnoreComments = false, IgnoreProcessingInstructions = false, IgnoreWhitespace = false,
            };
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            if (document.Root is not { } root || document.Nodes().Any(node => node is not XElement && !(node is XText blank && string.IsNullOrWhiteSpace(blank.Value))) ||
                document.DescendantNodes().Any(node => node is XComment or XProcessingInstruction or XCData || node is XText text && !string.IsNullOrWhiteSpace(text.Value)))
                throw Malformed();
            if (root.Name != Ns + "AppInstaller") throw Malformed();
            var self = Attributes(root, "Uri", "Version");
            var children = Children(root, "MainBundle", "UpdateSettings");
            var bundle = Attributes(children[0], "Name", "Publisher", "Version", "Uri");
            Children(children[0]);
            var update = Children(children[1], "OnLaunch");
            var hours = Attributes(update[0], "HoursBetweenUpdateChecks");
            Children(update[0]);
            Attributes(children[1]);
            if (!int.TryParse(hours[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var interval) || interval > 168)
                throw Malformed();
            return new(Https(self[0]), self[1], bundle[0], bundle[1], bundle[2], Https(bundle[3]), interval);
        }
        catch (Exception error) when (error is XmlException or InvalidOperationException or UriFormatException or InvalidDataException)
        { throw Malformed(); }
    }

    private static BootstrapException Malformed() => new(Rejection.DescriptorMalformed);

    private static Uri Https(string text)
    {
        try { return HermesDesktopPin.Origin(text); }
        catch (BootstrapException) { throw Malformed(); }
    }

    // Returns attribute values in the requested order; any other attribute (except namespace declarations) rejects.
    private static string[] Attributes(XElement element, params string[] names)
    {
        var attributes = element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).ToArray();
        if (attributes.Length != names.Length || attributes.Any(attribute => attribute.Name.Namespace != XNamespace.None)) throw Malformed();
        return names.Select(name => element.Attribute(name)?.Value ?? throw Malformed()).ToArray();
    }

    // Requires exactly these child elements in order, with no text or extra content.
    private static XElement[] Children(XElement element, params string[] names)
    {
        var children = element.Elements().ToArray();
        if (children.Length != names.Length || element.Nodes().Any(node => node is XText text && !string.IsNullOrWhiteSpace(text.Value))) throw Malformed();
        for (int i = 0; i < names.Length; i++)
            if (children[i].Name != Ns + names[i]) throw Malformed();
        return children;
    }
}
