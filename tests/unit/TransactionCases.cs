using System.Runtime.Versioning;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HermesOvms.Installer;

internal static partial class Tests
{
    [SupportedOSPlatform("windows")]
    private static int TransactionProbe(string root, string point, string phase)
    {
        var log = new JsonDiagnostics(TextWriter.Null);
        using var downloader = new ArtifactDownloader(1024, TimeSpan.FromSeconds(10), log, transport: new Responses(_ => Body()));
        var manager = new InstallationTransaction(root, downloader, log, (boundary, state) =>
        {
            if (boundary.ToString() == point && state.ToString() == phase) Environment.Exit(73);
        });
        try { manager.ReconcileAsync(Sample).GetAwaiter().GetResult(); return 0; }
        catch (TransactionBusyException) { return 24; }
        catch { return 1; }
    }

    private static int Child(string root, string point, string phase)
    {
        var start = new ProcessStartInfo(Path.ChangeExtension(typeof(Tests).Assembly.Location, ".exe")) { UseShellExecute = false };
        foreach (var argument in new[] { "--transaction-probe", root, point, phase }) start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        if (!child.WaitForExit(15000)) { child.Kill(); child.WaitForExit(); throw new TimeoutException(); }
        return child.ExitCode;
    }

    [SupportedOSPlatform("windows")]
    private static InstallationTransaction Manager(StageFixture fixture, Action<TransactionBoundary, OperationPhase>? fault = null) =>
        new(fixture.Directory.FullName, fixture.Downloader, new JsonDiagnostics(fixture.Output), fault);
    private static string Journal(string root) => Path.Combine(root, "transaction-fixture.json");
    private static JsonNode State(string root) => JsonNode.Parse(File.ReadAllText(Journal(root)))!["Record"]!;

    [SupportedOSPlatform("windows")]
    private static void TransactionCases()
    {
        Check("transaction commits verified NTFS file and persisted state", () =>
        {
            using var fixture = new StageFixture(TimeSpan.FromSeconds(10));
            var manager = new InstallationTransaction(fixture.Directory.FullName, fixture.Downloader, new JsonDiagnostics(fixture.Output));
            var committed = manager.ReconcileAsync(Sample).GetAwaiter().GetResult();
            var state = JsonNode.Parse(File.ReadAllText(Path.Combine(fixture.Directory.FullName, "transaction-fixture.json")))!["Record"]!;
            Require(state["Phase"]!.GetValue<string>() == "Committed" && state["Operation"]!.GetValue<Guid>() == committed.Operation && File.ReadAllText(committed.Path) == "abc");
        });
        static void Case(string name, Func<StageFixture, Task> test) => Check(name, () =>
        {
            using var fixture = new StageFixture(TimeSpan.FromSeconds(10));
            var userData = Path.Combine(fixture.Directory.FullName, "existing-user-data.bin");
            byte[] original = [0, 255, 17, 81, 0]; File.WriteAllBytes(userData, original);
            try { test(fixture).GetAwaiter().GetResult(); }
            finally { Require(File.ReadAllBytes(userData).SequenceEqual(original)); }
        });
        Case("journal publication into a recently retired name keeps full handle identity", fixture =>
        {
            foreach(var legacy in new[]{true,false})
            {
                var path=Path.Combine(fixture.Directory.FullName,legacy?"legacy.json":"published.json");
                File.WriteAllText(path,"retired"); var retired=File.GetCreationTimeUtc(path).ToFileTimeUtc().ToString("X16"); File.Delete(path);
                Thread.Sleep(30);
                var pending=path+".next"; var operation=Guid.NewGuid(); var role="journal-fixture";
                var record=new OperationRecord(1,operation,Sample.Id,Sample.Version,Sample.Sha256.ToLowerInvariant(),Sample.SizeBytes,
                    OperationJournal.Destination(Sample.Id,Sample.Sha256.ToLowerInvariant()),OperationPhase.Planned,null);
                string before;
                using(var file=new FileStream(pending,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                {
                    before=TransactionFiles.MarkNew(file,operation,role); file.Write(OperationJournal.Encode(record)); file.Flush(true);
                }
                if(legacy) File.Move(pending,path); else TransactionFiles.Publish(pending,path,operation,role,before,false);
                using var observed=File.OpenRead(path); var after=TransactionFiles.Identity(observed.SafeFileHandle);
                Console.WriteLine($"journal {(legacy?"rename":"link")}: retired={retired} before={before} after={after} bytes={observed.Length}");
                Require(before[..24]==after[..24] && OperationJournal.Read(observed,Sample)==record);
                if(legacy) Require(before==after || after[24..]==retired); else { Require(before==after); TransactionFiles.RequireOwner(observed,operation,role,before); }
            }
            return Task.CompletedTask;
        });
        foreach (var (point, phase) in new[]{("AfterJournalLink","Planned"),("AfterJournalLink","Downloading"),("AfterJournalLink","Committed"),("AfterPayloadLink","Verified")})
        Case($"owned publication pair resumes after process exit: {point} {phase}", async fixture =>
        {
            var root=fixture.Directory.FullName;
            Require(Child(root,point,phase)==73);
            var operation=State(root)["Operation"]!.GetValue<Guid>();
            var result=await Manager(fixture).ReconcileAsync(Sample);
            Require(result.Operation==operation && await Manager(fixture).ReconcileAsync(Sample)==result &&
                !File.Exists(Journal(root)+".next") && fixture.Directory.GetFiles("*.part").Length==0);
        });
        foreach (var change in new[]{"creation time","file index","operation","zero verified partial","truncated verified partial"})
        Case("preserve conflicting receipt or content: "+change, async fixture =>
        {
            var root=fixture.Directory.FullName;
            Require(Child(root,"AfterJournalPublish","Verified")==73);
            var path=fixture.Directory.GetFiles("*.part").Single().FullName;
            if(change is "zero verified partial" or "truncated verified partial") File.WriteAllBytes(path,change=="zero verified partial"?[]:[97]);
            else
            {
                var journal=Journal(root);
                if(change=="creation time") File.SetCreationTimeUtc(journal,File.GetCreationTimeUtc(journal).AddSeconds(-1));
                if(change=="file index")
                {
                    var stamp=File.GetCreationTimeUtc(journal); var bytes=File.ReadAllBytes(journal); var ads=File.ReadAllBytes(journal+":hermes-transaction");
                    File.Move(journal,journal+".retained"); File.WriteAllBytes(journal,bytes); File.WriteAllBytes(journal+":hermes-transaction",ads);
                    File.SetCreationTimeUtc(journal,stamp);
                }
                if(change=="operation")
                {
                    var receiptPath=journal+":hermes-transaction"; var receipt=File.ReadAllText(receiptPath);
                    File.WriteAllText(receiptPath,receipt.Replace(State(root)["Operation"]!.GetValue<Guid>().ToString("N"),Guid.NewGuid().ToString("N")));
                }
            }
            var before=File.ReadAllBytes(path);
            await Fails<InvalidDataException>(()=>Manager(fixture).ReconcileAsync(Sample));
            Require(before.SequenceEqual(File.ReadAllBytes(path)) && !File.Exists(fixture.Final));
        });
        Case("repeat commit revalidates without another download or snapshot", async fixture =>
        {
            var first = await Manager(fixture).ReconcileAsync(Sample);
            var before = File.ReadAllBytes(Journal(fixture.Directory.FullName));
            Require(await Manager(fixture).ReconcileAsync(Sample) == first && fixture.Transport.Count == 1 && File.ReadAllBytes(Journal(fixture.Directory.FullName)).SequenceEqual(before));
        });
        Case("process exits before staging; verified temp resumes without HTTP", async fixture =>
        {
            var root = fixture.Directory.FullName;
            Require(Child(root, "AfterJournalPublish", "Verified") == 73 && !File.Exists(fixture.Final));
            Require(State(root)["Phase"]!.ToString() == "Verified" && fixture.Directory.GetFiles("*.part").Length == 1);
            await Manager(fixture).ReconcileAsync(Sample);
            Require(State(root)["Phase"]!.ToString() == "Committed" && fixture.Transport.Count == 0);
        });
        Case("process exits after rename; verified journal reconciles staged identity", async fixture =>
        {
            var root = fixture.Directory.FullName;
            Require(Child(root, "AfterRename", "Verified") == 73 && File.Exists(fixture.Final) && State(root)["Phase"]!.ToString() == "Verified");
            var result = await Manager(fixture).ReconcileAsync(Sample);
            Require(File.ReadAllText(result.Path) == "abc" && fixture.Transport.Count == 0 && State(root)["Phase"]!.ToString() == "Committed");
        });
        Case("process exits mid-commit write; torn pending is never success", async fixture =>
        {
            var root = fixture.Directory.FullName;
            Require(Child(root, "DuringJournalWrite", "Committed") == 73 && State(root)["Phase"]!.ToString() == "Staged");
            Require(File.Exists(Journal(root) + ".next"));
            await Manager(fixture).ReconcileAsync(Sample);
            Require(!File.Exists(Journal(root) + ".next") && State(root)["Phase"]!.ToString() == "Committed" && fixture.Transport.Count == 0);
        });
        Case("truncated current journal is preserved and blocks recovery", async fixture =>
        {
            await Manager(fixture).ReconcileAsync(Sample);
            var path = Journal(fixture.Directory.FullName); File.WriteAllText(path, "{\"Record\":");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(File.ReadAllText(path) == "{\"Record\":" && File.ReadAllText(fixture.Final) == "abc");
        });
        Case("torn initial journal has no authority and requires intervention", async fixture =>
        {
            var root = fixture.Directory.FullName; var current = Journal(root);
            Require(Child(root, "DuringJournalWrite", "Planned") == 73 && !File.Exists(current));
            var pending = File.ReadAllBytes(current + ".next");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(pending.SequenceEqual(File.ReadAllBytes(current + ".next")) && !File.Exists(current) && !File.Exists(fixture.Final) && fixture.Transport.Count == 0);
        });
        Case("unowned pending snapshot at reserved name remains unchanged", async fixture =>
        {
            await Manager(fixture).ReconcileAsync(Sample);
            var current = Journal(fixture.Directory.FullName); var before = File.ReadAllBytes(current);
            File.WriteAllText(current + ".next", "private-notes");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(File.ReadAllText(current + ".next") == "private-notes" && before.SequenceEqual(File.ReadAllBytes(current)));
        });
        Case("unsupported schema rejected", async fixture =>
        {
            await Manager(fixture).ReconcileAsync(Sample);
            var path = Journal(fixture.Directory.FullName); var document = JsonNode.Parse(File.ReadAllText(path))!;
            document["Record"]!["Schema"] = 2; File.WriteAllText(path, document.ToJsonString());
            var error = await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(error.Message.Contains("schema"));
        });
        Case("matching unowned destination not adopted", async fixture =>
        {
            File.WriteAllText(fixture.Final, "abc");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(File.ReadAllText(fixture.Final) == "abc" && State(fixture.Directory.FullName)["Phase"]!.ToString() == "RecoveryRequired" && fixture.Transport.Count == 0);
        });
        Case("modified committed file invalidates success without replacement", async fixture =>
        {
            var result = await Manager(fixture).ReconcileAsync(Sample); File.WriteAllText(result.Path, "abd");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(State(fixture.Directory.FullName)["Phase"]!.ToString() == "RecoveryRequired" && File.ReadAllText(result.Path) == "abd");
        });
        Case("expected digest must equal persisted digest", async fixture =>
        {
            await Manager(fixture).ReconcileAsync(Sample);
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample with { Sha256 = new string('0', 64) }));
            Require(fixture.Transport.Count == 1 && File.ReadAllText(fixture.Final) == "abc");
        });
        Case("cancelled operation releases mutex and restarts same operation", async fixture =>
        {
            using var cancel = new CancellationTokenSource();
            fixture.Respond = _ => StreamBody((read, token) =>
            {
                if (read == 1) return Task.FromResult("a"u8.ToArray());
                cancel.Cancel(); token.ThrowIfCancellationRequested(); return Task.FromResult(Array.Empty<byte>());
            });
            await Fails<OperationCanceledException>(() => Manager(fixture).ReconcileAsync(Sample, cancel.Token));
            var record = State(fixture.Directory.FullName); Require(record["Phase"]!.ToString() == "Cancelled" && !File.Exists(fixture.Final));
            fixture.Respond = _ => Body();
            Require((await Manager(fixture).ReconcileAsync(Sample)).Operation == record["Operation"]!.GetValue<Guid>());
        });
        Case("second manager process cannot change locked state", async fixture =>
        {
            var root = fixture.Directory.FullName; bool contended = false;
            await Manager(fixture, (point, phase) =>
            {
                if (point != TransactionBoundary.AfterJournalPublish || phase != OperationPhase.Planned) return;
                var before = File.ReadAllBytes(Journal(root));
                Require(Child(root, "none", "none") == 24 && before.SequenceEqual(File.ReadAllBytes(Journal(root)))); contended = true;
            }).ReconcileAsync(Sample);
            Require(contended && Child(root, "none", "none") == 0);
        });
        Case("cleanup targets only recorded owned temporary file", async fixture =>
        {
            var root = fixture.Directory.FullName; Require(Child(root, "AfterJournalPublish", "Downloading") == 73);
            var owned = fixture.Directory.GetFiles("*.part").Single().FullName;
            var unknown = Path.Combine(root, "transaction-00000000000000000000000000000000.part"); File.WriteAllText(unknown, "foreign");
            await Manager(fixture).ReconcileAsync(Sample);
            Require(!File.Exists(owned) && File.ReadAllText(unknown) == "foreign");
        });
        Case("substituted temporary file at recorded path not deleted", async fixture =>
        {
            var root = fixture.Directory.FullName; Require(Child(root, "AfterJournalPublish", "Downloading") == 73);
            var path = fixture.Directory.GetFiles("*.part").Single().FullName;
            File.Move(path, path + ".original"); File.WriteAllText(path, "private");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(File.ReadAllText(path) == "private" && !File.Exists(fixture.Final));
        });
        Case("repeated restart preserves single committed operation", async fixture =>
        {
            var root = fixture.Directory.FullName; Require(Child(root, "AfterJournalPublish", "Staged") == 73);
            var original = State(root)["Operation"]!.GetValue<Guid>();
            for (int attempt = 0; attempt < 3; attempt++) Require((await Manager(fixture).ReconcileAsync(Sample)).Operation == original);
            Require(fixture.Directory.GetFiles("*.json").Length == 1 && fixture.Directory.GetFiles("*.blob").Length == 1 && fixture.Transport.Count == 0);
        });
        Case("failed recovery diagnostics and journal exclude seeded secrets", async fixture =>
        {
            var root = fixture.Directory.FullName; File.WriteAllText(fixture.Final, "seeded-private-transcript");
            await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(fixture.Output.ToString().Trim() == "{\"eventId\":\"TransactionOwnershipConflict\",\"success\":false,\"category\":\"invalid_data\"}" + Environment.NewLine +
                "{\"eventId\":\"TransactionStopped\",\"success\":false,\"category\":\"invalid_data\"}");
            var data = File.ReadAllText(Journal(root));
            Require(!data.Contains(root) && !data.Contains("seeded") && !data.Contains("https") && !data.Contains("transcript"));
        });
        Case("malicious destination with recomputed checksum cannot escape root", async fixture =>
        {
            var outside = Directory.CreateTempSubdirectory();
            try
            {
                var target = Path.Combine(outside.FullName, "user.bin"); byte[] original = [7, 0, 255]; File.WriteAllBytes(target, original);
                await Manager(fixture).ReconcileAsync(Sample);
                var path = Journal(fixture.Directory.FullName); var doc = JsonNode.Parse(File.ReadAllText(path))!;
                doc["Record"]!["Destination"] = target;
                doc["Checksum"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(doc["Record"]!.ToJsonString())));
                File.WriteAllText(path, doc.ToJsonString());
                await Fails<InvalidDataException>(() => Manager(fixture).ReconcileAsync(Sample));
                Require(File.ReadAllBytes(target).SequenceEqual(original));
            }
            finally { outside.Delete(true); }
        });
        Case("failed transfer preserves user bytes and recovers after retry", async fixture =>
        {
            fixture.Respond = _ => new(System.Net.HttpStatusCode.NotFound);
            await Fails<HttpRequestException>(() => Manager(fixture).ReconcileAsync(Sample));
            Require(State(fixture.Directory.FullName)["Phase"]!.ToString() == "Failed" && !File.Exists(fixture.Final));
            fixture.Respond = _ => Body(); await Manager(fixture).ReconcileAsync(Sample);
        });
        Case("transaction keeps ZIP fixture opaque across commit and recovery", async fixture =>
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("fixture.cmd"); entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var content = entry.Open(); content.Write("@echo off\r\necho ran > executed.marker\r\n"u8);
            }
            var bytes = memory.ToArray();
            var artifact = Sample with { Url = new Uri("https://example.invalid/setup.zip"), SizeBytes = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
            fixture.Respond = _ => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            var result = await Manager(fixture).ReconcileAsync(artifact);
            Require(await Manager(fixture).ReconcileAsync(artifact) == result && Path.GetExtension(result.Path) == ".blob" && File.ReadAllBytes(result.Path).SequenceEqual(bytes) && fixture.Directory.GetFileSystemInfos().Length == 3);
        });
    }
}