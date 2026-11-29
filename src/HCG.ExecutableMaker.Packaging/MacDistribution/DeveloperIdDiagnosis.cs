using System.Text.RegularExpressions;
using HCG.ExecutableMaker.Core;
using HCG.ExecutableMaker.Domain;

namespace HCG.ExecutableMaker.Packaging.MacDistribution;

/// <summary>Why a Developer ID identity can or cannot be used on this Mac.</summary>
public enum DeveloperIdState
{
    /// <summary>A valid identity (certificate, its private key, a trusted chain, not expired) is in the keychain search list.</summary>
    Available,
    /// <summary>No certificate of this kind is in any searched keychain.</summary>
    NotPresent,
    /// <summary>The certificate is in a keychain, but its private key is not on this Mac.</summary>
    CertificateWithoutPrivateKey,
    Expired,
    /// <summary>macOS cannot build a trusted chain (usually the Developer ID intermediate is missing, or trust was changed).</summary>
    NotTrusted,
    Revoked,
    /// <summary>The identity exists but macOS reports another problem (its own code is shown).</summary>
    Invalid,
    /// <summary>The keychain could not be read (the security tool failed), so presence is unknown.</summary>
    KeychainUnavailable,
    /// <summary>Not needed for what was chosen (no signed .pkg).</summary>
    NotNeeded,
}

public sealed record DeveloperIdFinding(AppleCertificateKind Kind, DeveloperIdState State, string Title, string Detail, string? Remedy);

/// <summary>One identity <c>security find-identity</c> lists (valid or not, with macOS's reason when not).</summary>
public sealed record ListedIdentity(string Sha1, string Name, AppleCertificateKind Kind, string? InvalidReason);

/// <summary>A certificate <c>security find-certificate</c> lists (with or without a private key).</summary>
public sealed record ListedCertificate(string Sha1, string Name, string? Keychain, string? Sha256 = null);

public sealed record KeychainState(string Path, bool Searched, string? Problem);

/// <summary>
/// What this Mac has for Developer ID distribution, read without changing anything (no certificate is created, revoked
/// or exported; no key is touched): the keychain search list, every identity <c>security find-identity</c> lists with
/// macOS's reason for an invalid one, and the Developer ID certificates <c>security find-certificate</c> sees. It tells
/// "absent" from "certificate without its private key", "expired", "not trusted", "revoked", "keychain unreadable" and
/// "present but not recognised", and never treats another certificate (Apple Development) as a substitute.
/// </summary>
public sealed record DeveloperIdDiagnosis
{
    public required DeveloperIdFinding Application { get; init; }
    public required DeveloperIdFinding Installer { get; init; }
    /// <summary>Valid identities of other kinds, each with why it cannot sign for distribution outside the Mac App Store.</summary>
    public IReadOnlyList<string> OtherIdentities { get; init; } = [];
    public IReadOnlyList<KeychainState> Keychains { get; init; } = [];
    public bool IntermediatePresent { get; init; }
    public IReadOnlyList<string> Evidence { get; init; } = [];

    public bool ApplicationReady => Application.State == DeveloperIdState.Available;

    /// <summary>One plain line for a blocked plan: the pipeline has not started; nothing was signed or sent to Apple.</summary>
    public string Summary => $"{Application.Title}. {Application.Detail}";

    public IEnumerable<string> Lines()
    {
        foreach (var f in new[] { Application, Installer })
        {
            yield return $"{f.Title}: {f.Detail}";
            if (f.Remedy is { } r) yield return "  What to do: " + r;
        }
        foreach (var o in OtherIdentities) yield return o;
        foreach (var k in Keychains.Where(k => k.Problem is not null || !k.Searched)) yield return $"Keychain {k.Path}: {k.Problem ?? "not in the keychain search list, so its identities are not offered"}";
    }
}

public static partial class DeveloperIdDiagnostics
{
    public const string CreateApplication =
        "Create a Developer ID Application certificate on this Mac: Xcode › Settings › Accounts › (your team) › Manage Certificates › + › " +
        "Developer ID Application. Xcode creates the private key in your login keychain. Alternatively, use developer.apple.com › " +
        "Certificates, Identifiers & Profiles › Certificates › + › Developer ID Application, with a certificate signing request from " +
        "Keychain Access on this Mac. Apple requires the team's Account Holder role to create Developer ID certificates (up to five of each " +
        "type per team) and a paid Apple Developer Program membership. No App Store Connect app record is involved. Then press Refresh certificates.";

    public const string CreateInstaller =
        "Only needed for a signed .pkg: create a Developer ID Installer certificate the same way (Manage Certificates › + › " +
        "Developer ID Installer). A ZIP or DMG of the signed, notarized app needs no installer certificate.";

    public const string Intermediate =
        "Add Apple's \"Developer ID - G2\" intermediate certificate from apple.com/certificateauthority (double-click it to add it to the login keychain). " +
        "If it is present, open the certificate in Keychain Access › Trust and set it back to \"Use System Defaults\".";

    /// <summary>Reads everything the diagnosis needs. Read-only; each command is bounded.</summary>
    public static async Task<DeveloperIdDiagnosis> ReadAsync(IProcessRunner runner, bool wantInstaller, CancellationToken ct, string? keychainFolder = null)
    {
        async Task<(bool Ok, string Out, string Err)> Run(params string[] args)
        {
            try
            {
                var (r, o, e) = await runner.CaptureAsync(new ProcessSpec { Executable = "/usr/bin/security", Arguments = args, Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false);
                return (r.Succeeded, o, e);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (false, "", ex.Message); }
        }
        var searchList = await Run("list-keychains", "-d", "user").ConfigureAwait(false);
        var all = await Run("find-identity").ConfigureAwait(false);
        var valid = await Run("find-identity", "-v").ConfigureAwait(false);
        // find-certificate exits 44 when nothing matches: that is "no certificate", not a keychain failure.
        var certs = await Run("find-certificate", "-a", "-Z", "-c", "Developer ID").ConfigureAwait(false);
        var searched = ParseKeychainList(searchList.Out);
        var keychains = new List<KeychainState>();
        foreach (var k in searched)
        {
            var info = await Run("show-keychain-info", k).ConfigureAwait(false);
            keychains.Add(new KeychainState(k, true, info.Ok ? null : KeychainProblem(info.Err + info.Out)));
        }
        var folder = keychainFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Keychains");
        try
        {
            if (Directory.Exists(folder))
                foreach (var f in Directory.EnumerateFiles(folder, "*.keychain-db").Concat(Directory.EnumerateFiles(folder, "*.keychain")))
                    if (!searched.Any(s => string.Equals(Path.GetFullPath(s), Path.GetFullPath(f), StringComparison.Ordinal)))
                        keychains.Add(new KeychainState(f, false, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var toolProblem = !valid.Ok ? $"security find-identity -v failed: {Last(valid.Err + valid.Out)}"
            : !all.Ok ? $"security find-identity failed: {Last(all.Err + all.Out)}"
            : !searchList.Ok ? $"security list-keychains failed: {Last(searchList.Err + searchList.Out)}" : null;
        return Diagnose(ParseAllIdentities(valid.Out), ParseAllIdentities(all.Out), ParseCertificates(certs.Ok ? certs.Out : ""), keychains, toolProblem, wantInstaller);
    }

    /// <summary>The diagnosis from parsed tool output (pure; tested without a Mac).</summary>
    public static DeveloperIdDiagnosis Diagnose(IReadOnlyList<ListedIdentity> validIdentities, IReadOnlyList<ListedIdentity> allIdentities,
        IReadOnlyList<ListedCertificate> certificates, IReadOnlyList<KeychainState> keychains, string? toolProblem, bool wantInstaller)
    {
        var validShas = validIdentities.Select(i => i.Sha1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var intermediate = certificates.Any(c => c.Name.StartsWith("Developer ID Certification Authority", StringComparison.Ordinal));
        var lockedOrUnreadable = keychains.Where(k => k.Searched && k.Problem is not null).ToList();

        DeveloperIdFinding Find(AppleCertificateKind kind, string label, string create)
        {
            var valid = validIdentities.Where(i => i.Kind == kind).ToList();
            if (valid.Count > 0)
                return new(kind, DeveloperIdState.Available, $"{label}: available", string.Join("; ", valid.Select(v => $"\"{v.Name}\" ({v.Sha1[..8]}…)")), null);
            if (toolProblem is not null)
                return new(kind, DeveloperIdState.KeychainUnavailable, $"{label}: unknown — the keychain could not be read", toolProblem,
                    "Check that the login keychain is unlocked (Keychain Access › File › Unlock) and that the security tool runs in Terminal: security find-identity -v");
            var invalid = allIdentities.Where(i => i.Kind == kind && !validShas.Contains(i.Sha1)).ToList();
            if (invalid.Count > 0)
            {
                var first = invalid[0];
                var (state, why, remedy) = Reason(first.InvalidReason, intermediate, create);
                return new(kind, state, $"{label}: present but {why}", $"\"{first.Name}\" ({first.Sha1[..8]}…) — macOS reports {first.InvalidReason ?? "it as not valid"}." +
                    (invalid.Count > 1 ? $" {invalid.Count - 1} more of this kind, also not valid." : ""), remedy);
            }
            var certOnly = certificates.Where(c => AppleCertificateNames.Classify(c.Name) == kind).ToList();
            if (certOnly.Count > 0)
            {
                var c = certOnly[0];
                return new(kind, DeveloperIdState.CertificateWithoutPrivateKey, $"{label}: certificate found, private key missing",
                    $"\"{c.Name}\" is in {c.Keychain ?? "a keychain"}, but its private key is not on this Mac, so it cannot sign.",
                    "The private key exists only on the Mac whose certificate signing request created the certificate. There, export the " +
                    "certificate together with its key as a .p12 (Keychain Access › My Certificates › right-click › Export) and import it here; " +
                    "or create a new certificate on this Mac. " + create);
            }
            // A valid identity whose name says Developer ID but that Maker classified otherwise (never expected; shown, not hidden).
            var misread = validIdentities.FirstOrDefault(i => i.Kind == AppleCertificateKind.Other && i.Name.Contains(kind == AppleCertificateKind.DeveloperIdApplication ? "Developer ID Application" : "Developer ID Installer", StringComparison.OrdinalIgnoreCase));
            if (misread is not null)
                return new(kind, DeveloperIdState.Invalid, $"{label}: an identity was found but not recognised",
                    $"\"{misread.Name}\" ({misread.Sha1[..8]}…) looks like a {label} identity, but Executable Maker did not recognise its name. Report this; it is not offered.", null);
            var unsearched = keychains.Where(k => !k.Searched).Select(k => Path.GetFileName(k.Path)).ToList();
            return new(kind, DeveloperIdState.NotPresent, $"{label}: not on this Mac",
                $"No {label} certificate is in the keychains macOS searches ({Plural(keychains.Count(k => k.Searched), "keychain")})" +
                (lockedOrUnreadable.Count > 0 ? $"; {string.Join(", ", lockedOrUnreadable.Select(k => Path.GetFileName(k.Path)))} could not be read" : "") +
                (unsearched.Count > 0 ? $"; not searched: {string.Join(", ", unsearched)}" : "") + ".",
                create);
        }

        var app = Find(AppleCertificateKind.DeveloperIdApplication, "Developer ID Application", CreateApplication);
        var installer = wantInstaller
            ? Find(AppleCertificateKind.DeveloperIdInstaller, "Developer ID Installer", CreateInstaller)
            : new DeveloperIdFinding(AppleCertificateKind.DeveloperIdInstaller, DeveloperIdState.NotNeeded, "Developer ID Installer: not needed",
                "No signed .pkg was chosen. The app ZIP or DMG is signed with Developer ID Application and notarized; no installer certificate is involved.", null);

        var others = validIdentities.Where(i => i.Kind is not (AppleCertificateKind.DeveloperIdApplication or AppleCertificateKind.DeveloperIdInstaller))
            .Select(i => $"Also in the keychain: \"{i.Name}\" — {SubstituteNote(i.Kind)}").ToList();
        return new DeveloperIdDiagnosis
        {
            Application = app, Installer = installer, OtherIdentities = others, Keychains = keychains, IntermediatePresent = intermediate,
            Evidence = [.. allIdentities.Select(i => $"{i.Sha1[..8]}… \"{i.Name}\"{(i.InvalidReason is { } r ? $" ({r})" : validShas.Contains(i.Sha1) ? " (valid)" : "")}"),
                        .. certificates.Select(c => $"certificate {c.Sha1[..8]}… \"{c.Name}\" in {c.Keychain ?? "?"}")],
        };
    }

    private static (DeveloperIdState, string, string) Reason(string? code, bool intermediatePresent, string create) => code switch
    {
        "CSSMERR_TP_CERT_EXPIRED" => (DeveloperIdState.Expired, "expired",
            "Create a new certificate for new signing: " + create + " Apps signed while it was valid keep running (Apple); a .pkg signed with an expired Developer ID Installer certificate must be re-signed."),
        "CSSMERR_TP_CERT_REVOKED" => (DeveloperIdState.Revoked, "revoked", "Apple revoked this certificate. Create a new one: " + create),
        "CSSMERR_TP_NOT_TRUSTED" => (DeveloperIdState.NotTrusted, "not trusted",
            (intermediatePresent ? "The Developer ID intermediate is present, so its trust setting was probably changed. " : "The Developer ID intermediate certificate is missing. ") + Intermediate),
        "CSSMERR_TP_CERT_NOT_VALID_YET" => (DeveloperIdState.Invalid, "not valid yet", "Check this Mac's date and time (System Settings › General › Date & Time)."),
        _ => (DeveloperIdState.Invalid, "not valid", "Open it in Keychain Access to see why; if it cannot be repaired, create a new one: " + create),
    };

    private static string SubstituteNote(AppleCertificateKind kind) => kind switch
    {
        AppleCertificateKind.Development => "for running your own builds on registered devices; it cannot sign an app for distribution outside the Mac App Store (that needs Developer ID Application).",
        AppleCertificateKind.AppleDistribution or AppleCertificateKind.MacAppDistribution => "for the App Store; it cannot sign for distribution outside it (that needs Developer ID Application).",
        AppleCertificateKind.MacInstallerDistribution => "for Mac App Store installer packages; not a Developer ID Installer.",
        _ => "not a Developer ID identity.",
    };

    /// <summary>Every identity in <c>security find-identity</c> output (both sections), with macOS's reason when it is not valid.</summary>
    public static IReadOnlyList<ListedIdentity> ParseAllIdentities(string output)
    {
        var list = new List<ListedIdentity>();
        foreach (Match m in AnyIdentity().Matches(output))
        {
            var sha = m.Groups["sha"].Value;
            var reason = m.Groups["reason"].Success ? m.Groups["reason"].Value : null;
            var existing = list.FindIndex(i => i.Sha1 == sha);
            if (existing >= 0) { if (reason is not null && list[existing].InvalidReason is null) list[existing] = list[existing] with { InvalidReason = reason }; continue; }
            var name = m.Groups["name"].Value;
            list.Add(new ListedIdentity(sha, name, AppleCertificateNames.Classify(name), reason));
        }
        return list;
    }

    /// <summary>Certificates in <c>security find-certificate -a -Z</c> output (SHA-1, label, keychain).</summary>
    public static IReadOnlyList<ListedCertificate> ParseCertificates(string output)
    {
        var list = new List<ListedCertificate>();
        string? sha = null, sha256 = null, keychain = null, label = null, alias = null;
        void Flush()
        {
            if (sha is not null && (label ?? alias) is { } n && list.All(c => c.Sha1 != sha)) list.Add(new ListedCertificate(sha, n, keychain, sha256));
            sha = sha256 = keychain = label = alias = null;
        }
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("SHA-256 hash:", StringComparison.Ordinal)) { Flush(); sha256 = line["SHA-256 hash:".Length..].Trim(); continue; }
            if (line.StartsWith("SHA-1 hash:", StringComparison.Ordinal)) { if (sha is not null) Flush(); sha = line["SHA-1 hash:".Length..].Trim(); continue; }
            if (line.StartsWith("keychain:", StringComparison.Ordinal)) { keychain = line["keychain:".Length..].Trim().Trim('"'); continue; }
            if (Attribute().Match(line) is { Success: true } a)
            {
                if (a.Groups["key"].Value == "labl") label = a.Groups["value"].Value;
                else if (a.Groups["key"].Value == "alis") alias = a.Groups["value"].Value;
            }
        }
        Flush();
        return list;
    }

    /// <summary>Paths in <c>security list-keychains</c> output.</summary>
    public static IReadOnlyList<string> ParseKeychainList(string output) =>
        output.Split('\n').Select(l => l.Trim().Trim('"')).Where(l => l.Length > 0).ToList();

    /// <summary>A keychain failure in words, from the security tool's own message (never guessed).</summary>
    public static string KeychainProblem(string output)
    {
        var o = Last(output);
        if (o.Contains("could not be found", StringComparison.OrdinalIgnoreCase) || o.Contains("No such keychain", StringComparison.OrdinalIgnoreCase))
            return "the keychain file is missing (" + o + ")";
        if (o.Contains("interaction is not allowed", StringComparison.OrdinalIgnoreCase) || o.Contains("-25308", StringComparison.Ordinal))
            return "macOS needs your password to open it (it is locked): " + o;
        return "could not be read: " + o;
    }

    private static string Last(string s) => s.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "(no message)";
    private static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";

    [GeneratedRegex(@"^\s*\d+\)\s+(?<sha>[0-9A-F]{40})\s+""(?<name>[^""]+)""(?:\s+\((?<reason>[^)]+)\))?", RegexOptions.Multiline)]
    private static partial Regex AnyIdentity();

    [GeneratedRegex(@"^""(?<key>[a-z]{4})""<blob>=""(?<value>[^""]*)""$")]
    private static partial Regex Attribute();
}
