namespace HermesOvms.Installer;

public sealed record ServingModel(string Repository, string Revision, string Alias, string GraphSha256);

public sealed record ProvisioningProfile(int Version, string KitVersion, string HermesVersion, string IntegrationProfileSha256,
    string RuntimeId, string RuntimeVersion, ServingModel Llm, ServingModel Whisper, string GpuPolicySha256,
    string PluginVersion, string OverlayVersion, string PublisherGenerationSha256, string CandidateGenerationSha256,
    long MinimumDiskBytes, long MinimumAvailableBytes, long MinimumCommitBytes, string OwnershipPolicy)
{
    internal void Validate(ReleaseTarget[] targets)
    {
        const long floor = 10L << 30;
        if (Version is not (1 or 2) || !System.Version.TryParse(KitVersion, out _) || !System.Version.TryParse(HermesVersion, out _) ||
            !System.Version.TryParse(PluginVersion, out _) || OverlayVersion != "qwen35-eos-v1" || OwnershipPolicy != "private-ntfs-v1" ||
            !ReleaseAuthority.Hash(IntegrationProfileSha256) || !ReleaseAuthority.Hash(GpuPolicySha256) ||
            !ReleaseAuthority.Hash(CandidateGenerationSha256) || !ReleaseAuthority.Hash(PublisherGenerationSha256) ||
            CandidateGenerationSha256.Equals(PublisherGenerationSha256, StringComparison.OrdinalIgnoreCase) ||
            MinimumDiskBytes <= 0 || MinimumAvailableBytes < floor || MinimumCommitBytes < floor ||
            Llm == null || Whisper == null || Llm.Repository == Whisper.Repository || Llm.Alias.Equals(Whisper.Alias,StringComparison.OrdinalIgnoreCase)) throw ReleaseAuthority.Invalid();
        var runtime = targets.Where(target => target.Policy.Kind == "ovms").ToArray();
        if (runtime.Length != 1 || runtime[0].Id != RuntimeId || runtime[0].Version != RuntimeVersion || targets.Any(target => target.Policy.Kind is not ("ovms" or "model"))) throw ReleaseAuthority.Invalid();
        foreach (var model in new[] { Llm, Whisper })
        {
            if (string.IsNullOrEmpty(model.Alias) || model.Alias.Length > 80 || !char.IsAsciiLetterOrDigit(model.Alias[0]) || !model.Alias.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') || !ReleaseAuthority.Hash(model.GraphSha256)) throw ReleaseAuthority.Invalid();
            var group = targets.Where(target => target.Policy.Repository == model.Repository && target.Policy.Kind == "model").ToArray();
            if (group.Length == 0 || group.Any(target => target.Version != model.Revision)) throw ReleaseAuthority.Invalid();
        }
        if (targets.Any(target => target.Policy.Kind == "model" && target.Policy.Repository != Llm.Repository && target.Policy.Repository != Whisper.Repository) ||
            !targets.Any(target => target.Policy.Repository == Llm.Repository && target.Policy.Member == "generation_config.json" && target.Digest.Equals(PublisherGenerationSha256, StringComparison.OrdinalIgnoreCase))) throw ReleaseAuthority.Invalid();
    }
}