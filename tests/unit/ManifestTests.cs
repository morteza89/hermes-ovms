using HermesOvms.Installer;
using System.Text;
using System.Text.Json.Nodes;

internal static partial class Tests
{
    private static void ManifestTests()
    {
        var artifact = new JsonObject { ["id"] = "fixture", ["version"] = "1.0", ["sizeBytes"] = 1, ["url"] = "https://example.invalid/fixture", ["sha256"] = new string('a', 64) };
        var root = new JsonObject { ["schemaVersion"] = 1, ["artifacts"] = new JsonArray(artifact) };
        static DependencyManifest Load(string json) => new ManifestLoader().Load(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        static void Reject(string json, string reason)
        {
            try { Load(json); } catch (InvalidDataException error) { Require(error.Message.Contains(reason)); return; }
            throw new InvalidOperationException();
        }
        Check("valid schema 1 manifest", () => Require(Load(root.ToJsonString()).Artifacts.Single().Id == "fixture"));
        Check("malformed JSON and duplicate keys rejected", () => { Reject("{", "JSON"); Reject("{\"schemaVersion\":1,\"schemaVersion\":1}", "duplicate"); });
        Check("required fields named in errors", () =>
        {
            foreach (var field in artifact.Select(item => item.Key))
            {
                var copy = root.DeepClone(); copy["artifacts"]![0]!.AsObject().Remove(field); Reject(copy.ToJsonString(), field);
            }
            Reject("{}", "schemaVersion"); Reject("{\"schemaVersion\":1}", "artifacts");
        });
        Check("unknown schema rejected", () => Reject("{\"schemaVersion\":2}", "schemaVersion"));
        Check("invalid URL, size and digest rejected", () =>
        {
            foreach (var field in new[] { "url", "sizeBytes", "sha256" })
            {
                var copy = root.DeepClone(); copy["artifacts"]![0]![field] = "invalid"; Reject(copy.ToJsonString(), field);
            }
        });
    }
}