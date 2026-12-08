using System.Security.Cryptography;

namespace HermesOvms.Configuration;

public sealed record StockProfileSnapshot(string Home, IReadOnlyDictionary<string, string> Entries);

public sealed record StockProfileDrift(string Home, IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string> Changed)
{
    public bool Preserved => Added.Count == 0 && Removed.Count == 0 && Changed.Count == 0;
}

// Read-only observation of a stock Hermes profile; it never writes, and file contents are reduced to SHA-256 digests.
public static class StockProfile
{
    private const long MaximumHashedBytes = 8L << 20;
    private static readonly string[] TopLevelFiles = ["config.yaml", ".env", ".hermes-ovms-ownership-v1.json"];

    public static IReadOnlyList<string> CandidateHomes(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var found = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!found.Contains(full, StringComparer.OrdinalIgnoreCase)) found.Add(full);
        }
        Add(environment("HERMES_HOME"));
        if (environment("LOCALAPPDATA") is { Length: > 0 } local) Add(Path.Combine(local, "hermes"));
        if (environment("USERPROFILE") is { Length: > 0 } profile) Add(Path.Combine(profile, ".hermes"));
        return found;
    }

    // The isolated home must not be, contain or live inside any stock home, or a preview write could reach a stock profile.
    public static void RequireIsolated(string isolatedHome, IEnumerable<string> stockHomes)
    {
        if (string.IsNullOrWhiteSpace(isolatedHome) || !Path.IsPathFullyQualified(isolatedHome))
            throw new InvalidOperationException("Isolated home must be an absolute path.");
        var isolated = Normalize(isolatedHome);
        foreach (var stock in stockHomes.Select(Normalize))
            if (Contains(isolated, stock) || Contains(stock, isolated))
                throw new InvalidOperationException("Isolated home overlaps a stock Hermes home.");
    }

    public static StockProfileSnapshot Capture(string home)
    {
        var root = Path.GetFullPath(home);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(root)) return new(root, entries);
        foreach (var name in TopLevelFiles) Track(entries, root, name);
        Track(entries, root, "plugins", directoryListing: true);
        var profiles = Path.Combine(root, "profiles");
        if (Directory.Exists(profiles) && !IsReparse(profiles))
        {
            foreach (var directory in Directory.EnumerateDirectories(profiles).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (IsReparse(directory)) continue;
                var relative = "profiles/" + Path.GetFileName(directory);
                foreach (var name in new[] { "config.yaml", ".env" }) Track(entries, root, relative + "/" + name);
                Track(entries, root, relative + "/plugins", directoryListing: true);
            }
        }
        return new(root, entries);
    }

    public static StockProfileDrift Compare(StockProfileSnapshot before, StockProfileSnapshot after)
    {
        if (!string.Equals(before.Home, after.Home, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Snapshots describe different homes.");
        var added = after.Entries.Keys.Except(before.Entries.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var removed = before.Entries.Keys.Except(after.Entries.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var changed = before.Entries.Where(pair => after.Entries.TryGetValue(pair.Key, out var next) && next != pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        return new(before.Home, added, removed, changed);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Contains(string parent, string child) =>
        child.Equals(parent, StringComparison.OrdinalIgnoreCase) || child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static void Track(Dictionary<string, string> entries, string root, string relative, bool directoryListing = false)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (directoryListing)
            {
                if (!Directory.Exists(path)) return;
                if (IsReparse(path)) { entries[relative] = "reparse"; return; }
                // Names only: the stock profile may legitimately hold plugin content that this observer must not read.
                entries[relative] = "dir:" + string.Join('|', Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
                return;
            }
            if (!File.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { entries[relative] = "reparse"; return; }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            entries[relative] = stream.Length > MaximumHashedBytes ? "oversize:" + stream.Length : Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // An unreadable entry is recorded as such so a later readable state still reports as drift.
            entries[relative] = "unreadable";
        }
    }
}
