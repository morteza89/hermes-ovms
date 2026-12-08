using System.Security.Cryptography;
using System.Text.Json;

namespace HermesOvms.Installer;

internal sealed class ReleaseGuard : IDisposable
{
    // Windows mutexes are recursive per thread, so without this a nested acquire during removal would silently succeed.
    [ThreadStatic] private static HashSet<string>? removing;
    internal PrivateStageDirectory Directory { get; }
    private readonly Mutex mutex;
    private readonly string? exclusiveName;
    internal ReleaseGuard(string root, bool exclusive = false)
    {
        Directory = new(root);
        try
        {
            var name = Name(Directory.RootIdentity);
            RejectReentry(name);
            mutex = new(false, name);
            try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new TransactionBusyException(); }
            catch (AbandonedMutexException) { }
            catch { mutex.Dispose(); throw; }
            if (exclusive) { (removing ??= new(StringComparer.Ordinal)).Add(name); exclusiveName = name; }
        }
        catch { Directory.Dispose(); throw; }
    }
    internal static string Name(string rootIdentity) => @"Global\HermesOvms-transaction-" + rootIdentity;
    internal static void RejectReentry(string name) { if (removing?.Contains(name) == true) throw new TransactionBusyException(); }
    public void Dispose() { if (exclusiveName != null) removing!.Remove(exclusiveName); mutex.ReleaseMutex(); mutex.Dispose(); Directory.Dispose(); }
}

internal sealed class ReleaseFloor(string root, string name)
{
    internal sealed record Entry(string Kind, string Version, long Generation, string Fingerprint);
    internal sealed record State(int Schema, string Audience, long Sequence, string Digest, Dictionary<string, Entry> Entries);
    private sealed record Envelope(State State, string Checksum);
    private string Pathname => Path.Combine(root, name + ".json");
    internal static string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, ReleaseAuthority.Json)));
    internal State? Read()
    {
        if (!TransactionFiles.Present(Pathname)) return null;
        using var file = File.OpenRead(Pathname); TransactionFiles.RequireOwner(file, Guid.Empty, name);
        if (file.Length is < 1 or > 262144) throw ReleaseAuthority.Invalid();
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(file, ReleaseAuthority.Json);
            if (envelope?.State is not { Schema: 1, Sequence: > 0 } state || state.Audience != name || envelope.Checksum != Fingerprint(state)) throw ReleaseAuthority.Invalid();
            return state;
        }
        catch (JsonException) { throw ReleaseAuthority.Invalid(); }
    }
    internal void Advance(ReleaseDocument doc, string digest, string bootstrap, Action? fault)
    {
        var pending = Pathname + ".next";
        var prior = Read();
        if (TransactionFiles.Present(pending))
        {
            if (prior == null) throw ReleaseAuthority.Invalid();
            TransactionFiles.DeleteOwned(pending, Guid.Empty, name);
        }
        if (prior == null ? !digest.Equals(bootstrap, StringComparison.OrdinalIgnoreCase) : doc.Sequence < prior.Sequence) throw ReleaseAuthority.Invalid();
        if (prior?.Sequence == doc.Sequence) { if (digest != prior.Digest) throw ReleaseAuthority.Invalid(); return; }
        var entries = new Dictionary<string, Entry>(prior?.Entries ?? new(), StringComparer.OrdinalIgnoreCase);
        foreach (var target in doc.Targets)
        {
            var next = new Entry(target.Policy.Kind, target.Version, target.Generation, Fingerprint(target));
            if (entries.TryGetValue(target.Id, out var old) && (next.Kind != old.Kind || next.Generation < old.Generation ||
                (next.Generation == old.Generation && next != old) || (next.Kind == "model" ? next.Version != old.Version : Version.Parse(next.Version) < Version.Parse(old.Version)))) throw ReleaseAuthority.Invalid();
            entries[target.Id] = next;
        }
        var state = new State(1, name, doc.Sequence, digest, entries);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(state, Fingerprint(state)), ReleaseAuthority.Json);
        if (bytes.Length > 262144) throw ReleaseAuthority.Invalid();
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        { TransactionFiles.MarkNew(file, Guid.Empty, name); file.Write(bytes); file.Flush(true); }
        fault?.Invoke(); File.Move(pending, Pathname, overwrite: prior != null);
    }
}