namespace Kitecue.Providers;

public enum OptionalAdapterState { SignInAvailable, CliAbsent, Installed }
public sealed record OptionalAdapterStatus(string AdapterId,string DisplayName,OptionalAdapterState State,string Message);

public static class ChatGptSignInAdapter
{
    public static OptionalAdapterStatus GetStatus() => new(ProviderRegistry.ChatGptSignInId,"ChatGPT",
        OptionalAdapterState.SignInAvailable,"Continue with ChatGPT in Models.");
}

public static class AntigravityAcpDetector
{
    public static OptionalAdapterStatus Detect() => new(ProviderRegistry.AntigravityAcpId,"Antigravity",
        AntigravityPlan.Installed ? OptionalAdapterState.Installed : OptionalAdapterState.CliAbsent,
        "Google Antigravity CLI");
}
