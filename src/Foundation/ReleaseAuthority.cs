using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HermesOvms.Installer;

public sealed record SigningWindow(string SpkiSha256, long First, long Last, bool Denied = false);
public sealed record SourcePolicy(string Kind, string Source, string Publisher, string Package, string Architecture,
    string Owner, string DependencySource, string Workflow, string Repository, string Revision, string Member,
    string License, bool MayFetch, bool MayRedistribute);
public sealed record ReleaseTarget(string Id, string Version, long Generation, long Size, string Digest, SourcePolicy Policy);
public sealed record ReleaseDocument(int Schema, string Product, string Channel, long Sequence, DateTimeOffset Issued,
    DateTimeOffset Expires, ReleaseTarget[] Targets)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProvisioningProfile? Provisioning { get; init; }
}

public sealed class ApprovedTarget
{
    internal ApprovedTarget(ReleaseAuthority authority, ReleaseTarget claim, ReleaseDocument document, string digest)
    {
        Authority = authority; Claim = claim; Sequence = document.Sequence; LockDigest = digest;
        Issued = document.Issued; Expires = document.Expires; Provisioning = document.Provisioning;
        Artifact = new(claim.Id, claim.Version, new Uri(claim.Policy.Source), claim.Size, claim.Digest);
    }
    internal ReleaseAuthority Authority { get; }
    internal ReleaseTarget Claim { get; }
    internal string LockDigest { get; }
    internal long Sequence { get; }
    internal ProvisioningProfile? Provisioning { get; }
    internal DateTimeOffset Issued { get; }
    internal DateTimeOffset Expires { get; }
    public Artifact Artifact { get; }
    public string Evidence => "kit-reviewed";
    public bool MayRedistribute => Claim.Policy.MayRedistribute;
}

public sealed class ReleaseAuthority
{
    internal static readonly JsonSerializerOptions Json = new() { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 12 };
    private readonly Dictionary<string, SigningWindow> keys;
    private readonly Dictionary<string, SourcePolicy> catalog;
    private readonly string product, channel, bootstrap;
    private readonly TimeProvider clock;
    internal readonly string Root;
    internal readonly string StoreName;
    internal Action? BeforeFloorPublish { get; init; }

    public ReleaseAuthority(string root, string product, string channel, string bootstrapDigest, IEnumerable<SigningWindow> keys,
        IReadOnlyDictionary<string, SourcePolicy> catalog, TimeProvider clock)
    {
        if (!Identifier(product) || !Identifier(channel) || !Hash(bootstrapDigest)) throw Invalid();
        Root = root; this.product = product; this.channel = channel; bootstrap = bootstrapDigest;
        this.keys = keys.ToDictionary(key => key.SpkiSha256, StringComparer.OrdinalIgnoreCase);
        this.catalog = new(catalog, StringComparer.Ordinal); this.clock = clock;
        StoreName = "floor-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(product + ":" + channel)));
    }
    internal static InvalidDataException Invalid() => new("Release policy rejected input.");
    internal static bool Hash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Identifier(string value) => value is { Length: > 0 and <= 80 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    internal void Fresh(DateTimeOffset start, DateTimeOffset end)
    {
        var now = clock.GetUtcNow();
        if (start.Offset != TimeSpan.Zero || end.Offset != TimeSpan.Zero || start > now || end <= now || end <= start || end - start > TimeSpan.FromDays(30)) throw Invalid();
    }

    public IReadOnlyList<ApprovedTarget> Accept(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
    {
        if (payload.Length is 0 or > 65536 || signature.Length is 0 or > 32768) throw Invalid();
        var bytes = payload.ToArray(); var signer = DetachedLockSignature.Verify(bytes, signature.ToArray());
        if (!keys.TryGetValue(signer, out var key) || key.Denied) throw Invalid();
        ReleaseDocument document;
        try { document = JsonSerializer.Deserialize<ReleaseDocument>(bytes, Json) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
        if (!(document.Schema == 1 && document.Provisioning == null || document.Schema == 2 && channel == "development" && document.Provisioning != null) || document.Product != product || document.Channel != channel || document.Sequence < 1 ||
            document.Sequence < key.First || document.Sequence > key.Last || document.Targets.Length is 0 or > 128) throw Invalid();
        Fresh(document.Issued, document.Expires);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var members = new HashSet<(string Repository, string Revision, string Member)>();
        foreach (var target in document.Targets)
        {
            if (target == null || !Identifier(target.Id) || !ids.Add(target.Id) || target.Size < 1 || !Hash(target.Digest) || target.Generation < 1 ||
                !catalog.TryGetValue(target.Id, out var rule) || target.Policy != rule || !rule.MayFetch ||
                !Uri.TryCreate(rule.Source, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length + uri.Fragment.Length + uri.Query.Length != 0) throw Invalid();
            if (rule.Kind == "model")
            {
                if (rule.Revision.Length != 40 || !rule.Revision.All(Uri.IsHexDigit) || target.Version != rule.Revision || rule.Repository.Length == 0 || rule.License.Length == 0 ||
                    rule.Member.Length > 80 || !rule.Member.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') ||
                    !(Path.GetExtension(rule.Member) is ".xml" or ".bin" or ".json" || document.Schema == 2 && rule.Member is "chat_template.jinja" or "README.md" or ".gitattributes" or "vocab.txt" or "merges.txt") || !members.Add((rule.Repository, rule.Revision, rule.Member.ToUpperInvariant()))) throw Invalid();
            }
            else
            {
                if (!Version.TryParse(target.Version, out var version) || version.ToString() != target.Version || rule.Architecture != "x64") throw Invalid();
                if (rule.Kind is "hermes-store" or "hermes-desktop")
                {
                    if (version.Revision < 0 || rule.Publisher.Length == 0 || rule.Package.Length == 0 || rule.Owner != (rule.Kind == "hermes-store" ? "Store" : "AppInstaller")) throw Invalid();
                }
                else if (rule.Kind != "ovms" || version.Build < 0 || version.Revision >= 0) throw Invalid();
            }
        }
        foreach (var target in document.Targets.Where(target => target.Policy.Kind == "model"))
            if (catalog.Any(entry => entry.Value.Kind == "model" && entry.Value.Repository == target.Policy.Repository && !ids.Contains(entry.Key))) throw Invalid();
        document.Provisioning?.Validate(document.Targets);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        using var guard = new ReleaseGuard(Root);
        var store = new ReleaseFloor(guard.Directory.Root, StoreName);
        Fresh(document.Issued, document.Expires);
        store.Advance(document, digest, bootstrap, BeforeFloorPublish);
        return Array.AsReadOnly(document.Targets.Select(target => new ApprovedTarget(this, target, document, digest)).ToArray());
    }

    internal void RequireCurrent(ApprovedTarget target, string root)
    {
        if (!ReferenceEquals(target.Authority, this)) throw Invalid();
        Fresh(target.Issued, target.Expires);
        var state = new ReleaseFloor(root, StoreName).Read();
        if (state?.Sequence != target.Sequence || state.Digest != target.LockDigest || !state.Entries.TryGetValue(target.Claim.Id, out var entry) ||
            entry.Fingerprint != ReleaseFloor.Fingerprint(target.Claim)) throw Invalid();
    }
}