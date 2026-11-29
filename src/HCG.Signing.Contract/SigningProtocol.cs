using System.Text.Json;
using System.Text.Json.Serialization;

namespace HCG.Signing.Contract;

/// <summary>
/// <c>hcg-signing/1</c>: the local signing interface HCG Executable Maker exposes to other HCG apps (HCG Signing Studio).
/// <list type="bullet">
/// <item><c>HCGExecutableMaker --signing-api capabilities</c> prints one <see cref="Capabilities"/> JSON object.</item>
/// <item><c>HCGExecutableMaker --signing-api run --request &lt;request.json&gt; [--stdin-control]</c> runs one
/// <see cref="SigningRequest"/> and writes JSON Lines events (<see cref="SigningEvent"/>) to standard output; the last
/// event is a <c>result</c> or an <c>error</c>. With <c>--stdin-control</c> a line <c>cancel</c> on standard input, or
/// standard input closing, cancels the run.</item>
/// </list>
/// The client starts Maker's executable directly with an argument list (never a shell). Requests carry data only — paths,
/// names and choices — which Maker validates and passes to its tools as argument lists too. Additive changes keep
/// <see cref="Major"/>; anything a 1.x client could misread bumps it.
/// </summary>
public static class SigningProtocol
{
    public const string Name = "hcg-signing";
    public const int Major = 1;
    public const int Minor = 0;
    public static string Id => $"{Name}/{Major}";
    public const string CommandFlag = "--signing-api";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>Indented, lenient: the reports written next to signed files.</summary>
    public static readonly JsonSerializerOptions Report = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>For events read by a client: unknown members are allowed (additive minor versions).</summary>
    public static readonly JsonSerializerOptions Lenient = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };
}

public enum SigningOperation { Inspect, Diagnose, Products, Preview, Sign, StoreHandoff }

public enum PlatformSupport { Supported, NotOnThisHost, NotYetExposed }

public sealed record PlatformCapability(string Platform, PlatformSupport Support, IReadOnlyList<string> Operations, string Detail);

/// <summary>What this Maker offers through the interface, and where it runs.</summary>
public sealed record Capabilities
{
    public required string Protocol { get; init; }
    public required int ProtocolMinor { get; init; }
    public required string MakerVersion { get; init; }
    public string? SourceCommit { get; init; }
    public required string Executable { get; init; }
    public required string Host { get; init; }
    public required IReadOnlyList<PlatformCapability> Platforms { get; init; }
    /// <summary>The Ship to Store command the client may run with the handoff's manifest (same integration as Maker).</summary>
    public required StoreUploadCommand StoreUpload { get; init; }
}

public sealed record StoreUploadCommand(string Flag, IReadOnlyList<string> Arguments, string Note);

/// <summary>One request. Exactly the block for <see cref="Operation"/> is used; paths must be absolute.</summary>
public sealed record SigningRequest
{
    public required string Protocol { get; init; }
    public required SigningOperation Operation { get; init; }
    public InspectRequest? Inspect { get; init; }
    public DiagnoseRequest? Diagnose { get; init; }
    public ProductsRequest? Products { get; init; }
    public SignRequest? Sign { get; init; }
    public StoreHandoffRequest? StoreHandoff { get; init; }
}

public sealed record InspectRequest(string Input);

public sealed record DiagnoseRequest(bool WantInstaller, string? NotaryProfile);

public sealed record ProductsRequest(string? Store);

/// <summary>Sign (or preview) an already-built macOS app with Maker's Sign an existing app pipeline.</summary>
public sealed record SignRequest
{
    public required string Input { get; init; }
    public string? InputChecksums { get; init; }
    public required string OutputDirectory { get; init; }
    /// <summary>Ad-hoc TEST signature: no certificate, never notarized, never offered for distribution.</summary>
    public bool TestSignature { get; init; }
    public string? IdentitySha1 { get; init; }
    public string? Entitlements { get; init; }
    public bool EntitlementsReviewed { get; init; }
    public bool MakePkg { get; init; }
    public bool MakeDmg { get; init; }
    public string? InstallerSha1 { get; init; }
    /// <summary>Notarization only when explicitly requested (a keychain profile name; the secret stays in the keychain).</summary>
    public string? NotaryProfile { get; init; }
    public string? ReleaseVersion { get; init; }
    public string? BuildNumber { get; init; }
    public string? SourceRepository { get; init; }
    public ProductSelection? Product { get; init; }
}

/// <summary>The product the client chose, as HCG's registry stated it (never typed-in ownership).</summary>
public sealed record ProductSelection(string ProductId, string? CentralId, string? Title, PublisherClaim Claim);

/// <summary>
/// Owner/publisher as HCG's registry states it. <see cref="Verified"/> is true only when the registry itself stated the
/// owner or publisher. It is a catalogue fact about the product; it never changes, and is recorded separately from, the
/// platform certificate's legal identity.
/// </summary>
public sealed record PublisherClaim(string? Owner, string? Publisher, bool Verified, string Source, string Statement);

public sealed record StoreHandoffRequest
{
    /// <summary>The folder a sign run wrote: its Studio report and files are read from there, and the handoff
    /// (store-submission.json, signing-handoff.json) is written there, next to the files it names.</summary>
    public required string SignedOutput { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    public required string ProductId { get; init; }
    public string? EditionId { get; init; }
    public required string ReleaseVersion { get; init; }
    public required string BuildNumber { get; init; }
    public string Channel { get; init; } = "beta";
    public IReadOnlyList<string> ReleaseNotes { get; init; } = [];
    public ProductSelection? Product { get; init; }
}

public enum EventType { Log, Step, Progress, Result, Error }

/// <summary>One JSON Lines event. <see cref="Result"/> carries the operation's JSON result.</summary>
public sealed record SigningEvent
{
    public required EventType Type { get; init; }
    public string? Text { get; init; }
    public string? Step { get; init; }
    public string? Status { get; init; }
    public double? Fraction { get; init; }
    public string? Code { get; init; }
    public JsonElement? Result { get; init; }
}

/// <summary>The platform signer, read from the signed bytes — separate from any publisher label.</summary>
public sealed record PlatformSigner
{
    public required string Kind { get; init; }
    public string? CertificateSubject { get; init; }
    public string? TeamId { get; init; }
    public string? CertificateSha1 { get; init; }
    public string? CertificateSha256 { get; init; }
    public IReadOnlyList<string> AuthorityChain { get; init; } = [];
    public bool TestSignature { get; init; }
    public required string Statement { get; init; }
}

public sealed record SignedFile(string Path, string Sha256, long Size, string? Passport);

public sealed record SignResult
{
    public required bool Succeeded { get; init; }
    public required bool TestSignature { get; init; }
    public string? SignedApp { get; init; }
    public required IReadOnlyList<StepOutcome> Steps { get; init; }
    public required IReadOnlyList<SignedFile> Files { get; init; }
    public string? Report { get; init; }
    public string? StudioReport { get; init; }
    public PlatformSigner? Signer { get; init; }
    public ProductSelection? Product { get; init; }
    public IReadOnlyList<string> ReadyForStore { get; init; } = [];
    public string? StoreNote { get; init; }
    public string? SourceCommit { get; init; }
}

public sealed record StepOutcome(string Name, string Status, string Detail);

public sealed record StoreHandoffResult
{
    public required string Manifest { get; init; }
    public required string Handoff { get; init; }
    public required bool TestSignature { get; init; }
    public required bool Publishes { get; init; }
    public required string UploadPolicy { get; init; }
    public required IReadOnlyList<SignedFile> Files { get; init; }
}
