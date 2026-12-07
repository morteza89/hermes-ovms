namespace HermesOvms.Configuration;

public sealed record IsolatedHomeReport(bool Complete, bool ProviderRegistered, bool MainSelected, bool SttSelected, IReadOnlyList<string> Pending, string? Failure);

// Read-only: previews the three integration actions and reports whether any change is still pending in the isolated home.
public static class IsolatedHomeVerifier
{
    public static IsolatedHomeReport Verify(string home, IntegrationProfile profile, string pluginAssets)
    {
        if (!Directory.Exists(home)) return Failed("Isolated home does not exist.");
        try
        {
            var manager = new ConfigurationManager(new HermesInstallation("", home), profile, pluginAssets, Path.Combine(AppContext.BaseDirectory,"plugins","intel-ovms-llm"));
            var pending = new List<string>();
            var current = manager.Preview(IntegrationAction.Register).Current;
            foreach (var action in new[] { IntegrationAction.Register, IntegrationAction.ActivateLlm, IntegrationAction.ActivateStt })
                pending.AddRange(manager.Preview(action).Changes.Select(change => action + ": " + change));
            var complete = pending.Count == 0 && current.TargetRegistered && current.MainSelected && current.SttSelected;
            return new(complete, current.TargetRegistered, current.MainSelected, current.SttSelected, pending, null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException or YamlDotNet.Core.YamlException)
        {
            return Failed("Isolated profile could not be verified (" + error.GetType().Name + ").");
        }
    }

    private static IsolatedHomeReport Failed(string reason) => new(false, false, false, false, [], reason);
}
