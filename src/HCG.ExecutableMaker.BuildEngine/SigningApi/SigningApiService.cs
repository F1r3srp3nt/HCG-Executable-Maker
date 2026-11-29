using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using HCG.ExecutableMaker.Account.Store;
using HCG.ExecutableMaker.BuildEngine.Distribution;
using HCG.ExecutableMaker.BuildEngine.MacDistribution;
using HCG.ExecutableMaker.Core;
using HCG.ExecutableMaker.Domain;
using HCG.ExecutableMaker.Packaging.MacDistribution;
using HCG.Signing.Contract;

namespace HCG.ExecutableMaker.BuildEngine.SigningApi;

/// <summary>
/// Executable Maker's side of <c>hcg-signing/1</c>. Every operation calls the engine Maker itself uses — Sign an existing
/// app (<see cref="ExistingAppDistribution"/>), the Developer ID diagnosis, the notary profile check, the Signing Doctor,
/// Release Passports and the Store submission manifest — so HCG Signing Studio and Maker sign with one implementation.
/// Requests are validated before anything runs; every external tool is started with an argument list.
/// </summary>
public sealed class SigningApiService(IProcessRunner runner, string logsDirectory, bool? isMac = null, string? tempDirectory = null)
{
    public const string StudioReportName = "signing-studio-report.json";
    public const string HandoffName = "signing-handoff.json";
    public const string NotALegalIdentity =
        "The publisher label is a catalogue fact about the product as HCG's registry states it. It does not change, and is not, " +
        "the legal identity in the platform certificate, which is recorded separately (subject, team, fingerprint).";

    private readonly bool _isMac = isMac ?? OperatingSystem.IsMacOS();
    private readonly string _temp = tempDirectory ?? Path.GetTempPath();

    public static Capabilities Capabilities(string executable, bool mac) => new()
    {
        Protocol = SigningProtocol.Id,
        ProtocolMinor = SigningProtocol.Minor,
        MakerVersion = HostInfo.ProductVersion,
        SourceCommit = HostInfo.SourceCommit ?? (HostInfo.ProductCommit == "unknown" ? null : HostInfo.ProductCommit),
        Executable = executable,
        Host = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux",
        Platforms =
        [
            new("macos", mac ? PlatformSupport.Supported : PlatformSupport.NotOnThisHost,
                ["inspect", "diagnose", "products", "preview", "sign", "store-handoff"],
                mac ? "Already-built .app or a ZIP holding one: Developer ID or ad-hoc TEST signature, .pkg, .dmg, optional notarization, Release Passports (Maker's Sign an existing app)."
                    : "Signing macOS apps needs a Mac (codesign, notarytool, security). Inspection works here."),
            new("windows", PlatformSupport.NotYetExposed, [],
                "Maker signs Windows files with --authenticode-sign, but that adapter is not exposed through hcg-signing/1 yet; Signing Studio does not offer it."),
            new("ios", PlatformSupport.NotYetExposed, [], "Re-signing IPAs is HCG Impactor's; not exposed through hcg-signing/1."),
            new("linux", PlatformSupport.NotYetExposed, [], "No Linux signing adapter exists."),
        ],
        StoreUpload = new StoreUploadCommand("--ship-to-store", ["--manifest", "<store-submission.json>", "--store", "<origin>", "--json-receipt", "<receipt.json>"],
            "Maker's Ship to Store creates a PRIVATE draft from the manifest after checking every file again; it never publishes. A manifest with a TEST signature is accepted only by a TEST Store on this computer."),
    };

    /// <summary>Problems with a request before anything runs (empty when it may run).</summary>
    public static IReadOnlyList<string> Validate(SigningRequest r)
    {
        var p = new List<string>();
        if (r.Protocol != SigningProtocol.Id) p.Add($"The request is for {r.Protocol}; this Maker speaks {SigningProtocol.Id}.");
        void Abs(string? path, string what, bool mustExist = true)
        {
            if (path is null) return;
            if (path.Length > 4096 || path.IndexOfAny(['\0', '\n', '\r']) >= 0) { p.Add($"{what} is not a valid path."); return; }
            if (!Path.IsPathFullyQualified(path)) { p.Add($"{what} must be an absolute path: {path}"); return; }
            if (mustExist && !File.Exists(path) && !Directory.Exists(path)) p.Add($"{what} does not exist: {path}");
        }
        static bool Hex40(string? s) => s is null || (s.Length == 40 && s.All(Uri.IsHexDigit));
        switch (r.Operation)
        {
            case SigningOperation.Inspect:
                if (r.Inspect is null) p.Add("inspect: missing."); else Abs(r.Inspect.Input, "inspect.input");
                break;
            case SigningOperation.Diagnose:
                if (r.Diagnose?.NotaryProfile is { } np && (np.Length is 0 or > 200 || np.IndexOfAny(['\0', '\n', '\r']) >= 0)) p.Add("diagnose.notaryProfile is not a valid profile name.");
                break;
            case SigningOperation.Products:
                if (r.Products?.Store is { } st && StoreOrigin.Parse(st) is null) p.Add($"products.store is not an https origin (or http on this computer): {st}");
                break;
            case SigningOperation.Preview or SigningOperation.Sign:
                if (r.Sign is not { } s) { p.Add("sign: missing."); break; }
                Abs(s.Input, "sign.input"); Abs(s.InputChecksums, "sign.inputChecksums"); Abs(s.Entitlements, "sign.entitlements"); Abs(s.SourceRepository, "sign.sourceRepository");
                Abs(s.OutputDirectory, "sign.outputDirectory", mustExist: false);
                if (!Hex40(s.IdentitySha1)) p.Add("sign.identitySha1 must be a 40-character SHA-1.");
                if (!Hex40(s.InstallerSha1)) p.Add("sign.installerSha1 must be a 40-character SHA-1.");
                if (s.TestSignature && (s.IdentitySha1 is not null || s.NotaryProfile is not null))
                    p.Add("A TEST signature uses no certificate and is never notarized: remove identitySha1 and notaryProfile.");
                if (s.NotaryProfile is { } n && (n.Length is 0 or > 200 || n.IndexOfAny(['\0', '\n', '\r']) >= 0)) p.Add("sign.notaryProfile is not a valid profile name.");
                break;
            case SigningOperation.StoreHandoff:
                if (r.StoreHandoff is not { } h) { p.Add("storeHandoff: missing."); break; }
                Abs(h.SignedOutput, "storeHandoff.signedOutput");
                if (h.Files.Count == 0) p.Add("storeHandoff.files: name at least one file.");
                foreach (var f in h.Files) Abs(f, "storeHandoff.files[]");
                if (string.IsNullOrWhiteSpace(h.ProductId) || string.IsNullOrWhiteSpace(h.ReleaseVersion) || string.IsNullOrWhiteSpace(h.BuildNumber))
                    p.Add("storeHandoff: productId, releaseVersion and buildNumber are required.");
                break;
        }
        return p;
    }

    // ───────────── inspect ─────────────

    public async Task<JsonObject> InspectAsync(InspectRequest r, CancellationToken ct)
    {
        string app = r.Input;
        string? staging = null;
        try
        {
            if (ExistingAppDistribution.IsZipInput(r.Input))
            {
                staging = Path.Combine(_temp, "hcg-signing-inspect-" + Guid.NewGuid().ToString("N")[..10]);
                Directory.CreateDirectory(staging);
                var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                using (var zip = ZipFile.OpenRead(r.Input))
                    foreach (var e in zip.Entries)
                    {
                        var target = Path.GetFullPath(Path.Combine(staging, e.FullName));
                        if (!target.StartsWith(root, StringComparison.Ordinal)) continue;       // never outside the staging folder
                        if (e.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        e.ExtractToFile(target, overwrite: true);
                    }
                var apps = Directory.EnumerateDirectories(staging, "*.app", SearchOption.AllDirectories).Where(d => !Path.GetDirectoryName(d)!.EndsWith(".app", StringComparison.Ordinal)).ToList();
                if (apps.Count != 1) return new JsonObject { ["input"] = r.Input, ["problem"] = $"The ZIP holds {apps.Count} .app bundles; exactly one is needed." };
                app = apps[0];
            }
            var facts = MacAppFacts.Read(app);
            var o = new JsonObject
            {
                ["input"] = r.Input,
                ["isZip"] = staging is not null,
                ["sha256"] = staging is not null ? await Checksums.Sha256FileAsync(r.Input, ct).ConfigureAwait(false) : (await Checksums.Sha256DirectoryAsync(app, ct).ConfigureAwait(false)).Digest,
                ["problem"] = facts.Problem,
                ["bundleIdentifier"] = facts.BundleIdentifier, ["shortVersion"] = facts.ShortVersion, ["buildVersion"] = facts.BuildVersion,
                ["architectures"] = new JsonArray(facts.Architectures.Select(a => (JsonNode?)a).ToArray()),
                ["minimumSystemVersion"] = facts.MinimumSystemVersion,
                ["machOFiles"] = facts.MachOFiles.Count,
                ["dotNet"] = facts.Problem is null && MacBundleLayout.LooksLikeDotNet(app, facts),
                ["label"] = facts.Label,
            };
            if (_isMac && facts.Problem is null)
            {
                var doctor = await new MacSigningDoctor(runner).InspectAsync(app, ct).ConfigureAwait(false);
                o["currentSignature"] = new JsonObject
                {
                    ["status"] = doctor.Status, ["authority"] = doctor.Authority, ["teamId"] = doctor.TeamId, ["valid"] = doctor.SignatureValid,
                    ["entitlements"] = new JsonArray(doctor.Entitlements.Keys.Order(StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray()),
                    ["gatekeeper"] = doctor.Gatekeeper,
                };
            }
            else o["currentSignature"] = _isMac ? null : new JsonObject { ["status"] = "not-checked", ["note"] = "codesign runs on a Mac." };
            return o;
        }
        finally { if (staging is not null) try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    // ───────────── diagnose ─────────────

    public async Task<JsonObject> DiagnoseAsync(DiagnoseRequest r, CancellationToken ct)
    {
        if (!_isMac) return new JsonObject { ["supported"] = false, ["note"] = "Developer ID identities and notary credentials are read on a Mac." };
        var d = await DeveloperIdDiagnostics.ReadAsync(runner, r.WantInstaller, ct).ConfigureAwait(false);
        var inventory = await new MacSigningInventoryReader(runner, TimeProvider.System).ReadAsync(ct).ConfigureAwait(false);
        JsonArray Of(AppleCertificateKind kind) => new(inventory.OfKind(kind)
            .Select(i => (JsonNode?)new JsonObject { ["sha1"] = i.Sha1, ["subject"] = i.Name, ["teamId"] = i.TeamId }).ToArray());
        var o = new JsonObject
        {
            ["supported"] = true,
            // Valid identities only (certificate + private key + trusted chain); the private keys never leave the keychain.
            ["applicationIdentities"] = Of(AppleCertificateKind.DeveloperIdApplication),
            ["installerIdentities"] = Of(AppleCertificateKind.DeveloperIdInstaller),
            ["diagnosis"] = JsonSerializer.SerializeToNode(d, SigningProtocol.Lenient),
            ["applicationReady"] = d.ApplicationReady,
        };
        if (r.NotaryProfile is { } profile)
        {
            var (state, detail) = await NotaryProfileCheck.RunAsync(runner, profile, ct).ConfigureAwait(false);
            o["notary"] = new JsonObject { ["profile"] = profile, ["state"] = state.ToString(), ["works"] = state == NotaryProfileState.Works, ["detail"] = detail };
        }
        return o;
    }

    // ───────────── products ─────────────

    /// <summary>
    /// Products the signed-in account may publish, as HCG Store answers (its publishing permission is HCG's). Owner and
    /// publisher are recorded only when the registry states them; HCG's registry does not state them today.
    /// </summary>
    public static JsonObject Products(IReadOnlyList<StoreProduct> products, string storeOrigin, string? account) => new()
    {
        ["store"] = storeOrigin,
        ["account"] = account,
        ["permissionSource"] = "HCG Store /api/v1/publishing/products: the products this account may submit releases of (HCG decides the permission).",
        ["products"] = new JsonArray(products.Select(p => (JsonNode?)JsonSerializer.SerializeToNode(new
        {
            productId = p.Id, title = p.Title, centralId = p.CentralId, source = p.Source,
            claim = ClaimFor(p),
            publishingPermission = "verified by HCG Store for this account",
        }, SigningProtocol.Lenient)).ToArray()),
    };

    public static PublisherClaim ClaimFor(StoreProduct p) => p.Owner is null && p.Publisher is null
        ? new PublisherClaim(null, null, false, "HCG Store registry",
            "HCG's registry does not state an owner or publisher for this product, so none is recorded. " + NotALegalIdentity)
        : new PublisherClaim(p.Owner, p.Publisher, true, "HCG Store registry", NotALegalIdentity);

    /// <summary>A product chosen without a verified registry answer: its claim is never verified.</summary>
    public static PublisherClaim Unverified(string why) => new(null, null, false, "not verified", why + " No owner or publisher is recorded. " + NotALegalIdentity);

    // ───────────── preview / sign ─────────────

    public static ExistingAppRequest ToEngineRequest(SignRequest s) => new()
    {
        InputApp = s.Input, InputChecksums = s.InputChecksums, OutputDirectory = s.OutputDirectory,
        IdentitySha1 = s.TestSignature ? null : s.IdentitySha1, AdHocTest = s.TestSignature,
        EntitlementsFile = s.Entitlements, EntitlementsConfirmed = s.EntitlementsReviewed,
        MakePkg = s.MakePkg, MakeDmg = s.MakeDmg, InstallerSha1 = s.InstallerSha1,
        NotaryKeychainProfile = s.TestSignature ? null : s.NotaryProfile,
        ReleaseVersion = s.ReleaseVersion, BuildNumber = s.BuildNumber, SourceRepository = s.SourceRepository,
        Provider = "hcg-signing-studio",
    };

    public async Task<JsonObject> PreviewAsync(SignRequest s, CancellationToken ct)
    {
        var inventory = await InventoryAsync(s, ct).ConfigureAwait(false);
        var engine = new ExistingAppDistribution(runner, logsDirectory, _isMac, tempDirectory: _temp);
        var request = ToEngineRequest(s);
        if (ExistingAppDistribution.IsZipInput(s.Input))
            return new JsonObject
            {
                ["canRun"] = true, ["note"] = "A ZIP input is checked (against its checksum list, if any) and extracted when signing starts; the full preview runs on its app then.",
                ["testSignature"] = s.TestSignature, ["identity"] = null,
            };
        var plan = engine.Plan(request, inventory);
        return new JsonObject
        {
            ["canRun"] = plan.CanRun,
            ["problems"] = new JsonArray(plan.Problems.Select(x => (JsonNode?)x).ToArray()),
            ["warnings"] = new JsonArray(plan.Warnings.Select(x => (JsonNode?)x).ToArray()),
            ["testSignature"] = s.TestSignature,
            ["identity"] = plan.Identity is { } id ? new JsonObject { ["subject"] = id.Name, ["teamId"] = id.TeamId, ["sha1"] = id.Sha1 } : null,
            ["installer"] = plan.Installer is { } ins ? new JsonObject { ["subject"] = ins.Name, ["teamId"] = ins.TeamId, ["sha1"] = ins.Sha1 } : null,
            ["entitlements"] = new JsonArray(plan.Entitlements.Select(x => (JsonNode?)x).ToArray()),
            ["outputs"] = new JsonArray(new[] { plan.OutputApp, plan.ZipPath, plan.PkgPath, plan.DmgPath }.Where(x => x is not null).Select(x => (JsonNode?)x).ToArray()),
            ["notarize"] = request.NotaryKeychainProfile is not null,
        };
    }

    private async Task<MacSigningInventory> InventoryAsync(SignRequest s, CancellationToken ct) =>
        s.TestSignature && s.InstallerSha1 is null || !_isMac
            ? new MacSigningInventory()
            : await new MacSigningInventoryReader(runner, TimeProvider.System).ReadAsync(ct).ConfigureAwait(false);

    public async Task<SignResult> SignAsync(SignRequest s, Action<SigningEvent> emit, CancellationToken ct)
    {
        var inventory = await InventoryAsync(s, ct).ConfigureAwait(false);
        var engine = new ExistingAppDistribution(runner, logsDirectory, _isMac, tempDirectory: _temp);
        var result = await engine.RunAsync(ToEngineRequest(s), inventory, line =>
        {
            emit(new SigningEvent { Type = EventType.Log, Text = line });
            if (StepLine(line) is { } step) emit(new SigningEvent { Type = EventType.Step, Step = step.Name, Status = step.Status, Text = step.Detail });
        }, ct).ConfigureAwait(false);

        var files = new List<SignedFile>();
        foreach (var f in result.Files)
        {
            var passport = result.Passports.FirstOrDefault(p => Path.GetFileName(p).StartsWith(Path.GetFileName(f), StringComparison.Ordinal));
            files.Add(new SignedFile(f, await Checksums.Sha256FileAsync(f, ct).ConfigureAwait(false), new FileInfo(f).Length, passport));
        }
        PlatformSigner? signer = null;
        if (result.SignedApp is { } signed && _isMac)
            signer = await SignerAsync(signed, s.TestSignature, s.TestSignature ? null : inventory.Find(s.IdentitySha1), ct).ConfigureAwait(false);
        string? commit = null;
        foreach (var p in result.Passports)
            try { commit ??= (string?)JsonNode.Parse(await File.ReadAllTextAsync(p, ct).ConfigureAwait(false))?["source"]?["commit"]; }
            catch (Exception ex) when (ex is IOException or JsonException) { }

        var outcome = new SignResult
        {
            Succeeded = result.Succeeded, TestSignature = s.TestSignature, SignedApp = result.SignedApp,
            Steps = result.Steps.Select(x => new StepOutcome(x.Name, x.Status.ToString(), x.Detail)).ToList(),
            Files = files, Report = result.Report, Signer = signer, Product = s.Product,
            ReadyForStore = result.ReadyForStore, StoreNote = result.StoreNote, SourceCommit = commit,
        };
        if (Directory.Exists(s.OutputDirectory) && files.Count > 0)
        {
            var path = Path.Combine(s.OutputDirectory, StudioReportName);
            outcome = outcome with { StudioReport = path };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                format = "hcg.signing-studio-report", formatVersion = 1, protocol = SigningProtocol.Id,
                createdBy = "HCG Executable Maker " + HostInfo.ProductVersion + " (hcg-signing engine)",
                createdAt = DateTimeOffset.UtcNow,
                testSignature = s.TestSignature,
                distribution = s.TestSignature ? "TEST SIGNATURE (ad-hoc): not for distribution; never notarized; accepted only by a TEST Store on this computer." : null,
                input = s.Input, signedApp = result.SignedApp, files, steps = outcome.Steps,
                platformSigner = signer,
                product = s.Product,
                publisherStatement = NotALegalIdentity,
                readyForStore = result.ReadyForStore, storeNote = result.StoreNote, sourceCommit = commit,
                engineReport = result.Report,
            }, SigningProtocol.Report), ct).ConfigureAwait(false);
        }
        return outcome;
    }

    /// <summary>Who signed the app, from its signature (codesign) and the keychain certificate (fingerprints).</summary>
    private async Task<PlatformSigner> SignerAsync(string app, bool test, SigningIdentity? identity, CancellationToken ct)
    {
        var doctor = await new MacSigningDoctor(runner).InspectAsync(app, ct).ConfigureAwait(false);
        string? sha256 = null;
        if (identity is not null)
        {
            var (r, o, _) = await runner.CaptureAsync(new ProcessSpec { Executable = "/usr/bin/security", Arguments = ["find-certificate", "-a", "-Z", "-c", identity.Name], Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false);
            if (r.Succeeded) sha256 = DeveloperIdDiagnostics.ParseCertificates(o).FirstOrDefault(c => string.Equals(c.Sha1, identity.Sha1, StringComparison.OrdinalIgnoreCase))?.Sha256;
        }
        return new PlatformSigner
        {
            Kind = doctor.Status,
            CertificateSubject = test ? null : doctor.Authority ?? identity?.Name,
            TeamId = test ? null : doctor.TeamId ?? identity?.TeamId,
            CertificateSha1 = test ? null : identity?.Sha1,
            CertificateSha256 = test ? null : sha256,
            AuthorityChain = doctor.AuthorityChain,
            TestSignature = test,
            Statement = test
                ? "Ad-hoc TEST signature: no certificate and no signer identity. Gatekeeper rejects it on other Macs. Not for distribution."
                : "The platform signer is the certificate subject and team above, as macOS reads them from the signature. " + NotALegalIdentity,
        };
    }

    internal static (string Name, string Status, string Detail)? StepLine(string line)
    {
        foreach (var (prefix, status) in new[] { ("PASS  ", "passed"), ("FAIL  ", "failed"), ("PASSEDWITHWARNINGS  ", "warning"), ("NOTVERIFIABLE  ", "not-verifiable") })
            if (line.StartsWith(prefix, StringComparison.Ordinal) && line.IndexOf(" — ", StringComparison.Ordinal) is var i and > 0)
                return (line[prefix.Length..i], status, line[(i + 3)..]);
        return null;
    }

    // ───────────── store handoff ─────────────

    /// <summary>
    /// Prepares the Store handoff next to the signed files: the Store submission manifest (a PRIVATE draft; nothing
    /// publishes) and <c>signing-handoff.json</c> with hashes, passports, the signing reports, the platform signer and the
    /// product claim. Only files of this sign run, unchanged since, are accepted. Developer ID files must have passed
    /// notarization, stapling and Gatekeeper; TEST signatures are labelled and may go only to a TEST Store on this computer.
    /// </summary>
    public async Task<StoreHandoffResult> StoreHandoffAsync(StoreHandoffRequest h, CancellationToken ct)
    {
        var reportPath = Path.Combine(h.SignedOutput, StudioReportName);
        if (!File.Exists(reportPath)) throw new SigningApiException("not-signed-here", $"{h.SignedOutput} has no {StudioReportName}: hand off only the output of a sign run.");
        var report = JsonNode.Parse(await File.ReadAllTextAsync(reportPath, ct).ConfigureAwait(false))!.AsObject();
        var test = report["testSignature"]?.GetValue<bool>() == true;
        var signed = (report["files"] as JsonArray ?? []).Select(n => n!.Deserialize<SignedFile>(SigningProtocol.Lenient)!).ToList();
        var ready = (report["readyForStore"] as JsonArray ?? []).Select(n => (string?)n).ToHashSet(StringComparer.Ordinal);
        var files = new List<SignedFile>();
        foreach (var f in h.Files.Select(Path.GetFullPath))
        {
            var mine = signed.FirstOrDefault(x => string.Equals(Path.GetFullPath(x.Path), f, StringComparison.Ordinal))
                       ?? throw new SigningApiException("not-from-this-run", $"{Path.GetFileName(f)} was not made by this sign run.");
            if (!string.Equals(Path.GetDirectoryName(f), Path.GetFullPath(h.SignedOutput).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
                throw new SigningApiException("not-next-to-manifest", $"{Path.GetFileName(f)} is not in {h.SignedOutput}.");
            var sha = await Checksums.Sha256FileAsync(f, ct).ConfigureAwait(false);
            if (sha != mine.Sha256) throw new SigningApiException("changed", $"{Path.GetFileName(f)} changed since it was signed (SHA-256 {sha}, signed {mine.Sha256}).");
            if (!test && !ready.Contains(f))
                throw new SigningApiException("not-ready", $"{Path.GetFileName(f)} is not ready for HCG Store: only Developer ID files that are notarized, stapled and accepted by Gatekeeper are handed off. {(string?)report["storeNote"]}");
            files.Add(mine);
        }
        var notes = h.ReleaseNotes.ToList();
        if (test) notes.Insert(0, "TEST SIGNATURE (ad-hoc, no certificate, not notarized): for testing only. Not for distribution.");
        var release = new StoreReleaseRequest
        {
            ProductId = h.ProductId, EditionId = h.EditionId, Version = h.ReleaseVersion, Build = h.BuildNumber, Channel = h.Channel,
            ReleaseNotes = notes, Distribution = "paid", Eligibility = "private", Destinations = ["hcg-store"],
        };
        var manifest = await StoreSubmission.CreateAsync(release, files.Select(f => f.Path).ToList(), runner, ct).ConfigureAwait(false);
        manifest["testSignature"] = test;
        manifest["signingHandoff"] = HandoffName;
        var manifestPath = Path.Combine(h.SignedOutput, StoreSubmission.FileName);
        await File.WriteAllTextAsync(manifestPath, StoreSubmission.Serialize(manifest), ct).ConfigureAwait(false);
        var policy = test ? StoreSubmission.TestSignaturePolicy
            : "Private draft in HCG Store; approval and publication are people's decisions there. Nothing is published by this handoff.";
        var handoffPath = Path.Combine(h.SignedOutput, HandoffName);
        await File.WriteAllTextAsync(handoffPath, JsonSerializer.Serialize(new
        {
            format = "hcg.signing-handoff", formatVersion = 1, protocol = SigningProtocol.Id, createdAt = DateTimeOffset.UtcNow,
            publishes = false, eligibility = "private", testSignature = test, uploadPolicy = policy,
            manifest = StoreSubmission.FileName, studioReport = StudioReportName, engineReport = (string?)report["engineReport"],
            product = h.Product, productId = h.ProductId, version = h.ReleaseVersion, build = h.BuildNumber,
            files = files.Select(f => new { file = Path.GetFileName(f.Path), sha256 = f.Sha256, size = f.Size, passport = f.Passport is null ? null : Path.GetFileName(f.Passport) }),
            platformSigner = report["platformSigner"], publisherStatement = NotALegalIdentity,
        }, SigningProtocol.Report), ct).ConfigureAwait(false);
        return new StoreHandoffResult { Manifest = manifestPath, Handoff = handoffPath, TestSignature = test, Publishes = false, UploadPolicy = policy, Files = files };
    }
}

public sealed class SigningApiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
