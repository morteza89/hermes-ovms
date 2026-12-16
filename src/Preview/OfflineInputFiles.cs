using System.Security.Cryptography;

internal static class OfflineInputFiles
{
    internal static string? ImportDirectory()
    {
        if(Environment.GetEnvironmentVariable("HERMES_OVMS_IMPORT") is {Length:>0} selected)return selected;
        var adjacent=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","offline-inputs"));
        return Directory.Exists(adjacent)?adjacent:null;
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
