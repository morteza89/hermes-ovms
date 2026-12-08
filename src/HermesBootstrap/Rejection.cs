namespace HermesOvms.HermesBootstrap;

public enum Rejection
{
    InvalidPin,
    PinNotReleaseAuthorized,
    UnsupportedWindows,
    UnsupportedArchitecture,
    ElevatedHost,
    StorePackagePresent,
    DifferentPackageRegistered,
    UnexpectedUpdateOwner,
    InsecureUri,
    UntrustedHost,
    RedirectRefused,
    HttpStatusRejected,
    UnexpectedEncoding,
    SizeMismatch,
    DescriptorDigestMismatch,
    BundleDigestMismatch,
    DescriptorMalformed,
    DescriptorUnexpected,
    TransferFailed,
    TransferTimedOut,
    StageUnsafe,
    StageConflict,
    ConsentMismatch,
    LauncherFailed,
    RegistryUnavailable,
    HostUnavailable,
    UpdateOwnerUnverified,
    HandlerUnverified,
    InsufficientDisk,
    SignatureUntrusted,
    SignerMismatch,
    BundleManifestMismatch,
    OwnershipNotPreserved,
    PackageManagerUnavailable,
    BundleSignatureInvalid,
    PackageInstallFailed,
}

// Messages carry only the reason code; never raw network or file content.
public sealed class BootstrapException(Rejection reason) : Exception("Hermes bootstrap rejected: " + reason)
{
    public Rejection Reason { get; } = reason;
}
