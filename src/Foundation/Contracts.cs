namespace HermesOvms.Installer
{
    public interface IArtifactDownloader { Task DownloadAsync(Artifact artifact, Stream destination, CancellationToken cancellation); }
    public interface IIntegrityVerifier { Task<bool> VerifyAsync(Artifact artifact, Stream content, CancellationToken cancellation); }
    public record InstallationState(string ComponentId, string Version);
    public interface IInstallationStateStore
    {
        Task<InstallationState?> ReadAsync(string componentId, CancellationToken cancellation);
        Task SaveAsync(InstallationState state, CancellationToken cancellation);
    }
}

namespace HermesOvms.HermesIntegration
{
    public record HermesPackage(string Identity, string Version, string Publisher);
    public interface IHermesInstallation
    {
        Task<HermesPackage?> DetectAsync(CancellationToken cancellation);
        Task InstallAsync(CancellationToken cancellation);
    }
}

namespace HermesOvms.RuntimeManager
{
    public interface IOvmsLifecycle
    {
        Task StartAsync(CancellationToken cancellation);
        Task StopAsync(CancellationToken cancellation);
        Task<bool> IsRunningAsync(CancellationToken cancellation);
    }
}