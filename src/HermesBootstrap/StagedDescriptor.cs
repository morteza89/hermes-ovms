using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace HermesOvms.HermesBootstrap;

// Holds a read-only handle (no write/delete sharing) on the verified descriptor so it cannot change while App Installer opens it.
public sealed class StagedDescriptor : IDisposable
{
    private FileStream? handle;
    private readonly List<SafeFileHandle> directories;
    private StagedDescriptor(string path, FileStream handle, bool reused, List<SafeFileHandle> directories)
    { Path = path; this.handle = handle; Reused = reused; this.directories = directories; }
    public string Path { get; }
    public bool Reused { get; }
    public void Dispose()
    {
        handle?.Dispose(); handle = null;
        for (int index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
        directories.Clear();
    }

    // Pinned bytes are the only thing this class will ever publish. Existing files are reused only when byte-identical, never replaced.
    public static async Task<StagedDescriptor> StageAsync(string stageRoot, HermesDesktopPin pin, ReadOnlyMemory<byte> verifiedBytes, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !System.IO.Path.IsPathFullyQualified(stageRoot) || stageRoot.StartsWith("\\\\", StringComparison.Ordinal) ||
            verifiedBytes.Length != pin.DescriptorSize ||
            !Convert.ToHexString(SHA256.HashData(verifiedBytes.Span)).Equals(pin.DescriptorSha256, StringComparison.Ordinal))
            throw new BootstrapException(Rejection.StageUnsafe);
        var locks = new List<SafeFileHandle>();
        bool transferred = false;
        try
        {
            var directory = System.IO.Path.GetFullPath(stageRoot);
            if (directory.IndexOf(':', 2) >= 0 || directory.Split('\\').Any(part => part.EndsWith(' ') || part.EndsWith('.')))
                throw new BootstrapException(Rejection.StageUnsafe);
            var ancestors = new Stack<string>();
            for (var ancestor = Directory.GetParent(directory); ancestor is not null; ancestor = ancestor.Parent) ancestors.Push(ancestor.FullName);
            foreach (var ancestor in ancestors)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Directory.Exists(ancestor)) CreatePrivate(ancestor);
                LockDirectory(ancestor, locks);
            }
            foreach (var part in new[] { "", "hermes-desktop", pin.DescriptorSha256.ToLowerInvariant() })
            {
                cancellation.ThrowIfCancellationRequested();
                directory = System.IO.Path.Combine(directory, part);
                if (!Directory.Exists(directory)) CreatePrivate(directory);
                LockDirectory(directory, locks);
                RequirePrivate(new DirectoryInfo(directory).GetAccessControl());
            }
            var final = System.IO.Path.Combine(directory, "stable.appinstaller");
            var temporary = System.IO.Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            bool reused = false;
            try
            {
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await file.WriteAsync(verifiedBytes, cancellation);
                    file.Flush(true);
                }
                File.Move(temporary, final, overwrite: false);
            }
            catch (IOException) when (File.Exists(final)) { reused = true; }
            finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            if ((File.GetAttributes(final) & FileAttributes.ReparsePoint) != 0) throw new BootstrapException(Rejection.StageUnsafe);
            var held = new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                RequirePrivate(new FileInfo(final).GetAccessControl());
                if (!GetFileInformationByHandle(held.SafeFileHandle, out var information) || information.NumberOfLinks != 1 ||
                    (information.Attributes & (uint)FileAttributes.ReparsePoint) != 0) throw new BootstrapException(Rejection.StageUnsafe);
                if (held.Length != pin.DescriptorSize || !Convert.ToHexString(await SHA256.HashDataAsync(held, cancellation)).Equals(pin.DescriptorSha256, StringComparison.Ordinal))
                    throw new BootstrapException(Rejection.StageConflict);
                held.Position = 0;
                cancellation.ThrowIfCancellationRequested();
                var staged = new StagedDescriptor(final, held, reused, locks);
                transferred = true;
                return staged;
            }
            catch { held.Dispose(); throw; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        { throw new BootstrapException(Rejection.StageUnsafe); }
        finally
        {
            if (!transferred) for (int index = locks.Count - 1; index >= 0; index--) locks[index].Dispose();
        }
    }

    internal static void CreatePrivate(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(identity.User!);
        foreach (var sid in new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }

    internal static void RequirePrivate(FileSystemSecurity security)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var allowed = new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) };
        if (!allowed.Contains(security.GetOwner(typeof(SecurityIdentifier)))) throw new BootstrapException(Rejection.StageUnsafe);
        const FileSystemRights mutation = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & mutation) != 0 && !allowed.Contains(rule.IdentityReference))
                throw new BootstrapException(Rejection.StageUnsafe);
    }

    internal static void LockDirectory(string path, List<SafeFileHandle> locks)
    {
        var held = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (held.IsInvalid) { held.Dispose(); throw new BootstrapException(Rejection.StageUnsafe); }
        locks.Add(held);
        if (!GetFileInformationByHandle(held, out var information) || (information.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new BootstrapException(Rejection.StageUnsafe);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
