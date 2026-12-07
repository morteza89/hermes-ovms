namespace HermesOvms.HermesBootstrap;

public interface IAppInstallerLauncher
{
    // Hands the verified, staged descriptor to Windows for its own consent UI. Returning says nothing about installation.
    void Open(StagedDescriptor descriptor);
}

public sealed class ShellAppInstallerLauncher : IAppInstallerLauncher
{
    public void Open(StagedDescriptor descriptor)
    {
        throw new BootstrapException(Rejection.HandlerUnverified);
    }
}
