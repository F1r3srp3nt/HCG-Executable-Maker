using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HCG.ExecutableMaker.Account.Store;
using HCG.ExecutableMaker.Core;

namespace HCG.ExecutableMaker.BuildEngine.Distribution;

/// <summary>
/// The release's <c>hcg.privacy-manifest</c> v1 (HCG Store Privacy Centre contract, section 3): what Executable Maker
/// detected in the release's files, marked <c>origin: "automated"</c>. It holds facts only. It never describes the
/// product's privacy in prose and never classifies a privacy topic: that is the product's privacy declaration, which
/// people write, review and approve in HCG Store.
/// <para>
/// <c>detected</c> holds a list only when at least one file gave it. An absent list means "not detected", never "none".
/// </para>
/// </summary>
public static partial class PrivacyManifest
{
    public const string Format = "hcg.privacy-manifest";
    public const int FormatVersion = 1;
    public const string Tool = "HCG Executable Maker";
    private const int MaxNotes = 40, MaxNoteLength = 500;

    // HCG Store's inventory limits (hcg.privacy-declaration v1): entries per list and characters per entry.
    private static readonly IReadOnlyDictionary<string, (int Count, int Length)> Limits = new Dictionary<string, (int, int)>
    {
        ["permissions"] = (100, 200), ["networkHosts"] = (200, 253), ["dependencies"] = (400, 200),
    };

    /// <summary>Null when <paramref name="version"/> is empty or a <c>major.minor</c> declaration version; otherwise why not.</summary>
    public static string? DeclarationVersionProblem(string? version) =>
        string.IsNullOrWhiteSpace(version) || DeclarationVersionRe().IsMatch(version.Trim()) ? null
            : $"Privacy declaration version \"{version.Trim()}\" is not major.minor (for example 1.0).";

    /// <summary>Builds the manifest from the files' detected facts. <paramref name="declarationVersion"/> is what the
    /// publisher typed (the declaration they believe covers this build); omitted when empty.</summary>
    public static JsonObject Build(IReadOnlyList<StoreArtifactCandidate> files, string? declarationVersion)
    {
        if (DeclarationVersionProblem(declarationVersion) is { } problem) throw new InvalidOperationException(problem);
        var notes = new List<string>();
        var detected = new JsonObject();
        foreach (var (kind, (maxCount, maxLength)) in Limits)
        {
            var given = files.Select(f => (f.FileName, List: Pick(f.Privacy, kind))).Where(x => x.List is not null).ToList();
            if (given.Count == 0) continue;
            var values = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (_, list) in given)
                foreach (var v in list!)
                {
                    var value = kind == "networkHosts" ? v.ToLowerInvariant() : v;
                    if (value.Length <= maxLength) values.Add(value);
                    else notes.Add($"{kind}: \"{value[..40]}…\" is longer than {maxLength} characters and is not listed");
                }
            if (values.Count > maxCount)
            {
                notes.Add($"{kind}: {values.Count} found, more than the {maxCount} a privacy manifest holds; the list is omitted (not detected)");
                continue;
            }
            detected[kind] = new JsonArray(values.Select(v => (JsonNode?)v).ToArray());
        }
        foreach (var f in files)
        {
            if (f.Privacy is null) notes.Add($"{f.FileName}: not examined for privacy facts");
            else foreach (var n in f.Privacy.Notes) notes.Add($"{f.FileName}: {n}");
        }
        var manifest = new JsonObject
        {
            ["format"] = Format,
            ["formatVersion"] = FormatVersion,
            ["generatedBy"] = new JsonObject { ["tool"] = Tool, ["version"] = HostInfo.ProductVersion, ["origin"] = "automated" },
        };
        if (declarationVersion is { } dv && dv.Trim().Length > 0) manifest["declarationVersion"] = dv.Trim();
        manifest["detected"] = detected;
        // Bounded like HCG Store's other privacy fields (at most 40 notes of 500 characters); nothing is dropped silently.
        if (notes.Count > MaxNotes) notes = [.. notes.Take(MaxNotes - 1), $"{notes.Count - (MaxNotes - 1)} more notes are not listed"];
        manifest["notes"] = new JsonArray(notes.Select(n => (JsonNode?)(n.Length <= MaxNoteLength ? n : n[..(MaxNoteLength - 1)] + "…")).ToArray());
        return manifest;
    }

    private static IReadOnlyList<string>? Pick(PrivacyFacts? f, string kind) => kind switch
    {
        "permissions" => f?.Permissions,
        "networkHosts" => f?.NetworkHosts,
        _ => f?.Dependencies,
    };

    /// <summary>A copy of <paramref name="manifest"/> with the publisher's declaration version (removed when empty).</summary>
    public static JsonObject WithDeclarationVersion(JsonObject manifest, string? declarationVersion)
    {
        if (DeclarationVersionProblem(declarationVersion) is { } problem) throw new InvalidOperationException(problem);
        var copy = manifest.DeepClone().AsObject();
        copy.Remove("declarationVersion");
        if (declarationVersion is { } dv && dv.Trim().Length > 0) copy["declarationVersion"] = dv.Trim();
        return copy;
    }

    /// <summary>
    /// The <c>privacy</c> member of a store-submission.json, or null when the manifest has none (made by an older
    /// Executable Maker). A member that is not an <c>hcg.privacy-manifest</c> v1 is refused.
    /// </summary>
    public static JsonObject? FromSubmission(JsonObject submission)
    {
        if (submission["privacy"] is not { } node) return null;
        if (node is not JsonObject p || (string?)p["format"] != Format || p["formatVersion"] is not JsonValue v || !v.TryGetValue<int>(out var fv) || fv != FormatVersion)
            throw new InvalidOperationException($"The submission manifest's privacy member is not an {Format} v{FormatVersion}.");
        if (p["generatedBy"]?["origin"] is not JsonValue o || (string?)o != "automated")
            throw new InvalidOperationException("The submission manifest's privacy member must be generatedBy origin \"automated\".");
        return p.DeepClone().AsObject();
    }

    /// <summary>One line per detected list, for the page and the command line ("not detected" for an absent list).</summary>
    public static IReadOnlyList<string> Summary(JsonObject manifest)
    {
        var d = manifest["detected"] as JsonObject;
        string List(string kind, string label) => d?[kind] is JsonArray a
            ? $"{label}: {(a.Count == 0 ? "none found" : string.Join(", ", a.Select(x => (string?)x)))}"
            : $"{label}: not detected";
        return
        [
            List("permissions", "Permissions and entitlements"),
            List("networkHosts", "Network hosts"),
            List("dependencies", "Dependencies"),
            manifest["declarationVersion"] is { } dv ? $"Declaration version you named: {dv}" : "Declaration version: not named",
        ];
    }

    [GeneratedRegex(@"^\d{1,4}\.\d{1,4}$")] private static partial Regex DeclarationVersionRe();
}

public enum ReleasePrivacyState
{
    /// <summary>HCG Store answered with the release privacy status.</summary>
    Reported,
    /// <summary>404: this Store has no privacy declarations yet. Nothing is assumed.</summary>
    Unsupported,
    /// <summary>Another refusal or failure; the status is unknown. The upload is not blocked by it.</summary>
    Failed,
}

/// <summary>
/// The release privacy status as HCG Store answered it, or why it is unknown. Executable Maker shows it and never
/// decides it: coverage, renewed review and the gate are HCG Store's, and approval is a person's in HCG Store.
/// </summary>
public sealed record ReleasePrivacyOutcome(ReleasePrivacyState State, StoreReleasePrivacy? Status, string? Problem)
{
    public const string UnsupportedText = "Privacy status unknown: this Store does not support privacy declarations yet.";
    public const string ApprovalText = "Privacy declarations are approved by a person in HCG Store. Executable Maker never approves them and never sets their content or status.";

    /// <summary>Posts the manifest after <c>releases.create</c>. Never throws for a Store answer: the upload continues.</summary>
    public static async Task<ReleasePrivacyOutcome> PostAsync(HcgStoreClient client, string releaseId, JsonObject manifest, long? revision, CancellationToken ct)
    {
        try { return Checked(releaseId, await client.PostPrivacyManifestAsync(releaseId, manifest, revision, ct).ConfigureAwait(false)); }
        catch (HcgStoreException ex) when (IsMissingEndpoint(ex)) { return new(ReleasePrivacyState.Unsupported, null, null); }
        catch (HcgStoreException ex) { return new(ReleasePrivacyState.Failed, null, $"HCG Store did not record the privacy manifest: {ex.Message} ({ex.Code}, HTTP {ex.Status})."); }
    }

    /// <summary>The status of an existing release. Never throws for a Store answer.</summary>
    public static async Task<ReleasePrivacyOutcome> GetAsync(HcgStoreClient client, string releaseId, CancellationToken ct)
    {
        try { return Checked(releaseId, await client.ReleasePrivacyAsync(releaseId, ct).ConfigureAwait(false)); }
        catch (HcgStoreException ex) when (IsMissingEndpoint(ex)) { return new(ReleasePrivacyState.Unsupported, null, null); }
        catch (HcgStoreException ex) { return new(ReleasePrivacyState.Failed, null, $"The privacy status could not be read: {ex.Message} ({ex.Code}, HTTP {ex.Status})."); }
    }

    /// <summary>
    /// 404 from a Store without the endpoint. A Store that has it answers an unknown release with 404 <c>unknown_release</c>:
    /// that is a problem with the release, not a missing feature, so it is not reported as "unsupported".
    /// </summary>
    public static bool IsMissingEndpoint(HcgStoreException ex) => ex.Status == 404 && ex.Code != "unknown_release";

    /// <summary>An answer that does not name this release is not a privacy status: nothing is assumed from it.</summary>
    private static ReleasePrivacyOutcome Checked(string releaseId, StoreReleasePrivacy status) =>
        status.ReleaseId == releaseId
            ? new(ReleasePrivacyState.Reported, status, null)
            : new(ReleasePrivacyState.Failed, null, $"HCG Store's answer is not a privacy status for release {releaseId}; the privacy status is unknown.");

    /// <summary>success (covered, no review needed) · warning (review required) · neutral (unknown) · error (not recorded).</summary>
    public string Tone => State switch
    {
        ReleasePrivacyState.Reported when Status!.ReviewRequired => "warning",
        ReleasePrivacyState.Reported when Status!.Covered => "success",
        ReleasePrivacyState.Reported => "info",
        ReleasePrivacyState.Unsupported => "neutral",
        _ => "error",
    };

    public string Headline => State switch
    {
        ReleasePrivacyState.Reported when Status!.ReviewRequired => "Privacy review required",
        ReleasePrivacyState.Reported when Status!.Covered => "Privacy declaration covers this release",
        ReleasePrivacyState.Reported => "No covering privacy declaration",
        ReleasePrivacyState.Unsupported => "Privacy status unknown",
        _ => "Privacy status not available",
    };

    public IReadOnlyList<string> Lines()
    {
        if (State == ReleasePrivacyState.Unsupported) return [UnsupportedText, "Nothing is blocked by Executable Maker; HCG Store's own gate decides at approval."];
        if (State == ReleasePrivacyState.Failed) return [Problem ?? "The privacy status is unknown.", "Nothing is blocked by Executable Maker; HCG Store's own gate decides at approval."];
        var s = Status!;
        var lines = new List<string>();
        if (s.Covered && s.Declaration is { } d)
            lines.Add($"Declaration: approved privacy declaration {d.DeclarationVersion ?? "?"} ({d.Id ?? "no ID stated"}, {d.Status ?? "status not stated"}) covers this release.");
        else if (s.Declaration is { } other)
            lines.Add($"Declaration: privacy declaration {other.DeclarationVersion ?? "?"} ({other.Id ?? "no ID stated"}, {other.Status ?? "status not stated"}) exists but does not cover this release.");
        else lines.Add("Declaration: no approved privacy declaration covers this release.");
        foreach (var r in s.CoverageReasons) lines.Add("  • " + r);
        if (s.ReviewRequired)
        {
            lines.Add("Renewed privacy review required:");
            foreach (var r in s.Reasons) lines.Add("  • " + r);
            foreach (var a in s.Changes?.Added ?? []) lines.Add($"  • added {KindName(a.Kind)}: {a.Value}");
        }
        else lines.Add("Renewed privacy review: not required.");
        if (s.Changes?.Removed is { Count: > 0 } removed)
            lines.Add("Listed in the declaration but not detected in this build: " + string.Join(", ", removed.Select(r => $"{KindName(r.Kind)} {r.Value}")));
        if (s.Required && s.ReviewRequired)
            lines.Add(s.Gate switch
            {
                "report" => "Privacy gate (report mode): HCG Store shows these as warnings when the release is approved.",
                "enforce" => "Privacy gate: HCG Store refuses approval and publication of this public release until a person approves a covering declaration.",
                var g => $"Privacy gate ({g ?? "mode not stated"}): HCG Store decides at approval.",
            });
        else if (!s.Required) lines.Add("The release does not ask for public eligibility; HCG Store applies the privacy gate to public releases.");
        lines.Add(s.Manifest is { Received: true } m
            ? $"Privacy manifest received by HCG Store{(m.At is { } at and > 0 ? " " + DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "")}{(m.GeneratedBy is { } gen ? $" (from {gen.Tool} {gen.Version}, {gen.Origin})" : "")}."
            : "HCG Store holds no privacy manifest for this release.");
        lines.Add(ApprovalText);
        return lines;
    }

    public string Text => Headline + "\n" + string.Join("\n", Lines());

    public static string KindName(string kind) => kind switch
    {
        "permissions" => "permission",
        "networkHosts" => "network host",
        "dependencies" => "dependency",
        _ => kind,
    };
}
