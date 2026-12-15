using System.Security.Cryptography;

internal static class OfflineInputs
{
    internal static async Task ExportAsync(Inputs inputs)
    {
        string parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        string destination = Path.Combine(parent, "offline-inputs");
        WhisperProvisioner.CheckPath(destination);
        if (Path.Exists(destination)) throw new IOException("offline-inputs already exists. Extract a fresh installer folder to prepare another copy.");
        var stage = Directory.CreateDirectory(Path.Combine(parent, ".offline-" + Guid.NewGuid().ToString("N")));
        var scratch = Directory.CreateTempSubdirectory("ovms-offline-check-");
        try
        {
            var targets = inputs.Authority(scratch.FullName).Accept(inputs.Payload, inputs.Signature);
            foreach (var target in targets)
            {
                var artifact = target.Artifact;
                Console.WriteLine("Preparing " + artifact.Id);
                var source = Path.Combine(Inputs.Root, $"kit-{artifact.Id}-{artifact.Sha256.ToLowerInvariant()}.blob");
                await CopyVerifiedAsync(source, Path.Combine(stage.FullName, artifact.Id), artifact.SizeBytes, artifact.Sha256, default);
            }
            async Task CopyModel(string alias, IReadOnlyList<PinnedModelMember> members)
            {
                var folder = stage.CreateSubdirectory(alias);
                foreach (var member in members)
                {
                    Console.WriteLine($"Preparing {alias}: {member.Name}");
                    await CopyVerifiedAsync(Path.Combine(Inputs.Root, "ovms-models", alias, member.Name), Path.Combine(folder.FullName, member.Name), member.Size, member.Sha256, default);
                }
            }
            await CopyModel(QwenModelCatalog.LargeAlias, QwenProvisioningManifest.Members);
            const string optional = "whisper-large-v3-int4-ov";
            if (Directory.Exists(Path.Combine(Inputs.Root, "ovms-models", optional))) await CopyModel(optional, WhisperProvisioningManifest.Members);
            Directory.Move(stage.FullName, destination);
            Console.WriteLine("Verified offline inputs ready: " + destination);
        }
        finally
        {
            if (stage.Exists) stage.Delete(true);
            scratch.Delete(true);
        }
    }

    internal static async Task CopyVerifiedAsync(string source, string destination, long size, string digest, CancellationToken token)
    {
        WhisperProvisioner.CheckPath(source);
        WhisperProvisioner.CheckPath(destination);
        await using var input = File.OpenRead(source);
        if (input.Length != size) throw new InvalidDataException("Incorrect offline file length: " + source);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true);
        await input.CopyToAsync(output, token);
        output.Position = 0;
        if (!Convert.ToHexString(await SHA256.HashDataAsync(output, token)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Incorrect offline file digest: " + source);
    }
}