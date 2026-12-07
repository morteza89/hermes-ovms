using System.Text;
using Xunit;

namespace HermesOvms.Setup.Tests;

public sealed class SetupDiagnosticSanitizerTests
{
    [Theory]
    [InlineData("Authorization: Basic dXNlcjpwYXNz", "Authorization: Basic [REDACTED]")]
    [InlineData("authorization=Bearer abc.def-ghi", "authorization=Bearer [REDACTED]")]
    [InlineData("Proxy-Authorization: Digest username=\"u\", response=\"r\"", "Proxy-Authorization: Digest [REDACTED]")]
    [InlineData("{\"Authorization\": \"Bearer abc123\", \"x\": 1}", "{\"Authorization\": \"Bearer [REDACTED]\", \"x\": 1}")]
    [InlineData("curl -H 'X: y' Bearer abc123", "curl -H 'X: y' Bearer [REDACTED]")]
    [InlineData("sent Basic dXNlcjpwYXNz to proxy", "sent Basic [REDACTED] to proxy")]
    [InlineData("Set-Cookie: a=b; sid=zzz", "Set-Cookie: [REDACTED]")]
    public void Sanitize_MasksAuthorizationMaterial(string input, string expected)
    {
        Assert.Equal(expected, SetupDiagnosticSanitizer.SanitizeLine(input));
    }

    [Theory]
    [InlineData("{\"HF_TOKEN\":\"hf_abcdefghijklmnop12345\",\"other\":\"ok\"}", "{\"HF_TOKEN\":\"[REDACTED]\",\"other\":\"ok\"}")]
    [InlineData("{\"access_token\": \"abc\", \"client_secret\":\"s3cr3t\", \"api_key\": \"k\"}", "{\"access_token\": \"[REDACTED]\", \"client_secret\":\"[REDACTED]\", \"api_key\": \"[REDACTED]\"}")]
    [InlineData("{\\\"token\\\":\\\"abc\\\"}", "{\\\"token\\\":\\\"[REDACTED]\\\"}")]
    [InlineData("HF_TOKEN=abc OPENAI_API_KEY=def", "HF_TOKEN=[REDACTED] OPENAI_API_KEY=[REDACTED]")]
    [InlineData("$env:HF_TOKEN = 'abc'", "$env:HF_TOKEN = '[REDACTED]'")]
    [InlineData("password: abc", "password: [REDACTED]")]
    [InlineData("--password hunter22 --verbose", "--password [REDACTED] --verbose")]
    [InlineData("--token=abc --verbose", "--token=[REDACTED] --verbose")]
    [InlineData("token=abc password=with,comma;semi", "token=[REDACTED] password=[REDACTED]")]
    public void Sanitize_MasksKeyValueSecrets(string input, string expected)
    {
        Assert.Equal(expected, SetupDiagnosticSanitizer.SanitizeLine(input));
    }

    [Theory]
    [InlineData("https://user:p%40ss@example.com/path?sig=abc123&limit=5", "https://[REDACTED]@example.com/path?sig=[REDACTED]&limit=5")]
    [InlineData("https://u:p@ss@example.com/x", "https://[REDACTED]@example.com/x")]
    [InlineData("https:\\/\\/user:pw@host\\/p?code=xyz\\u0026limit=5", "https:\\/\\/[REDACTED]@host\\/p?code=[REDACTED]\\u0026limit=5")]
    [InlineData("GET https://host/a?bare123secret", "GET https://host/a?[REDACTED]")]
    [InlineData("https://host/a#access=zzz", "https://host/a#access=[REDACTED]")]
    [InlineData("https://host/v1/models?api-version=2024-06-01&foo=bar", "https://host/v1/models?api-version=2024-06-01&foo=[REDACTED]")]
    public void Sanitize_MasksUrlUserInfoAndQuery(string input, string expected)
    {
        Assert.Equal(expected, SetupDiagnosticSanitizer.SanitizeLine(input));
    }

    [Fact]
    public void Sanitize_MasksSignedUrlSignatureParameters()
    {
        var sanitized = SetupDiagnosticSanitizer.SanitizeLine("fetch https://b.s3.amazonaws.com/o?X-Amz-Signature=deadbeef&X-Amz-Date=20260101");
        Assert.DoesNotContain("deadbeef", sanitized, StringComparison.Ordinal);
        Assert.StartsWith("fetch https://b.s3.amazonaws.com/o?", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_MasksMultipleKnownSecretsInEncodedForms()
    {
        const string first = "alpha-secret-1";
        const string second = "p@ss w0rd";
        var sanitizer = new SetupDiagnosticSanitizer([first, second, "  ", null]);
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(first));

        var sanitized = sanitizer.Sanitize($"a {first} b p%40ss%20w0rd c ALPHA-SECRET-1 d {base64} e \"p@ss w0rd\" f");

        Assert.Equal("a [REDACTED] b [REDACTED] c [REDACTED] d [REDACTED] e \"[REDACTED]\" f", sanitized);
    }

    [Fact]
    public void Sanitize_MasksEachLineOfMultilineKnownSecret()
    {
        var sanitizer = new SetupDiagnosticSanitizer(["first-part-123\nsecond-part-456"]);
        Assert.Equal("[REDACTED] then [REDACTED]", sanitizer.Sanitize("first-part-123 then second-part-456"));
    }

    [Fact]
    public void Sanitize_MasksPrivateKeyBlockAcrossLines()
    {
        var sanitizer = new SetupDiagnosticSanitizer();
        Assert.Equal("[REDACTED PRIVATE KEY]", sanitizer.Sanitize("-----BEGIN PRIVATE KEY-----"));
        Assert.Equal("[REDACTED PRIVATE KEY]", sanitizer.Sanitize("MIIEvQIBADANBgkqhkiG9w0BAQEFAASC"));
        Assert.Equal("[REDACTED PRIVATE KEY]", sanitizer.Sanitize("-----END PRIVATE KEY-----"));
        Assert.Equal("after", sanitizer.Sanitize("after"));
    }

    [Fact]
    public void Sanitize_MasksSingleLinePrivateKey()
    {
        var sanitized = SetupDiagnosticSanitizer.SanitizeLine("key=-----BEGIN RSA PRIVATE KEY-----MIIabc-----END RSA PRIVATE KEY----- done");
        Assert.DoesNotContain("MIIabc", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_MasksValueOnFollowingLine()
    {
        var sanitizer = new SetupDiagnosticSanitizer();
        Assert.Equal("token:", sanitizer.Sanitize("token:"));
        Assert.Equal("[REDACTED]", sanitizer.Sanitize("abc123"));
        Assert.Equal("ok", sanitizer.Sanitize("ok"));
    }

    [Fact]
    public void Sanitize_FoldsEmbeddedLineBreaksAndSanitizesEverySegment()
    {
        var sanitized = SetupDiagnosticSanitizer.SanitizeLine("first\r\nsecond token=xyz\nthird");
        Assert.DoesNotContain('\n', sanitized);
        Assert.DoesNotContain('\r', sanitized);
        Assert.Contains("token=[REDACTED]", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("xyz", sanitized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("to\u200Bken=abc", "token=[REDACTED]")]
    [InlineData("to\u0000ken=abc", "token=[REDACTED]")]
    [InlineData("\uFF54\uFF4F\uFF4B\uFF45\uFF4E\uFF1Dabc", "token=[REDACTED]")]
    public void Sanitize_NormalizesObfuscatedKeys(string input, string expected)
    {
        Assert.Equal(expected, SetupDiagnosticSanitizer.SanitizeLine(input));
    }

    [Theory]
    [InlineData("invalid key hf_abcdefghijklmnopqrstuv", "invalid key [REDACTED]")]
    [InlineData("seen eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcDEF123 here", "seen [REDACTED] here")]
    [InlineData("id Ab3dEf6hIj9kLm2nOp5qRs8tUv1wXy4Z end", "id [REDACTED] end")]
    public void Sanitize_MasksCredentialShapesWithoutKeys(string input, string expected)
    {
        Assert.Equal(expected, SetupDiagnosticSanitizer.SanitizeLine(input));
    }

    [Theory]
    [InlineData("Stock Hermes 1.0: detected")]
    [InlineData("INSTALL READY (preflight; installer rechecks)")]
    [InlineData("model Qwen3-30B-A3B-Instruct-2507-int4-ov loaded")]
    [InlineData("sha256 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("Basic information is available")]
    [InlineData("all good")]
    public void Sanitize_LeavesBenignLinesUnchanged(string input)
    {
        Assert.Equal(input, SetupDiagnosticSanitizer.SanitizeLine(input));
    }

    [Fact]
    public void Sanitize_MasksUserNameInProfilePaths()
    {
        Assert.Equal(
            @"at C:\Users\[USER]\AppData\Local\Temp\x.log",
            SetupDiagnosticSanitizer.SanitizeLine(@"at C:\Users\m67he\AppData\Local\Temp\x.log"));
    }

    [Fact]
    public void Sanitize_TruncatesLongLinesAfterMasking()
    {
        var sanitizer = new SetupDiagnosticSanitizer(maxLineLength: 200);
        var sanitized = sanitizer.Sanitize("token=abc " + new string('x', 5000));

        Assert.True(sanitized.Length <= 200);
        Assert.Contains("truncated", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_WithholdsOversizedLineAndMasksNextLine()
    {
        var sanitizer = new SetupDiagnosticSanitizer();
        var oversized = sanitizer.Sanitize(new string('a', SetupDiagnosticSanitizer.MaxInputLineLength + 1));

        Assert.StartsWith("[line withheld", oversized, StringComparison.Ordinal);
        Assert.Equal("[REDACTED]", sanitizer.Sanitize("possible continuation"));
    }

    [Theory]
    [InlineData("Authorization: Bearer abc123")]
    [InlineData("{\"access_token\": \"abc\", \"x\": 1}")]
    [InlineData("https://u:p@h/a?sig=1&limit=5#frag")]
    [InlineData("a\nb token=xyz")]
    [InlineData(@"C:\Users\bob\x --password hunter22")]
    [InlineData("token=abc " + "yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy")]
    public void Sanitize_IsIdempotent(string input)
    {
        var once = new SetupDiagnosticSanitizer(maxLineLength: 64).Sanitize(input);
        var twice = new SetupDiagnosticSanitizer(maxLineLength: 64).Sanitize(once);
        Assert.Equal(once, twice);
    }

    [Fact]
    public void CreateWithEnvironmentSecrets_MasksSecretLookingVariablesOnly()
    {
        var sanitizer = SetupDiagnosticSanitizer.CreateWithEnvironmentSecrets(
        [
            new("HF_TOKEN", "hf-supersecret-value"),
            new("FLAG_TOKEN", "true"),
            new("PATH", @"C:\tools"),
            new("MY_PASSWORD", "ab")
        ]);

        Assert.Equal(@"[REDACTED] true C:\tools ab", sanitizer.Sanitize(@"hf-supersecret-value true C:\tools ab"));
    }

    [Theory]
    [InlineData(@"C:\Users\bob\bundle\HermesOvms.Preview.exe", "HermesOvms.Preview.exe")]
    [InlineData(@"C:\Users\bob\bundle\", "bundle")]
    [InlineData("", "<none>")]
    [InlineData(null, "<none>")]
    public void DescribePath_ReturnsOnlyLeafName(string? path, string expected)
    {
        Assert.Equal(expected, SetupDiagnosticSanitizer.DescribePath(path));
    }

    [Fact]
    public void BuildStartMessage_DoesNotContainFullPath()
    {
        var message = SetupCoordinator.BuildStartMessage(SetupAction.Plan, @"C:\Users\bob\bundle\HermesOvms.Preview.exe");

        Assert.Equal("Starting Plan using HermesOvms.Preview.exe", message);
        Assert.DoesNotContain("bob", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseDiscovery_MasksSecretsPrivateKeysAndPaths()
    {
        var summary = SetupCoordinator.ParseDiscovery(
        [
            "INSTALL READY https://u:p@host/x?sig=abc",
            "-----BEGIN PRIVATE KEY-----",
            "INFERENCE hidden-in-key-block",
            "-----END PRIVATE KEY-----",
            @"Stock Hermes 1.0 at C:\Users\bob\hermes HF_TOKEN=hf_abcdefghijklmnop12345"
        ]);

        Assert.Equal("INSTALL READY https://[REDACTED]@host/x?sig=[REDACTED]", summary.InstallReadinessLine);
        Assert.Null(summary.InferenceReadinessLine);
        Assert.Equal(@"Stock Hermes 1.0 at C:\Users\[USER]\hermes HF_TOKEN=[REDACTED]", summary.StockHermesLine);
    }

    [Fact]
    public void SanitizedLineBuffer_RetainsNewestLinesAndReportsDrops()
    {
        var buffer = new SanitizedLineBuffer(new SetupDiagnosticSanitizer(), maxLines: 3);
        var returned = buffer.Add("token=abc");
        for (var i = 1; i <= 4; i++)
        {
            buffer.Add($"line {i}");
        }

        var lines = buffer.ToArray();

        Assert.Equal("token=[REDACTED]", returned);
        Assert.Equal(2, buffer.DroppedLineCount);
        Assert.Equal(4, lines.Count);
        Assert.Contains("2 earlier output line(s) omitted", lines[0], StringComparison.Ordinal);
        Assert.Equal(["line 2", "line 3", "line 4"], lines.Skip(1));
    }
}
