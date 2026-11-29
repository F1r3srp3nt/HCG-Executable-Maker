using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HCG.Signing.Contract;

namespace HCG.SigningStudio.Core;

/// <summary>
/// The first end-to-end path, without the window: import a macOS app → inspect it with Maker → test-sign a copy with
/// Maker's engine (ad-hoc TEST signature) → verify the copy and its files independently → prepare the Store draft
/// handoff (private, labelled TEST, kept out of public distribution). Used by <c>HCGSigningStudio --headless-slice</c>
/// and CI. Every step is Maker's; Studio only checks what came back against the files on disk.
/// </summary>
public sealed class VerticalSlice(MakerClient client, Action<string> log)
{
    public sealed record Outcome(bool Passed, IReadOnlyList<string> Checks, JsonElement? Sign, JsonElement? Handoff);

    public async Task<Outcome> RunAsync(string app, string entitlements, string output, string productId, string version, string build, CancellationToken ct)
    {
        var checks = new List<string>();
        var ok = true;
        void Check(bool condition, string what) { checks.Add((condition ? "PASS " : "FAIL ") + what); log((condition ? "✓ " : "✗ ") + what); ok &= condition; }
        void Event(SigningEvent e) { if (e.Type is EventType.Log or EventType.Step) log("  " + (e.Step is { } s ? $"[{e.Status}] {s}: {e.Text}" : e.Text)); }

        var inspect = await client.RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Inspect, Inspect = new InspectRequest(app) }, Event, ct);
        Check(inspect.GetProperty("problem").ValueKind == JsonValueKind.Null, $"Maker inspected {Path.GetFileName(app)}: {Str(inspect, "bundleIdentifier")} {Str(inspect, "shortVersion")} ({Str(inspect, "buildVersion")})");
        var inputSha = Str(inspect, "sha256");

        var sign = new SignRequest
        {
            Input = app, OutputDirectory = output, TestSignature = true, Entitlements = entitlements, EntitlementsReviewed = true,
            ReleaseVersion = version, BuildNumber = build,
            Product = new ProductSelection(productId, null, null, new PublisherClaim(null, null, false, "not verified",
                "Chosen for a TEST signature without HCG's registry; no owner or publisher is recorded.")),
        };
        var preview = await client.RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Preview, Sign = sign }, Event, ct);
        Check(preview.GetProperty("canRun").GetBoolean(), "Maker's preview allows the TEST signature" + Problems(preview));

        var result = await client.RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Sign, Sign = sign }, Event, ct);
        var r = result.Deserialize<SignResult>(SigningProtocol.Lenient)!;
        Check(r.Succeeded, "Maker signed a copy" + string.Concat(r.Steps.Where(s => s.Status == "Failed").Select(s => $" — {s.Name}: {s.Detail}")));
        Check(r.TestSignature && r.Signer is { TestSignature: true, Kind: "ad-hoc", CertificateSubject: null }, $"the signature is labelled TEST (ad-hoc, no certificate): {r.Signer?.Kind}");
        Check(r.ReadyForStore.Count == 0, "a TEST signature is never ready for public distribution");
        Check(r.SignedApp is { } sa && Directory.Exists(sa) && Path.GetFullPath(sa) != Path.GetFullPath(app), "the signed copy is a separate .app; the input is not changed");
        var nowSha = Str((await client.RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Inspect, Inspect = new InspectRequest(app) }, _ => { }, ct)), "sha256");
        Check(nowSha == inputSha, "the input app is byte-for-byte unchanged");
        foreach (var f in r.Files)
        {
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.Path))).ToLowerInvariant();
            Check(sha == f.Sha256, $"{Path.GetFileName(f.Path)}: SHA-256 on disk matches Maker's ({sha[..16]}…)");
            Check(f.Passport is { } pp && File.Exists(pp) && JsonNode.Parse(File.ReadAllText(pp))?["artifact"]?["sha256"]?.GetValue<string>() == sha,
                $"{Path.GetFileName(f.Path)}: Release Passport names these bytes");
        }
        Check(r.StudioReport is { } rep && File.Exists(rep), "the signing report records the signer, the TEST label and the product claim separately");
        Check(r.Product?.Claim is { Verified: false, Owner: null, Publisher: null }, "no owner or publisher is recorded without HCG's registry");

        var zip = r.Files.FirstOrDefault(f => f.Path.EndsWith(".zip", StringComparison.Ordinal));
        Check(zip is not null, "a ZIP of the signed app was made");
        JsonElement? handoff = null;
        if (zip is not null)
        {
            var h = await client.RunAsync(new SigningRequest
            {
                Protocol = SigningProtocol.Id, Operation = SigningOperation.StoreHandoff,
                StoreHandoff = new StoreHandoffRequest { SignedOutput = output, Files = [zip.Path], ProductId = productId, ReleaseVersion = version, BuildNumber = build, Product = sign.Product },
            }, Event, ct);
            handoff = h;
            var hr = h.Deserialize<StoreHandoffResult>(SigningProtocol.Lenient)!;
            var manifest = JsonNode.Parse(File.ReadAllText(hr.Manifest))!;
            Check(hr.TestSignature && manifest["testSignature"]?.GetValue<bool>() == true, "the Store handoff is labelled TEST");
            Check(!hr.Publishes && manifest["publishes"]?.GetValue<bool>() == false && (string?)manifest["release"]?["eligibility"] == "private", "the handoff asks for a PRIVATE draft and publishes nothing");
            Check(((string?)manifest["release"]?["releaseNotes"]?[0])?.StartsWith("TEST SIGNATURE", StringComparison.Ordinal) == true, "the draft's notes say TEST SIGNATURE first");
            Check((string?)manifest["artifacts"]?[0]?["declare"]?["sha256"] == zip.Sha256, "the manifest declares the signed ZIP's SHA-256");
            Check(File.Exists(hr.Handoff), "signing-handoff.json holds hashes, passports, reports and the platform signer");
        }
        return new Outcome(ok, checks, result, handoff);
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static string Problems(JsonElement preview) =>
        preview.TryGetProperty("problems", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0 ? ": " + string.Join(" ", p.EnumerateArray().Select(x => x.GetString())) : "";
}
