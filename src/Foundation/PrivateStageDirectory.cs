using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.Installer;

[SupportedOSPlatform("windows")]
internal sealed class PrivateStageDirectory : IDisposable
{
    private readonly Stack<SafeFileHandle> handles = new();
    public string Root { get; }
    internal string RootIdentity => TransactionFiles.Identity(handles.Peek(), directory: true);

    public PrivateStageDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.Length < 3 || !char.IsAsciiLetter(directory[0]) || directory[1] != ':' || directory[2] != '\\' ||
            directory[3..].Split('\\').Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("Expected a canonical local staging directory.");
        Root = Path.GetFullPath(directory);
        var volume = new DriveInfo(Path.GetPathRoot(Root)!);
        if (volume.DriveType != DriveType.Fixed || volume.DriveFormat != "NTFS") throw new IOException("Private local NTFS storage required.");
        try
        {
            var ancestors = new Stack<DirectoryInfo>();
            for (var entry = new DirectoryInfo(Root); entry != null; entry = entry.Parent) ancestors.Push(entry);
            foreach (var entry in ancestors)
            {
                var handle = CreateFileW(entry.FullName, 0x80, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
                handles.Push(handle);
                if (handle.IsInvalid || (File.GetAttributes(entry.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new IOException("Unsafe or inaccessible staging directory.");
            }
            CheckPrivateAccess(new DirectoryInfo(Root));
        }
        catch { Dispose(); throw; }
    }

    private static void CheckPrivateAccess(DirectoryInfo directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool Trusted(IdentityReference? principal) => principal is SecurityIdentifier sid &&
            (sid == identity.User || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        var security = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!Trusted(descriptor.Owner) || descriptor.DiscretionaryAcl == null) throw new UnauthorizedAccessException("Private staging ACL required.");
        const FileSystemRights readOnly = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
        foreach (GenericAce entry in descriptor.DiscretionaryAcl)
        {
            if (entry is not CommonAce ace || ace.IsCallback) throw new UnauthorizedAccessException("Unsupported staging ACL.");
            if (ace.AceQualifier == AceQualifier.AccessDenied || Trusted(ace.SecurityIdentifier)) continue;
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0 && ace.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid)) continue;
            if (ace.AceQualifier != AceQualifier.AccessAllowed || ((FileSystemRights)ace.AccessMask & ~readOnly) != 0)
                throw new UnauthorizedAccessException("Staging directory permits untrusted writes.");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, FileMode disposition, uint flags, IntPtr template);

    public void Dispose() { while (handles.TryPop(out var handle)) handle.Dispose(); }
}