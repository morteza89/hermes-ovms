using HermesOvms.HermesBootstrap;
using System.Security.AccessControl;
using System.Security.Principal;

internal static partial class Tests
{
    private static void StageCases()
    {
        var bytes = Bytes(DescriptorText());
        var pin = PinFor(bytes, Body(10, 1));
        string NewRoot() => Path.Combine(Path.GetTempPath(), "hermes-bootstrap-tests-" + Guid.NewGuid().ToString("N"));
        void Cleanup(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var directory in Directory.GetDirectories(root))
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) Directory.Delete(directory);
            Directory.Delete(root, true);
        }
        Check("staging publishes only the pinned bytes and reuses identical files without replacing them", async () =>
        {
            var root = NewRoot();
            try
            {
                string path;
                using (var first = await StagedDescriptor.StageAsync(root, pin, bytes, default)) { Require(!first.Reused && File.ReadAllBytes(first.Path).SequenceEqual(bytes)); path = first.Path; }
                var stamp = File.GetCreationTimeUtc(path);
                using var second = await StagedDescriptor.StageAsync(root, pin, bytes, default);
                Require(second.Reused && second.Path == path && File.GetCreationTimeUtc(path) == stamp);
                Require(Directory.GetFiles(Path.GetDirectoryName(path)!).Length == 1);
            }
            finally { Cleanup(root); }
        });
        Check("a held staged descriptor cannot be modified, replaced or deleted", async () =>
        {
            var root = NewRoot();
            try
            {
                using var staged = await StagedDescriptor.StageAsync(root, pin, bytes, default);
                foreach (var attempt in new Action[] { () => File.OpenWrite(staged.Path).Dispose(), () => File.Delete(staged.Path), () => File.Move(staged.Path, staged.Path + ".x") })
                    try { attempt(); throw new InvalidOperationException("Handle did not protect file."); } catch (IOException) { }
                using var reader = new FileStream(staged.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                foreach (var directory in new[] { root, Path.Combine(root, "hermes-desktop"), Path.GetDirectoryName(staged.Path)! })
                    try { Directory.Move(directory, directory + ".moved"); throw new InvalidOperationException("Ancestor was movable."); } catch (IOException) { }
                Rejects(Rejection.HandlerUnverified, () => new ShellAppInstallerLauncher().Open(staged));
            }
            finally { Cleanup(root); }
        });
        Check("a conflicting existing file is reported and left untouched", async () =>
        {
            var root = NewRoot();
            try
            {
                CreatePrivateDirectory(root);
                CreatePrivateDirectory(Path.Combine(root, "hermes-desktop"));
                var directory = Path.Combine(root, "hermes-desktop", pin.DescriptorSha256.ToLowerInvariant());
                CreatePrivateDirectory(directory);
                var existing = Path.Combine(directory, "stable.appinstaller");
                File.WriteAllText(existing, "not the pinned descriptor");
                Rejects(Rejection.StageConflict, () => StagedDescriptor.StageAsync(root, pin, bytes, default));
                Require(File.ReadAllText(existing) == "not the pinned descriptor");
                Require(Directory.GetFiles(directory).Length == 1);
                await Task.CompletedTask;
            }
            finally { Cleanup(root); }
        });
        Check("relative roots and unpinned bytes are refused", () =>
        {
            Rejects(Rejection.StageUnsafe, () => StagedDescriptor.StageAsync("relative\\root", pin, bytes, default));
            var root = NewRoot();
            try
            {
                Rejects(Rejection.StageUnsafe, () => StagedDescriptor.StageAsync(root, pin, Bytes(DescriptorText(version: "9.9.9.9")), default));
                Require(!Directory.Exists(root));
            }
            finally { Cleanup(root); }
        });
        Check("a reparse point inside the staging path is refused", async () =>
        {
            var root = NewRoot(); var target = NewRoot();
            try
            {
                CreatePrivateDirectory(root); CreatePrivateDirectory(target);
                var link = Path.Combine(root, "hermes-desktop");
                using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
                junction.StandardOutput.ReadToEnd(); junction.WaitForExit();
                if (junction.ExitCode != 0) throw new SkipException("cannot create a reparse point for this user");
                Rejects(Rejection.StageUnsafe, () => StagedDescriptor.StageAsync(root, pin, bytes, default));
                Require(Directory.GetFileSystemEntries(target).Length == 0);
                await Task.CompletedTask;
            }
            finally { Cleanup(root); Cleanup(target); }
        });
        Check("permissive staging ACLs are rejected without repair", async () =>
        {
            var root = NewRoot();
            try
            {
                using (await StagedDescriptor.StageAsync(root, pin, bytes, default)) { }
                var directory = new DirectoryInfo(root);
                var security = directory.GetAccessControl();
                var rule = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Write, AccessControlType.Allow);
                security.AddAccessRule(rule); directory.SetAccessControl(security);
                Rejects(Rejection.StageUnsafe, () => StagedDescriptor.StageAsync(root, pin, bytes, default));
                Require(directory.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                    .Any(entry => entry.IdentityReference.Equals(rule.IdentityReference) && (entry.FileSystemRights & FileSystemRights.Write) != 0));
            }
            finally { Cleanup(root); }
        });
        Check("concurrent staging reuses identical bytes without overwriting", async () =>
        {
            var root = NewRoot();
            try
            {
                using (await StagedDescriptor.StageAsync(root, pin, bytes, default)) { }
                var staged = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => StagedDescriptor.StageAsync(root, pin, bytes, default)));
                try { Require(staged.All(entry => entry.Reused && File.ReadAllBytes(entry.Path).SequenceEqual(bytes))); }
                finally { foreach (var entry in staged) entry.Dispose(); }
            }
            finally { Cleanup(root); }
        });
        Check("cancelled staging creates nothing", async () =>
        {
            var root = NewRoot();
            using var source = new CancellationTokenSource(); source.Cancel();
            try { await StagedDescriptor.StageAsync(root, pin, bytes, source.Token); throw new InvalidOperationException("Cancellation was swallowed."); }
            catch (OperationCanceledException) { Require(!Directory.Exists(root)); }
        });
    }

    // Fixtures inherit the temp ACL unless created here; staging rejects inherited permissive ACLs.
    private static void CreatePrivateDirectory(string path)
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
}
