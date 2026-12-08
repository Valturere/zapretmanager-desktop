namespace ZapretManager.Services;

internal enum ProfileLaunchFailureKind
{
    NotStarted,
    ExitedEarly,
    Timeout
}

internal sealed class ProfileLaunchException(
    string message,
    ProfileLaunchFailureKind kind = ProfileLaunchFailureKind.NotStarted) : InvalidOperationException(message)
{
    public ProfileLaunchFailureKind Kind { get; } = kind;
}
