using System.Diagnostics;
using System.Runtime.InteropServices;
using HermesOvms.Installer;

internal static partial class Tests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string newPath, string existingPath, IntPtr security);

    private static int TrustProbe(string root, string mode, string value)
    {
        if (mode == "replay")
        {
            var authority = new ReleaseAuthority(root, "kit", "stable", Digest(Bytes(Initial)), [new(value, 1, 10)], new Dictionary<string, SourcePolicy> { [Runtime.Id] = RuntimePolicy }, new Clock());
            try { authority.Accept(Bytes(Initial), File.ReadAllBytes(Path.Combine(root, "fixture.cms"))); return 1; }
            catch (InvalidDataException) { return 0; }
        }
        var path = Path.Combine(root, value);
        try
        {
            switch (mode)
            {
                case "write": using (File.OpenWrite(path)) { } break;
                case "delete": File.Delete(path); break;
                case "rename": File.Move(path, path + ".moved"); break;
                case "replace": File.Move(Path.Combine(root, "replacement"), path, true); break;
                case "ancestor": Directory.Move(root, root + "-moved"); break;
                default: return 1;
            }
            return 1;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 5) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }
    private static void LaunchTrustProbe(string root, string mode, string value)
    {
        var start = new ProcessStartInfo(Path.ChangeExtension(typeof(Tests).Assembly.Location, ".exe")) { UseShellExecute = false };
        foreach (var arg in new[] { "--trust-probe", root, mode, value }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!; if (!child.WaitForExit(15000)) { child.Kill(); throw new TimeoutException(); } Require(child.ExitCode == 0);
    }
    private static CommittedArtifact Commit(TrustFixture fixture, Artifact artifact) => Manager(fixture.Disk).ReconcileAsync(artifact).GetAwaiter().GetResult();
    private static VerifiedReadLease Open(VerifiedReader reader, ApprovedTarget target, Guid operation, ArtifactUse use = ArtifactUse.InspectBytes, CancellationToken token = default) =>
        reader.OpenAsync(target, operation, use, token).GetAwaiter().GetResult();
    private static void LeaseCases(Action<string, Action<TrustFixture>> test)
    {
        test("T12 only a current issued target and matching committed operation give bounded reads", fixture =>
        {
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var reader = new VerifiedReader(auth, new JsonDiagnostics(fixture.Disk.Output));
            Reject(() => Open(reader, target, Guid.NewGuid())); var commit = Commit(fixture, target.Artifact);
            using (var lease = Open(reader, target, commit.Operation))
            { var bytes = new byte[8]; Require(lease.Read(bytes) == 3 && bytes[..3].SequenceEqual("abc"u8.ToArray()) && lease.Read(bytes) == 0); }
            Reject(() => Open(reader, target, Guid.NewGuid())); Reject(() => Open(reader, fixture.Accept(fixture.Authority()), commit.Operation));
            var fabricated = new ApprovedTarget(auth, Runtime with { Policy = RuntimePolicy with { MayRedistribute = true } }, Initial, Digest(Bytes(Initial)));
            Reject(() => Open(reader, fabricated, commit.Operation));
            fixture.Accept(auth, Initial with { Sequence = 2 }); Reject(() => Open(reader, target, commit.Operation));
            var current = fixture.Accept(auth, Initial with { Sequence = 2 }); fixture.Time.Now = Initial.Expires; Reject(() => Open(reader, current, commit.Operation));
        });
        test("T13 tampering, equal-byte substitution, missing receipt, hard link and reparse paths denied", fixture =>
        {
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var commit = Commit(fixture, target.Artifact); var path = commit.Path;
            var reader = new VerifiedReader(auth, new JsonDiagnostics(fixture.Disk.Output)); void Deny() => Reject(() => Open(reader, target, commit.Operation));
            File.WriteAllText(path, "abd"); Deny(); File.WriteAllText(path, "abc");
            Require(CreateHardLinkW(path + ".link", path, IntPtr.Zero)); Deny(); File.Delete(path + ".link");
            File.Move(path, path + ".original"); File.WriteAllText(path, "abc"); Deny(); File.Delete(path);
            var outside = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(Path.Combine(outside.FullName, "sentinel"), "user");
                void Junction(string link, string destination)
                {
                    using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c mklink /J \"{link}\" \"{destination}\"") { UseShellExecute = false, RedirectStandardOutput = true })!;
                    process.WaitForExit(); Require(process.ExitCode == 0);
                }
                Junction(path, outside.FullName); try { try { Open(reader, target, commit.Operation); throw new InvalidOperationException(); } catch (IOException) { } catch (InvalidDataException) { } } finally { Directory.Delete(path); }
                var root = fixture.Disk.Directory.FullName; var moved = root + "-original"; Directory.Move(root, moved);
                try { Junction(root, outside.FullName); try { Open(reader, target, commit.Operation); throw new InvalidOperationException(); } catch (IOException) { } finally { Directory.Delete(root); } }
                finally { Directory.Move(moved, root); }
                Require(File.ReadAllText(Path.Combine(outside.FullName, "sentinel")) == "user");
            }
            finally { outside.Delete(true); }
            File.Move(path + ".original", path); File.Delete(path + ":hermes-transaction"); Deny();
        });
        test("T14 incompatible writers and subprocess write/delete/rename/replace/ancestor moves denied", fixture =>
        {
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var commit = Commit(fixture, target.Artifact); var reader = new VerifiedReader(auth, new JsonDiagnostics(fixture.Disk.Output));
            using (File.Open(commit.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            { try { Open(reader, target, commit.Operation); throw new InvalidOperationException(); } catch (IOException) { } }
            var root = fixture.Disk.Directory.FullName; File.WriteAllText(Path.Combine(root, "replacement"), "xyz");
            using (var lease = Open(reader, target, commit.Operation))
            {
                var bytes = new byte[3]; Require(lease.Read(bytes.AsSpan(0, 1)) == 1);
                foreach (var mode in new[] { "write", "delete", "rename", "replace", "ancestor" }) LaunchTrustProbe(root, mode, Path.GetFileName(commit.Path));
                Require(lease.Read(bytes.AsSpan(1)) == 2 && bytes.SequenceEqual("abc"u8.ToArray()));
            }
            File.WriteAllText(commit.Path, "xyz"); Reject(() => Open(reader, target, commit.Operation));
        });
        test("T15 cancellation during actual hashing and inspection releases handles", fixture =>
        {
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var commit = Commit(fixture, target.Artifact); var log = new JsonDiagnostics(fixture.Disk.Output);
            using var cancel = new CancellationTokenSource(); var reader = new VerifiedReader(auth, log) { AfterHashChunk = cancel.Cancel };
            try { Open(reader, target, commit.Operation, token: cancel.Token); throw new InvalidOperationException(); } catch (OperationCanceledException) { }
            using (File.OpenWrite(commit.Path)) { }
            reader = new VerifiedReader(auth, log); using var lifetime = new CancellationTokenSource();
            using var first = Open(reader, target, commit.Operation, token: lifetime.Token); var second = Open(reader, target, commit.Operation);
            lifetime.Cancel(); try { first.Read(new byte[1]); throw new InvalidOperationException(); } catch (OperationCanceledException) { }
            try { using (second) { Require(second.Read(new byte[1]) == 1); throw new EndOfStreamException("seeded-payload"); } } catch (EndOfStreamException) { }
            try { second.Read(new byte[1]); throw new InvalidOperationException(); } catch (ObjectDisposedException) { }
            using (File.OpenWrite(commit.Path)) { } var output = fixture.Disk.Output.ToString(); Require(!output.Contains("seeded") && !output.Contains(commit.Path) && !output.Contains("https:"));
        });
        test("T16 execution extraction and installation refused for archive-named fixture", fixture =>
        {
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var commit = Commit(fixture, target.Artifact); var reader = new VerifiedReader(auth, new JsonDiagnostics(fixture.Disk.Output));
            foreach (var use in new[] { ArtifactUse.Execute, ArtifactUse.Extract, ArtifactUse.Install, (ArtifactUse)42 })
                try { Open(reader, target, commit.Operation, use); throw new InvalidOperationException(); } catch (NotSupportedException) { }
            Require(fixture.Disk.Directory.GetFiles().Length == 3);
        });
        test("signed digest cannot authorize a different committed artifact", fixture =>
        {
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var commit = Commit(fixture, target.Artifact);
            var wrong = fixture.Accept(auth, Initial with { Sequence = 2, Targets = [Runtime with { Generation = 2, Digest = new string('0', 64) }] });
            Reject(() => Open(new VerifiedReader(auth, new JsonDiagnostics(fixture.Disk.Output)), wrong, commit.Operation)); Require(File.ReadAllText(commit.Path) == "abc");
        });
        test("signed model LFS pointer rejected even when its own hash matches", fixture =>
        {
            var pointer = "version https://git-lfs.github.com/spec/v1\noid sha256:fixture"u8.ToArray(); var policy = RuntimePolicy with { Kind = "model", License = "fixture", Revision = new string('a', 40), Repository = "org/model", Member = "model.bin" };
            fixture.Catalog[Runtime.Id] = policy; fixture.Bootstrap = Initial with { Targets = [Runtime with { Policy = policy, Version = policy.Revision, Digest = Digest(pointer), Size = pointer.Length }] };
            fixture.Disk.Respond = _ => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(pointer) };
            var auth = fixture.Authority(); var target = fixture.Accept(auth); var commit = Commit(fixture, target.Artifact);
            Reject(() => Open(new VerifiedReader(auth, new JsonDiagnostics(fixture.Disk.Output)), target, commit.Operation));
        });
    }
}