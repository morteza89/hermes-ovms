using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.HermesBootstrap;

public sealed record BundleEvidence(long Bytes, string Sha256, string SignerSubject, string SignerThumbprint,
    string ManifestName, string ManifestPublisher, Version ManifestVersion);

// Downloads the pinned bundle into a private directory and holds it read-only (no write/delete sharing) after verifying
// size, SHA-256, bundle manifest identity and Authenticode signer through the held handle. Disposing deletes the copy.
// Staging is not installation: a by-URI add of this file would be a sideload with no Store or App Installer owner,
// so nothing here deploys it.
public sealed class StagedBundle : IDisposable
{
    public const long DiskMarginBytes = 512L << 20;
    private const string BundleNamespace = "http://schemas.microsoft.com/appx/2013/bundle";
    private FileStream? handle;
    private readonly List<SafeFileHandle> locks;
    private readonly string directory;

    private StagedBundle(string path, string directory, FileStream handle, List<SafeFileHandle> locks, BundleEvidence evidence)
    { Path = path; this.directory = directory; this.handle = handle; this.locks = locks; Evidence = evidence; }

    public string Path { get; }
    public BundleEvidence Evidence { get; }

    public void Dispose()
    {
        if (handle is null) return;
        handle.Dispose(); handle = null;
        Remove(Path, directory);
        for (int index = locks.Count - 1; index >= 0; index--) locks[index].Dispose();
        locks.Clear();
    }

    public static Task<StagedBundle> StageAsync(string stageRoot, HermesDesktopPin pin, IAssetTransport transport, TimeSpan deadline,
        IProgress<long>? progress, CancellationToken cancellation) =>
        StageAsync(stageRoot, pin, transport, deadline, progress, root => new DriveInfo(root).AvailableFreeSpace, cancellation);

    internal static async Task<StagedBundle> StageAsync(string stageRoot, HermesDesktopPin pin, IAssetTransport transport, TimeSpan deadline,
        IProgress<long>? progress, Func<string, long> freeSpace, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !System.IO.Path.IsPathFullyQualified(stageRoot) || stageRoot.StartsWith("\\\\", StringComparison.Ordinal))
            throw new BootstrapException(Rejection.StageUnsafe);
        var root = System.IO.Path.GetFullPath(stageRoot);
        if (root.IndexOf(':', 2) >= 0) throw new BootstrapException(Rejection.StageUnsafe);
        var locks = new List<SafeFileHandle>();
        string? directory = null, path = null;
        FileStream? held = null;
        bool transferred = false;
        try
        {
            if (!Directory.Exists(root)) StagedDescriptor.CreatePrivate(root);
            StagedDescriptor.LockDirectory(root, locks);
            StagedDescriptor.RequirePrivate(new DirectoryInfo(root).GetAccessControl());
            if (freeSpace(System.IO.Path.GetPathRoot(root)!) < pin.BundleSize + DiskMarginBytes) throw new BootstrapException(Rejection.InsufficientDisk);
            directory = System.IO.Path.Combine(root, "bundle-" + Guid.NewGuid().ToString("N"));
            StagedDescriptor.CreatePrivate(directory);
            StagedDescriptor.LockDirectory(directory, locks);
            StagedDescriptor.RequirePrivate(new DirectoryInfo(directory).GetAccessControl());
            path = System.IO.Path.Combine(directory, pin.PackageName + ".msixbundle");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                var result = await transport.DownloadAsync(pin.BundleUri, new(pin.BundleSize, deadline, TransferLimits.DefaultStall), file, progress, cancellation);
                if (result.Bytes != pin.BundleSize) throw new BootstrapException(Rejection.SizeMismatch);
                if (!result.Sha256.Equals(pin.BundleSha256, StringComparison.OrdinalIgnoreCase)) throw new BootstrapException(Rejection.BundleDigestMismatch);
                file.Flush(true);
            }
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            StagedDescriptor.RequirePrivate(new FileInfo(path).GetAccessControl());
            if (!StagedDescriptor.GetFileInformationByHandle(held.SafeFileHandle, out var information) || information.NumberOfLinks != 1 ||
                (information.Attributes & (uint)FileAttributes.ReparsePoint) != 0) throw new BootstrapException(Rejection.StageUnsafe);
            // Re-hash through the held handle: these are the bytes any later reader of this path will see.
            if (held.Length != pin.BundleSize || !Convert.ToHexString(await SHA256.HashDataAsync(held, cancellation)).Equals(pin.BundleSha256, StringComparison.OrdinalIgnoreCase))
                throw new BootstrapException(Rejection.BundleDigestMismatch);
            held.Position = 0;
            var (name, publisher, version) = ReadManifest(held);
            if (name != pin.PackageName || publisher != pin.Publisher || version != pin.PackageVersion) throw new BootstrapException(Rejection.BundleManifestMismatch);
            cancellation.ThrowIfCancellationRequested();
            using var signer = BundleSignature.Verify(held.SafeFileHandle, path);
            if (signer.SubjectName.Name != new X500DistinguishedName(pin.Publisher).Name) throw new BootstrapException(Rejection.SignerMismatch);
            held.Position = 0;
            var staged = new StagedBundle(path, directory, held, locks,
                new(pin.BundleSize, pin.BundleSha256, signer.SubjectName.Name, signer.Thumbprint, name, publisher, version));
            transferred = true;
            return staged;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        { throw new BootstrapException(Rejection.StageUnsafe); }
        finally
        {
            if (!transferred)
            {
                held?.Dispose();
                if (directory is not null) Remove(path, directory);
                for (int index = locks.Count - 1; index >= 0; index--) locks[index].Dispose();
            }
        }
    }

    private static (string Name, string Publisher, Version Version) ReadManifest(Stream bundle)
    {
        try
        {
            using var zip = new ZipArchive(bundle, ZipArchiveMode.Read, leaveOpen: true);
            var entry = zip.GetEntry("AppxMetadata/AppxBundleManifest.xml");
            if (entry is null || entry.Length is <= 0 or > 1 << 20) throw new BootstrapException(Rejection.BundleManifestMismatch);
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 << 20 });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.LocalName != "Identity" || reader.NamespaceURI != BundleNamespace) continue;
                if (reader.GetAttribute("Name") is { } name && reader.GetAttribute("Publisher") is { } publisher &&
                    Version.TryParse(reader.GetAttribute("Version"), out var version)) return (name, publisher, version);
                break;
            }
        }
        catch (Exception error) when (error is InvalidDataException or XmlException or IOException) { }
        throw new BootstrapException(Rejection.BundleManifestMismatch);
    }

    private static void Remove(string? path, string directory)
    {
        try { if (path is not null) File.Delete(path); Directory.Delete(directory); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class BundleSignature
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint UiNone = 2, RevokeWholeChain = 1, ChoiceFile = 1, StateVerify = 1, StateClose = 2, RevocationExcludeRoot = 0x80;

    // Verifies through the open handle so the checked bytes are the held bytes, then returns the leaf signer certificate.
    public static X509Certificate2 Verify(SafeFileHandle file, string path)
    {
        bool added = false;
        var pathText = Marshal.StringToHGlobalUni(path);
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFileInfo>());
        try
        {
            file.DangerousAddRef(ref added);
            Marshal.StructureToPtr(new TrustFileInfo { Size = (uint)Marshal.SizeOf<TrustFileInfo>(), Path = pathText, File = file.DangerousGetHandle() }, info, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = UiNone, RevocationChecks = RevokeWholeChain, UnionChoice = ChoiceFile,
                File = info, StateAction = StateVerify, ProviderFlags = RevocationExcludeRoot,
            };
            var action = GenericVerifyV2;
            var status = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            try
            {
                if (status != 0) throw new BootstrapException(Rejection.SignatureUntrusted);
                var provider = WTHelperProvDataFromStateData(data.State);
                var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                var certificate = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
                // CRYPT_PROVIDER_CERT: DWORD cbStruct, then the pointer-aligned PCCERT_CONTEXT.
                var context = certificate == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(certificate, IntPtr.Size);
                if (context == IntPtr.Zero) throw new BootstrapException(Rejection.SignatureUntrusted);
                return new X509Certificate2(context);
            }
            finally
            {
                data.StateAction = StateClose;
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(info);
            Marshal.FreeHGlobal(pathText);
            if (added) file.DangerousRelease();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFileInfo { public uint Size; public IntPtr Path; public IntPtr File; public IntPtr KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData, SipClientData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
}
