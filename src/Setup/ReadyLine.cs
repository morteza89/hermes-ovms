using System.Globalization;
using System.Text.RegularExpressions;

namespace HermesOvms.Setup;

internal sealed record ReadyEvidence(string Service, Uri BaseUrl, string ModelAlias, long Milliseconds, int Pid, DateTime StartedUtc, string Image);

// Parses the "READY <endpoint> in N ms; PID p, created t, image i; OVMS ..." line printed by `run-llm`/`run-whisper`.
internal static class ReadyLine
{
    private static readonly Regex Pattern = new(
        @"^READY EndpointGeneration \{ Generation = [0-9a-fA-F-]{36}, Service = (?<service>[A-Za-z]+), BaseUrl = (?<url>\S+), ModelAlias = (?<alias>\S+) \} in (?<ms>\d+) ms; PID (?<pid>\d+), created (?<created>\S+), image (?<image>.+?); OVMS ",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));

    // Runner lines arrive as "OUT  <text>"; the stream tag is not part of the child's output.
    internal static ReadyEvidence? TryParse(string line)
    {
        var text = line.StartsWith("OUT  ", StringComparison.Ordinal) ? line[5..] : line;
        try
        {
            var match = Pattern.Match(text);
            if (!match.Success ||
                !Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var url) ||
                !int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
                !long.TryParse(match.Groups["ms"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) ||
                !DateTime.TryParse(match.Groups["created"].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
                return null;
            return new(match.Groups["service"].Value, url, match.Groups["alias"].Value, milliseconds, pid, created.ToUniversalTime(), match.Groups["image"].Value);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
