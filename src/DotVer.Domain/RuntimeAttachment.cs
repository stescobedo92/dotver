namespace DotVer.Domain;

/// <summary>Result of attaching a shared .NET runtime into a managed SDK root.</summary>
public sealed record RuntimeAttachOutcome(
    SdkInstallation TargetSdk,
    string RuntimeKind,
    string FrameworkName,
    string ResolvedRuntimeVersion,
    bool WasAlreadyPresent);
