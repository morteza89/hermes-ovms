using HermesOvms.HermesIntegration;
using HermesOvms.Installer;
using HermesOvms.RuntimeManager;

internal static partial class Tests
{
    private sealed class ArtifactFixture : IArtifactDownloader, IIntegrityVerifier
    {
        public Task DownloadAsync(Artifact artifact, Stream destination, CancellationToken cancellation) => destination.WriteAsync(new byte[] { 42 }, cancellation).AsTask();
        public Task<bool> VerifyAsync(Artifact artifact, Stream content, CancellationToken cancellation) => Task.FromResult(content.ReadByte() == 42);
    }
    private sealed class StateFixture : IInstallationStateStore
    {
        private readonly Dictionary<string, InstallationState> states = new();
        public Task<InstallationState?> ReadAsync(string componentId, CancellationToken cancellation) => Task.FromResult(states.GetValueOrDefault(componentId));
        public Task SaveAsync(InstallationState state, CancellationToken cancellation) { states[state.ComponentId] = state; return Task.CompletedTask; }
    }
    private sealed class HermesFixture : IHermesInstallation
    {
        private HermesPackage? package;
        public Task<HermesPackage?> DetectAsync(CancellationToken cancellation) => Task.FromResult(package);
        public Task InstallAsync(CancellationToken cancellation) { package = new("fixture", "1", "test"); return Task.CompletedTask; }
    }
    private sealed class RuntimeFixture : IOvmsLifecycle
    {
        private bool running;
        public Task StartAsync(CancellationToken cancellation) { running = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellation) { running = false; return Task.CompletedTask; }
        public Task<bool> IsRunningAsync(CancellationToken cancellation) => Task.FromResult(running);
    }

    private static async Task ExerciseFakes(IArtifactDownloader downloader, IIntegrityVerifier verifier, IInstallationStateStore store, IHermesInstallation hermes, IOvmsLifecycle ovms)
    {
        var artifact = new Artifact("fixture", "1", new Uri("https://example.invalid/local"), 1, new string('0', 64));
        using var buffer = new MemoryStream();
        await downloader.DownloadAsync(artifact, buffer, default);
        buffer.Position = 0;
        Require(await verifier.VerifyAsync(artifact, buffer, default));
        Require(await store.ReadAsync("fixture", default) is null);
        var state = new InstallationState("fixture", "1");
        await store.SaveAsync(state, default);
        Require(await store.ReadAsync("fixture", default) == state);
        Require(await hermes.DetectAsync(default) is null);
        await hermes.InstallAsync(default);
        Require((await hermes.DetectAsync(default))?.Identity == "fixture");
        await ovms.StartAsync(default);
        Require(await ovms.IsRunningAsync(default));
        await ovms.StopAsync(default);
        Require(!await ovms.IsRunningAsync(default));
    }
}