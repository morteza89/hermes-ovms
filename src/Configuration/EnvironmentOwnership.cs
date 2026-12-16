using System.Text;
using System.Text.RegularExpressions;

namespace HermesOvms.Configuration;

internal sealed class EnvironmentOwnership
{
    public string? Before { get; set; }
    public string After { get; set; } = "";
    public string? Identity { get; set; }
    public Dictionary<string, OwnedValue> Values { get; set; } = [];
    internal static readonly string[] Keys = ["HERMES_OVMS_API_KEY", "HERMES_OVMS_BASE_URL"];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static MatchCollection Lines(string text, string key) =>
        Regex.Matches(text, @"(?m)^(?:\uFEFF)?(?:export[ \t]+)?" + key + @"[ \t]*=[^\r\n]*(?:\r\n|\n|\r|$)");

    internal byte[] Register(byte[]? current)
    {
        var text = current == null ? "" : Utf8.GetString(current);
        foreach (var key in Keys)
        {
            var matches = Lines(text, key);
            if (matches.Count > 1) throw new IOException("Ambiguous environment setting: " + key);
            var before = matches.Count == 0 ? null : matches[0].Value;
            if (Values.TryGetValue(key, out var owned) && before != owned.After)
                throw new IOException("User changed owned environment setting: " + key);
            var value = key == Keys[0] ? "no-key-required" : "http://127.0.0.1:18082/v1";
            var ending = before?.EndsWith("\r\n") == true || text.Contains("\r\n") ? "\r\n" : "\n";
            var after = (before?.StartsWith('\uFEFF') == true ? "\uFEFF" : "") + key + "=" + value + ending;
            if (before == after) continue; // An identical unmanaged value is not ours.
            if (before == null)
            {
                if (text.Length > 0 && !text.EndsWith('\n') && !text.EndsWith('\r'))
                    throw new IOException("Environment file needs a final newline before registration.");
                text += after;
            }
            else text = text.Remove(matches[0].Index, matches[0].Length).Insert(matches[0].Index, after);
            Values[key] = new(owned?.Before ?? before, after);
        }
        return Utf8.GetBytes(text);
    }

    internal byte[]? Restore(byte[] current, List<string> notes)
    {
        if (Convert.ToBase64String(current) == After)
            return Before == null ? null : Convert.FromBase64String(Before);
        var text = Utf8.GetString(current);
        foreach (var (key, owned) in Values)
        {
            var matches = Lines(text, key);
            if (matches.Count == 1 && matches[0].Value == owned.After)
                text = text.Remove(matches[0].Index, matches[0].Length).Insert(matches[0].Index, owned.Before ?? "");
            else notes.Add("Preserved user environment edit: " + key);
        }
        return Utf8.GetBytes(text);
    }
}
