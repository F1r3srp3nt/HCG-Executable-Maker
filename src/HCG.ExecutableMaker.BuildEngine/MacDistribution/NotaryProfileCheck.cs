using HCG.ExecutableMaker.Core;
using HCG.ExecutableMaker.Packaging.MacDistribution;

namespace HCG.ExecutableMaker.BuildEngine.MacDistribution;

public enum NotaryProfileState { Works, NotStored, Rejected, AgreementMissing, Unreachable, Failed }

/// <summary>
/// Checks a notarytool keychain profile before anything is signed: <c>xcrun notarytool history --keychain-profile …</c>
/// asks Apple's notary service for this team's submissions — no upload, nothing changes, and no App Store Connect app
/// record is needed (notarization is for software distributed outside the Mac App Store). Notary authentication is
/// checked on its own, separately from app signing.
/// </summary>
public static class NotaryProfileCheck
{
    public static string StoreCommand(string profile) =>
        $"xcrun notarytool store-credentials \"{profile}\" --apple-id \"<your Apple ID>\" --team-id \"<TEAM ID>\"";

    public static string SetupHelp(string profile) =>
        $"Create it once in Terminal: {StoreCommand(profile)} — notarytool asks for an app-specific password (account.apple.com › Sign-In and Security › " +
        "App-Specific Passwords) and keeps it in your keychain; Executable Maker never sees it. An App Store Connect API key works too " +
        $"(xcrun notarytool store-credentials \"{profile}\" --key <AuthKey_ID.p8> --key-id <key ID> --issuer <issuer ID>). No App Store Connect app record is needed.";

    public static async Task<(NotaryProfileState State, string Detail)> RunAsync(IProcessRunner runner, string profile, CancellationToken ct)
    {
        try
        {
            var (r, o, e) = await runner.CaptureAsync(new ProcessSpec
            {
                Executable = "/usr/bin/xcrun", Arguments = ["notarytool", "history", "--keychain-profile", profile, "--output-format", "json"], Timeout = TimeSpan.FromSeconds(90),
            }, ct).ConfigureAwait(false);
            return Classify(profile, r.Succeeded, r.TimedOut, e + "\n" + o);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (NotaryProfileState.Failed, $"notarytool could not be started ({ex.Message}). Notarization needs Xcode's command-line tools (xcode-select --install).");
        }
    }

    /// <summary>What notarytool's answer means, from its own output (pure; tested without a Mac).</summary>
    public static (NotaryProfileState, string) Classify(string profile, bool succeeded, bool timedOut, string output)
    {
        var last = MacCodeSigner.LastLines(output, 2);
        if (succeeded) return (NotaryProfileState.Works, $"Apple's notary service accepted the keychain profile \"{profile}\" (notarytool history answered). No App Store Connect app record is needed.");
        if (timedOut) return (NotaryProfileState.Unreachable, $"Apple's notary service did not answer within 90 s for \"{profile}\". Check the internet connection and try again.");
        bool Has(params string[] needles) => needles.Any(n => output.Contains(n, StringComparison.OrdinalIgnoreCase));
        if (Has("No Keychain password item found", "Could not find", "No profile", "errSecItemNotFound", "-25300"))
            return (NotaryProfileState.NotStored, $"The keychain profile \"{profile}\" is not stored on this Mac ({last}). " + SetupHelp(profile));
        if (Has("agreement"))
            return (NotaryProfileState.AgreementMissing, $"Apple refused \"{profile}\": a required agreement is missing or expired ({last}). The team's Account Holder must accept the latest agreement at developer.apple.com/account.");
        if (Has("401", "Unable to authenticate", "invalid credentials", "Invalid username", "incorrect", "unauthorized"))
            return (NotaryProfileState.Rejected, $"Apple rejected the credentials in \"{profile}\" ({last}). The app-specific password may have been revoked or the Apple ID or team ID changed. Store them again: " + StoreCommand(profile));
        if (Has("offline", "could not connect", "NSURLErrorDomain", "network", "timed out", "Could not resolve"))
            return (NotaryProfileState.Unreachable, $"Apple's notary service could not be reached ({last}). Check the internet connection and try again.");
        return (NotaryProfileState.Failed, $"The keychain profile \"{profile}\" did not work ({last}). If it is missing or outdated: " + SetupHelp(profile));
    }
}
