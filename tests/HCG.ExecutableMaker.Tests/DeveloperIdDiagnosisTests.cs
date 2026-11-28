using HCG.ExecutableMaker.BuildEngine.MacDistribution;
using HCG.ExecutableMaker.Core;
using HCG.ExecutableMaker.Domain;
using HCG.ExecutableMaker.Packaging.MacDistribution;
using Xunit;

namespace HCG.ExecutableMaker.Tests;

/// <summary>
/// "Sign an existing app" reported 0 Developer ID Application and 0 Installer identities with only an empty dropdown.
/// <c>security find-identity -v</c> lists only valid identities, so absent, key-less, expired and untrusted
/// certificates all looked the same. The diagnosis tells them apart from the security tool's own output.
/// </summary>
public class DeveloperIdDiagnosisTests
{
    private const string Dev = "1111111111111111111111111111111111111111";
    private const string DevId = "2222222222222222222222222222222222222222";
    private const string Installer = "3333333333333333333333333333333333333333";
    private const string Login = "/Users/me/Library/Keychains/login.keychain-db";

    private static string FindIdentity(string matching, string valid) =>
        $"""
        Policy: X.509 Basic
          Matching identities
        {matching}
             0 identities found

          Valid identities only
        {valid}
             0 valid identities found
        """;

    private static string Cert(string sha, string name) =>
        $"""
        SHA-256 hash: {new string('A', 64)}
        SHA-1 hash: {sha}
        keychain: "{Login}"
        version: 512
        class: 0x80001000
        attributes:
            "alis"<blob>="{name}"
            "cenc"<uint32>=0x00000003
            "labl"<blob>="{name}"
        """;

    private static DeveloperIdDiagnosis Diagnose(string all, string valid, string certs = "", bool installer = false, string? toolProblem = null) =>
        DeveloperIdDiagnostics.Diagnose(DeveloperIdDiagnostics.ParseAllIdentities(valid), DeveloperIdDiagnostics.ParseAllIdentities(all),
            DeveloperIdDiagnostics.ParseCertificates(certs), [new KeychainState(Login, true, null)], toolProblem, installer);

    [Fact]
    public void Only_an_Apple_Development_identity_means_Developer_ID_is_absent_and_development_is_no_substitute()
    {
        var line = $"  1) {Dev} \"Apple Development: Jane Doe (ABCDE12345)\"";
        var d = Diagnose(FindIdentity(line, line), FindIdentity(line, line));
        Assert.Equal(DeveloperIdState.NotPresent, d.Application.State);
        Assert.Contains("Manage Certificates", d.Application.Remedy);
        Assert.Contains("Account Holder", d.Application.Remedy);
        Assert.Contains("No App Store Connect app record", d.Application.Remedy);
        Assert.Equal(DeveloperIdState.NotNeeded, d.Installer.State);    // no .pkg chosen: ZIP/DMG need no installer certificate
        Assert.Contains(d.OtherIdentities, o => o.Contains("Apple Development: Jane Doe") && o.Contains("cannot sign an app for distribution outside the Mac App Store"));
        Assert.False(d.ApplicationReady);
    }

    [Fact]
    public void A_certificate_without_its_private_key_is_named_as_such()
    {
        var d = Diagnose(FindIdentity("", ""), FindIdentity("", ""), Cert(DevId, "Developer ID Application: Example Corp (TEAM123456)"));
        Assert.Equal(DeveloperIdState.CertificateWithoutPrivateKey, d.Application.State);
        Assert.Contains(Login, d.Application.Detail);
        Assert.Contains(".p12", d.Application.Remedy);
    }

    [Theory]
    [InlineData("CSSMERR_TP_CERT_EXPIRED", DeveloperIdState.Expired, "Create a new certificate")]
    [InlineData("CSSMERR_TP_CERT_REVOKED", DeveloperIdState.Revoked, "revoked")]
    [InlineData("CSSMERR_TP_NOT_TRUSTED", DeveloperIdState.NotTrusted, "Developer ID - G2")]
    public void An_invalid_identity_says_why_with_macOS_own_code(string code, DeveloperIdState state, string remedy)
    {
        var all = FindIdentity($"  1) {DevId} \"Developer ID Application: Example Corp (TEAM123456)\" ({code})", "");
        var d = Diagnose(all, FindIdentity("", ""));
        Assert.Equal(state, d.Application.State);
        Assert.Contains(code, d.Application.Detail);
        Assert.Contains(remedy, d.Application.Remedy);
    }

    [Fact]
    public void Not_trusted_with_the_intermediate_present_points_at_changed_trust_settings()
    {
        var all = FindIdentity($"  1) {DevId} \"Developer ID Application: Example Corp (TEAM123456)\" (CSSMERR_TP_NOT_TRUSTED)", "");
        var d = Diagnose(all, FindIdentity("", ""), Cert("4444444444444444444444444444444444444444", "Developer ID Certification Authority"));
        Assert.True(d.IntermediatePresent);
        Assert.Contains("trust setting was probably changed", d.Application.Remedy);
    }

    [Fact]
    public void Valid_identities_are_available_and_the_installer_is_diagnosed_only_when_a_pkg_is_wanted()
    {
        var lines = $"  1) {DevId} \"Developer ID Application: Example Corp (TEAM123456)\"";
        var d = Diagnose(FindIdentity(lines, lines), FindIdentity(lines, lines), installer: true);
        Assert.Equal(DeveloperIdState.Available, d.Application.State);
        Assert.Equal(DeveloperIdState.NotPresent, d.Installer.State);
        Assert.Contains("A ZIP or DMG of the signed, notarized app needs no installer certificate", d.Installer.Remedy);

        var both = lines + $"\n  2) {Installer} \"Developer ID Installer: Example Corp (TEAM123456)\"";
        Assert.Equal(DeveloperIdState.Available, Diagnose(FindIdentity(both, both), FindIdentity(both, both), installer: true).Installer.State);
    }

    [Fact]
    public void An_unreadable_keychain_is_unknown_not_absent()
    {
        var d = Diagnose("", "", toolProblem: "security find-identity -v failed: SecKeychainSearchCopyNext: The specified keychain could not be found.");
        Assert.Equal(DeveloperIdState.KeychainUnavailable, d.Application.State);
        Assert.Contains("could not be found", d.Application.Detail);
    }

    [Fact]
    public async Task Reading_is_read_only_and_reports_keychains_that_are_not_searched()
    {
        var folder = Path.Combine(Path.GetTempPath(), "hcg-kc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "login.keychain-db"), "");
        File.WriteAllText(Path.Combine(folder, "signing.keychain-db"), "");
        try
        {
            var login = Path.Combine(folder, "login.keychain-db");
            var runner = new RecordingProcessRunner(spec => spec.Arguments switch
            {
                ["list-keychains", "-d", "user"] => (0, $"    \"{login}\"\n", ""),
                ["find-certificate", ..] => (44, "", "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain."),
                ["show-keychain-info", _] => (0, "Keychain \"login\" no-timeout", ""),
                _ => (0, FindIdentity("", ""), ""),
            });
            var d = await DeveloperIdDiagnostics.ReadAsync(runner, false, CancellationToken.None, folder);
            Assert.Equal(DeveloperIdState.NotPresent, d.Application.State);   // find-certificate's "not found" is not a keychain failure
            Assert.Contains(d.Keychains, k => !k.Searched && k.Path.EndsWith("signing.keychain-db"));
            Assert.Contains("not searched: signing.keychain-db", d.Application.Detail);
            Assert.All(runner.Calls, c => Assert.Equal("/usr/bin/security", c.Executable));
            Assert.DoesNotContain(runner.Calls, c => c.Arguments.Any(a => a is "import" or "delete-certificate" or "delete-identity" or "add-certificates" or "set-key-partition-list"));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Real_find_identity_output_with_reasons_in_one_section_is_parsed_once_per_identity()
    {
        var all = FindIdentity($"  1) {Dev} \"Apple Development: Jane Doe (ABCDE12345)\"\n  2) {DevId} \"Developer ID Application: Example Corp (TEAM123456)\" (CSSMERR_TP_CERT_EXPIRED)",
            $"  1) {Dev} \"Apple Development: Jane Doe (ABCDE12345)\"");
        var parsed = DeveloperIdDiagnostics.ParseAllIdentities(all);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("CSSMERR_TP_CERT_EXPIRED", parsed.Single(p => p.Sha1 == DevId).InvalidReason);
        Assert.Null(parsed.Single(p => p.Sha1 == Dev).InvalidReason);
        Assert.Equal(AppleCertificateKind.DeveloperIdApplication, parsed.Single(p => p.Sha1 == DevId).Kind);
    }

    // ───────────── Notary credentials (checked separately from signing; no App Store Connect record) ─────────────

    [Theory]
    [InlineData(true, false, "", NotaryProfileState.Works)]
    [InlineData(false, false, "Error: No Keychain password item found for profile: HCG", NotaryProfileState.NotStored)]
    [InlineData(false, false, "Error: HTTP status code: 401. Invalid credentials. Username or password is incorrect.", NotaryProfileState.Rejected)]
    [InlineData(false, false, "Error: HTTP status code: 403. A required agreement is missing or has expired.", NotaryProfileState.AgreementMissing)]
    [InlineData(false, false, "Error: The Internet connection appears to be offline. (NSURLErrorDomain -1009)", NotaryProfileState.Unreachable)]
    [InlineData(false, true, "", NotaryProfileState.Unreachable)]
    [InlineData(false, false, "Error: something new", NotaryProfileState.Failed)]
    public void Notary_answers_are_classified_from_notarytool_own_output(bool ok, bool timedOut, string output, NotaryProfileState state)
    {
        var (s, detail) = NotaryProfileCheck.Classify("Hakmi Capital Group", ok, timedOut, output);
        Assert.Equal(state, s);
        if (state is NotaryProfileState.NotStored or NotaryProfileState.Failed)
        {
            Assert.Contains("xcrun notarytool store-credentials \"Hakmi Capital Group\"", detail);
            Assert.Contains("No App Store Connect app record is needed", detail);
        }
    }
}
