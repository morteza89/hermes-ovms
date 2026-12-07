namespace HermesOvms.Setup;

internal static class BundledPreviewLocator
{
    private const string PreviewBundleDirectoryName = "preview-bundle";

    internal static string? TryResolve(string baseDirectory)
    {
        var candidateDirectory = Path.GetFullPath(Path.Combine(baseDirectory, PreviewBundleDirectoryName));
        var candidateExecutable = Path.Combine(candidateDirectory, SetupConstants.BundledPreviewExecutableName);
        return File.Exists(candidateExecutable) ? candidateExecutable : null;
    }
}
