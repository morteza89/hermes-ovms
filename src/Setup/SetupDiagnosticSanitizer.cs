using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HermesOvms.Setup;

/// <summary>
/// Fail-closed sanitizer for child-process diagnostics shown in the UI or kept in results.
/// Anything uncertain is masked; masking is idempotent so already-sanitized lines can be re-sanitized.
/// </summary>
/// <remarks>
/// Runner integration (PreviewProcessRunner):
/// <code>
/// var stdout = new SanitizedLineBuffer(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets());  // one per stream
/// var stderr = new SanitizedLineBuffer(SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets());
/// process.OutputDataReceived += (_, e) =>
/// {
///     if (e.Data is null) { outputClosed.TrySetResult(true); return; }
///     var line = stdout.Add(e.Data);              // sanitize first, then retain (bounded queue)
///     progress.Report($"OUT  {line}");            // only ever report the sanitized line
/// };
/// // result: new PreviewProcessResult(..., stdout.ToArray(), stderr.ToArray())
/// </code>
/// Use a separate sanitizer per stream (private-key block and "value on next line" state is per stream).
/// Limits: lines are cut to <see cref="SetupConstants.MaxDiagnosticLineLength"/> after masking, lines over
/// <see cref="MaxInputLineLength"/> are withheld, and <see cref="SanitizedLineBuffer"/> keeps only the newest
/// <see cref="SetupConstants.MaxRetainedDiagnosticLines"/> lines. <c>Process.OutputDataReceived</c> still buffers a full line
/// before raising the event; for a hard memory bound the runner should read the streams with a bounded reader instead.
/// The UI log should also cap its own length and never display raw (unsanitized) child output or full local paths.
/// </remarks>
internal sealed class SetupDiagnosticSanitizer
{
    internal const string Redacted = "[REDACTED]";
    internal const string RedactedPrivateKey = "[REDACTED PRIVATE KEY]";
    internal const int MaxInputLineLength = 128 * 1024;

    private const int MinLineLengthLimit = 64;
    private const int TruncationReserve = 40;
    private const int MinEnvironmentSecretLength = 4;
    private const string LineBreakMarker = " \u23CE ";
    private const string SanitizerFailureLine = "[line withheld: sanitizer could not process it safely]";
    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private const string KeyChars = """A-Za-z0-9_.\-""";
    private const string KeyBoundary = """(?<![A-Za-z0-9_.\-])""";
    private const string Keywords = """token|secret|passw(?:or)?d|pwd|passphrase|api[_.\-]?key|access[_.\-]?key|private[_.\-]?key|credential|signature|cookie|bearer|jwt|oauth|session[_.\-]?id|(?<![A-Za-z])auth(?![A-Za-z])""";
    private const string KeyName = "[" + KeyChars + "]*?(?:" + Keywords + ")[" + KeyChars + "]*";
    private const string QuotedValue = """\\+["'].*?(?:\\+["']|\z)|"(?:[^"\\]|\\.)*(?:"|\z)|'(?:[^'\\]|\\.)*(?:'|\z)""";
    private const string Separator = """(?<q>\\*["']?)(?<sep>\s*(?:=>|[:=])\s*)""";
    private const string EndSeparator = """\\*["']?\s*(?:=>|[:=])\s*\z""";

    private static readonly Regex LineBreakRegex = new("""\r\n|[\r\n\u000B\u000C\u0085\u2028\u2029]""", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex QuoteOpenRegex = new("""^\\*["']""", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex SchemeRegex = new("""^(?<s>bearer|basic|digest|negotiate|ntlm|token|apikey)\s+""", Options, MatchTimeout);
    private static readonly Regex QuerySplitRegex = new("""(&amp;|\\u0026|[&;?#])""", Options, MatchTimeout);
    private static readonly Regex PlainWordRegex = new("""^[A-Za-z][a-z]+$""", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex SafeQueryValueRegex = new("""^[A-Za-z0-9._\-]{1,32}$""", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex EnvironmentNameRegex = new(Keywords, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex PrivateKeyRegex = new(
        """-----BEGIN [A-Z0-9 ]*PRIVATE KEY[A-Z ]*-----.*?(?:-----END [A-Z0-9 ]*PRIVATE KEY[A-Z ]*-----|\z)""",
        Options, MatchTimeout);

    private static readonly Regex HeaderRegex = new(
        KeyBoundary + """(?<key>[A-Za-z0-9_.\-]*?(?:authorization|(?:set-)?cookie))""" + Separator + "(?<value>" + QuotedValue + "|.+)",
        Options, MatchTimeout);

    private static readonly Regex KeyValueRegex = new(
        KeyBoundary + "(?<key>" + KeyName + ")" + Separator + "(?<value>" + QuotedValue + """|\S+)""",
        Options, MatchTimeout);

    private static readonly Regex FlagRegex = new(
        KeyBoundary + "(?<flag>--?" + KeyName + """)(?<sep>[ \t]+)(?<value>(?!-)(?:""" + QuotedValue + """|\S+))""",
        Options, MatchTimeout);

    private static readonly Regex EndsWithKeyRegex = new(
        KeyBoundary + "(?:(?:(?:proxy-)?authorization|" + KeyName + ")" + EndSeparator + "|--?" + KeyName + """\s*\z)""",
        Options, MatchTimeout);

    private static readonly Regex UrlRegex = new(
        """(?<![A-Za-z0-9+.\-])(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*:(?:\\?/){2})(?<rest>[^\s"'<>]+)""",
        Options, MatchTimeout);

    private static readonly Regex BearerRegex = new(
        """(?<![A-Za-z0-9_])(?<w>bearer)\s+(?!\[REDACTED\])\S+""",
        Options, MatchTimeout);

    private static readonly Regex BasicRegex = new(
        """(?<![A-Za-z0-9_])(?<w>basic)\s+(?!\[REDACTED\])(?<v>[A-Za-z0-9+/]{8,}={0,2})""",
        Options, MatchTimeout);

    private static readonly Regex CredentialShapeRegex = new(
        """(?<![A-Za-z0-9])(?:hf_[A-Za-z0-9]{16,}|sk-[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[abprs]-[A-Za-z0-9\-]{10,}|A[KS]IA[0-9A-Z]{16}|AIza[0-9A-Za-z_\-]{30,}|eyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]*)""",
        Options, MatchTimeout);

    private static readonly Regex LongTokenRegex = new(
        """(?<![A-Za-z0-9])[A-Za-z0-9]{32,}(?![A-Za-z0-9])""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex UserProfileRegex = new(
        """(?<root>[A-Za-z]:[\\/]+Users[\\/]+)(?<name>[^\\/\s"'<>|:*?]+)""",
        Options, MatchTimeout);

    private static readonly HashSet<string> SafeQueryParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "api-version", "limit", "offset", "page", "per_page", "format", "version", "revision", "stream", "lang"
    };

    private static readonly HashSet<string> IgnoredEnvironmentValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "null", "none"
    };

    private readonly object _gate = new();
    private readonly Regex? _knownSecretRegex;
    private readonly int _maxLineLength;
    private bool _inPrivateKeyBlock;
    private bool _maskNextLine;

    internal SetupDiagnosticSanitizer(
        IEnumerable<string?>? knownSecrets = null,
        int maxLineLength = SetupConstants.MaxDiagnosticLineLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineLength, MinLineLengthLimit);
        _maxLineLength = maxLineLength;
        _knownSecretRegex = BuildKnownSecretRegex(knownSecrets);
    }

    /// <summary>Creates a sanitizer that also masks values of secret-looking process environment variables.</summary>
    internal static SetupDiagnosticSanitizer CreateWithEnvironmentSecrets(
        IEnumerable<KeyValuePair<string, string?>>? environment = null,
        IEnumerable<string?>? additionalSecrets = null)
    {
        var secrets = new List<string?>();
        foreach (var variable in environment ?? ReadProcessEnvironment())
        {
            var value = variable.Value;
            if (value is null
                || value.Length < MinEnvironmentSecretLength
                || IgnoredEnvironmentValues.Contains(value.Trim())
                || !EnvironmentNameRegex.IsMatch(variable.Key))
            {
                continue;
            }

            secrets.Add(value);
        }

        if (additionalSecrets is not null)
        {
            secrets.AddRange(additionalSecrets);
        }

        return new SetupDiagnosticSanitizer(secrets);
    }

    /// <summary>Stateless convenience for one-off lines (no known secrets, no cross-line state).</summary>
    internal static string SanitizeLine(string? line) => new SetupDiagnosticSanitizer().Sanitize(line);

    /// <summary>Returns only the file name so full local paths are never displayed.</summary>
    internal static string DescribePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "<none>";
        }

        var name = Path.GetFileName(path.Trim().TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? "<path>" : name;
    }

    /// <summary>Sanitizes one logical line; embedded line breaks are folded into a single line with a marker.</summary>
    internal string Sanitize(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }

        lock (_gate)
        {
            try
            {
                if (line.Length > MaxInputLineLength)
                {
                    _maskNextLine = true;
                    return $"[line withheld: {line.Length} chars exceeds the sanitizer input limit]";
                }

                var segments = LineBreakRegex.Split(line);
                var count = segments.Length;
                while (count > 1 && segments[count - 1].Length == 0)
                {
                    count--;
                }

                var sanitized = new string[count];
                for (var i = 0; i < count; i++)
                {
                    sanitized[i] = SanitizeSegment(segments[i]);
                }

                return Truncate(count == 1 ? sanitized[0] : string.Join(LineBreakMarker, sanitized));
            }
            catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException)
            {
                _maskNextLine = true;
                return SanitizerFailureLine;
            }
        }
    }

    private string SanitizeSegment(string segment)
    {
        var text = Clean(segment);

        if (_inPrivateKeyBlock)
        {
            if (text.Contains("-----END", StringComparison.OrdinalIgnoreCase))
            {
                _inPrivateKeyBlock = false;
            }

            return RedactedPrivateKey;
        }

        if (_maskNextLine)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return text;
            }

            _maskNextLine = false;
            return Redacted;
        }

        if (_knownSecretRegex is not null)
        {
            text = _knownSecretRegex.Replace(text, Redacted);
        }

        text = PrivateKeyRegex.Replace(text, match =>
        {
            if (!match.Value.Contains("-----END", StringComparison.OrdinalIgnoreCase))
            {
                _inPrivateKeyBlock = true;
            }

            return RedactedPrivateKey;
        });

        text = HeaderRegex.Replace(text, MaskHeader);
        text = KeyValueRegex.Replace(text, match =>
            match.Groups["key"].Value + match.Groups["q"].Value + match.Groups["sep"].Value + MaskValue(match.Groups["value"].Value));
        text = FlagRegex.Replace(text, match =>
            match.Groups["flag"].Value + match.Groups["sep"].Value + MaskValue(match.Groups["value"].Value));
        text = UrlRegex.Replace(text, MaskUrl);
        text = BearerRegex.Replace(text, match => match.Groups["w"].Value + " " + Redacted);
        text = BasicRegex.Replace(text, MaskBasic);
        text = CredentialShapeRegex.Replace(text, Redacted);
        text = LongTokenRegex.Replace(text, MaskLongToken);
        text = UserProfileRegex.Replace(text, match =>
            match.Groups["name"].Value == "[USER]" ? match.Value : match.Groups["root"].Value + "[USER]");

        if (EndsWithKeyRegex.IsMatch(text))
        {
            _maskNextLine = true;
        }

        return text;
    }

    private static string Clean(string segment)
    {
        var normalized = segment.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (c == '\t')
            {
                builder.Append(c);
                continue;
            }

            var category = char.GetUnicodeCategory(c);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string MaskValue(string value)
    {
        var open = QuoteOpenRegex.Match(value);
        return open.Success ? open.Value + Redacted + open.Value : Redacted;
    }

    private static string MaskHeader(Match match)
    {
        var key = match.Groups["key"].Value;
        var value = match.Groups["value"].Value;
        var open = QuoteOpenRegex.Match(value);
        var quote = open.Success ? open.Value : string.Empty;
        var inner = value[quote.Length..];

        var scheme = string.Empty;
        if (key.EndsWith("authorization", StringComparison.OrdinalIgnoreCase))
        {
            var schemeMatch = SchemeRegex.Match(inner);
            if (schemeMatch.Success)
            {
                scheme = schemeMatch.Groups["s"].Value + " ";
            }
        }

        return key + match.Groups["q"].Value + match.Groups["sep"].Value + quote + scheme + Redacted + quote;
    }

    private static string MaskBasic(Match match)
    {
        var token = match.Groups["v"].Value;
        return PlainWordRegex.IsMatch(token) ? match.Value : match.Groups["w"].Value + " " + Redacted;
    }

    private static string MaskLongToken(Match match)
    {
        var hasDigit = false;
        var hasLetter = false;
        var hasNonHex = false;
        foreach (var c in match.Value)
        {
            if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
            }
            else
            {
                hasLetter = true;
            }

            if (!char.IsAsciiHexDigit(c))
            {
                hasNonHex = true;
            }
        }

        // Pure-hex runs (digests, GUIDs) are kept; mixed alphanumeric runs this long are treated as secrets.
        return hasDigit && hasLetter && hasNonHex ? Redacted : match.Value;
    }

    private static string MaskUrl(Match match)
    {
        var rest = match.Groups["rest"].Value;
        var authorityEnd = rest.IndexOfAny(['/', '\\', '?', '#']);
        var authority = authorityEnd < 0 ? rest : rest[..authorityEnd];

        var builder = new StringBuilder(match.Groups["scheme"].Value);
        var cursor = 0;
        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            builder.Append(Redacted).Append('@');
            cursor = at + 1;
        }

        var remainder = rest[cursor..];
        var queryStart = remainder.IndexOfAny(['?', '#']);
        if (queryStart < 0)
        {
            builder.Append(remainder);
        }
        else
        {
            builder.Append(remainder, 0, queryStart).Append(MaskQuery(remainder[queryStart..]));
        }

        return builder.ToString();
    }

    private static string MaskQuery(string tail)
    {
        var parts = QuerySplitRegex.Split(tail);
        var builder = new StringBuilder(tail.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i % 2 == 1 || part.Length == 0)
            {
                builder.Append(part);
                continue;
            }

            var equals = part.IndexOf('=');
            if (equals < 0)
            {
                builder.Append(Redacted);
                continue;
            }

            var name = part[..equals];
            var value = part[(equals + 1)..];
            if (value.Length == 0 || (SafeQueryParameters.Contains(name) && SafeQueryValueRegex.IsMatch(value)))
            {
                builder.Append(part);
            }
            else
            {
                builder.Append(name).Append('=').Append(Redacted);
            }
        }

        return builder.ToString();
    }

    private string Truncate(string text)
    {
        if (text.Length <= _maxLineLength)
        {
            return text;
        }

        var keep = _maxLineLength - TruncationReserve;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }

        return text[..keep] + $" ...[truncated {text.Length - keep} chars]";
    }

    private static Regex? BuildKnownSecretRegex(IEnumerable<string?>? secrets)
    {
        if (secrets is null)
        {
            return null;
        }

        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secret in secrets)
        {
            if (string.IsNullOrWhiteSpace(secret))
            {
                continue;
            }

            AddVariants(secret, variants);

            var pieces = LineBreakRegex.Split(secret);
            if (pieces.Length > 1)
            {
                foreach (var piece in pieces)
                {
                    var trimmed = piece.Trim();
                    if (trimmed.Length >= MinEnvironmentSecretLength)
                    {
                        AddVariants(trimmed, variants);
                    }
                }
            }
        }

        variants.RemoveWhere(string.IsNullOrWhiteSpace);
        if (variants.Count == 0)
        {
            return null;
        }

        var alternation = string.Join('|', variants.OrderByDescending(v => v.Length).Select(Regex.Escape));
        return new Regex(alternation, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    }

    private static void AddVariants(string secret, HashSet<string> variants)
    {
        foreach (var form in new[] { secret, secret.Trim() })
        {
            if (form.Length == 0)
            {
                continue;
            }

            variants.Add(form);
            variants.Add(form.Replace("\\", "\\\\").Replace("\"", "\\\""));
            TryAdd(variants, () => Uri.EscapeDataString(form));
            TryAdd(variants, () => JsonEncodedText.Encode(form).ToString());
            TryAdd(variants, () => form.Normalize(NormalizationForm.FormKC));

            if (form.Length >= 4)
            {
                var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(form));
                variants.Add(base64);
                variants.Add(base64.TrimEnd('='));
            }
        }
    }

    private static void TryAdd(HashSet<string> variants, Func<string> factory)
    {
        try
        {
            variants.Add(factory());
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            // Variant is best-effort; the raw form is always masked.
        }
    }

    private static IEnumerable<KeyValuePair<string, string?>> ReadProcessEnvironment()
    {
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            yield return new KeyValuePair<string, string?>((string)entry.Key, entry.Value as string);
        }
    }
}

/// <summary>Thread-safe sanitize-then-retain buffer that keeps only the newest lines.</summary>
internal sealed class SanitizedLineBuffer
{
    private readonly SetupDiagnosticSanitizer _sanitizer;
    private readonly int _maxLines;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();
    private long _dropped;

    internal SanitizedLineBuffer(SetupDiagnosticSanitizer sanitizer, int maxLines = SetupConstants.MaxRetainedDiagnosticLines)
    {
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);
        _sanitizer = sanitizer;
        _maxLines = maxLines;
    }

    internal long DroppedLineCount
    {
        get
        {
            lock (_gate)
            {
                return _dropped;
            }
        }
    }

    /// <summary>Sanitizes and retains the line, returning the sanitized text for progress reporting.</summary>
    internal string Add(string? rawLine)
    {
        var sanitized = _sanitizer.Sanitize(rawLine);
        lock (_gate)
        {
            _lines.Enqueue(sanitized);
            while (_lines.Count > _maxLines)
            {
                _lines.Dequeue();
                _dropped++;
            }
        }

        return sanitized;
    }

    internal IReadOnlyList<string> ToArray()
    {
        lock (_gate)
        {
            var result = new List<string>(_lines.Count + 1);
            if (_dropped > 0)
            {
                result.Add($"[{_dropped} earlier output line(s) omitted by the Setup retention limit]");
            }

            result.AddRange(_lines);
            return result;
        }
    }
}
