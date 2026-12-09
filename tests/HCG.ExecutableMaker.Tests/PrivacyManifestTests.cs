using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HCG.ExecutableMaker.Account.Store;
using HCG.ExecutableMaker.BuildEngine.Distribution;
using HCG.ExecutableMaker.Core;

namespace HCG.ExecutableMaker.Tests;

/// <summary>
/// The release privacy manifest (hcg.privacy-manifest v1, HCG Store Privacy Centre contract §3): small detectors over the
/// files Ship to Store inspects, the manifest in store-submission.json, and the release privacy gate calls after the
/// draft is created. Facts only; absent lists mean "not detected"; nothing is approved or blocked by Maker.
/// </summary>
public sealed class PrivacyManifestTests : IDisposable
{
    private readonly TempDir _t = new();
    public void Dispose() => _t.Dispose();

    private string Zip(string name, params (string Path, byte[] Data)[] entries)
    {
        var file = _t.Combine(name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var z = ZipFile.Open(file, ZipArchiveMode.Create);
        foreach (var (p, data) in entries) { using var w = z.CreateEntry(p).Open(); w.Write(data); }
        return file;
    }

    private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);

    private const string Entitlements = """
        <?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>application-identifier</key><string>TEAM123456.com.example.app</string>
          <key>com.apple.developer.team-identifier</key><string>TEAM123456</string>
          <key>get-task-allow</key><true/>
          <key>com.apple.developer.healthkit</key><true/>
          <key>aps-environment</key><string>production</string>
          <key>com.apple.developer.icloud-container-identifiers</key><array><string>iCloud.com.example.app</string></array>
          <key>com.apple.developer.siri</key><false/>
        </dict></plist>
        """;

    private const string IosInfo = """
        <?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict>
          <key>CFBundleIdentifier</key><string>com.example.app</string><key>CFBundleExecutable</key><string>App</string>
          <key>DTPlatformName</key><string>iphoneos</string><key>CFBundleSupportedPlatforms</key><array><string>iPhoneOS</string></array>
          <key>MinimumOSVersion</key><string>16.0</string>
          <key>NSCameraUsageDescription</key><string>Scan receipts.</string>
          <key>NSLocationWhenInUseUsageDescription</key><string>Nearby stores.</string>
          <key>NSAppTransportSecurity</key><dict><key>NSExceptionDomains</key><dict>
            <key>Legacy.Example.com</key><dict><key>NSExceptionAllowsInsecureHTTPLoads</key><true/></dict>
          </dict></dict>
        </dict></plist>
        """;

    [Fact]
    public async Task Ipa_permissions_come_from_usage_keys_and_signature_entitlements_hosts_from_ats_and_dependencies_from_embedded_frameworks()
    {
        var exe = ImpactorFixtures.MachO(new() { Signature = ImpactorFixtures.Signature("com.example.app", "TEAM123456", null, Entitlements) });
        var ipa = await StoreArtifacts.DetectAsync(Zip("App.ipa",
            ("Payload/App.app/Info.plist", U(IosInfo)), ("Payload/App.app/App", exe), ("Payload/App.app/_CodeSignature/CodeResources", U("x")),
            ("Payload/App.app/Frameworks/Sentry.framework/Sentry", U("bin")), ("Payload/App.app/Frameworks/Sentry.framework/Info.plist", U("x")),
            ("Payload/App.app/Frameworks/libswiftCore.dylib", U("bin")), ("Payload/App.app/Frameworks/libcrypto.dylib", U("bin"))));
        Assert.True(ipa.IsSupported, string.Join(" ", ipa.Problems));
        var p = ipa.Privacy!;
        // Identity entitlements and entitlements set to false are not permissions.
        Assert.Equal(["NSCameraUsageDescription", "NSLocationWhenInUseUsageDescription", "aps-environment", "com.apple.developer.healthkit", "com.apple.developer.icloud-container-identifiers"], p.Permissions);
        Assert.Equal(["legacy.example.com"], p.NetworkHosts);
        Assert.Equal(["Sentry", "libcrypto"], p.Dependencies); // the embedded Swift runtime is the toolchain's
        Assert.Contains(p.Notes, n => n.Contains("App Transport Security exception domains", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mac_app_zip_without_a_readable_signature_keeps_usage_keys_and_says_entitlements_were_not_read()
    {
        const string info = """<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>Tool</string><key>NSMicrophoneUsageDescription</key><string>x</string></dict></plist>""";
        var mac = await StoreArtifacts.DetectAsync(Zip("Tool.zip", ("Tool.app/Contents/Info.plist", U(info)), ("Tool.app/Contents/MacOS/Tool", U("#!/bin/sh"))));
        Assert.Equal("macos", mac.Platform);
        Assert.Equal(["NSMicrophoneUsageDescription"], mac.Privacy!.Permissions);
        Assert.Null(mac.Privacy.NetworkHosts); // no ATS exception domains: not detected, never "none"
        Assert.Null(mac.Privacy.Dependencies);
        Assert.Contains(mac.Privacy.Notes, n => n.Contains("not a Mach-O file", StringComparison.Ordinal));

        // An unsigned Mach-O has no entitlements: the permissions list is complete (and empty here).
        const string bare = """<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>Tool</string></dict></plist>""";
        var unsigned = await StoreArtifacts.DetectAsync(Zip("Bare.zip", ("Tool.app/Contents/Info.plist", U(bare)), ("Tool.app/Contents/MacOS/Tool", ImpactorFixtures.MachO(new() { Platform = 1 }))));
        Assert.Equal([], unsigned.Privacy!.Permissions);
    }

    [Fact]
    public async Task Windows_zip_dependencies_come_from_deps_json_and_nothing_else_is_claimed()
    {
        const string deps = """{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0"},"libraries":{"Product/1.0.0":{"type":"project"},"Avalonia/11.3.0":{"type":"package"},"Serilog/4.0.0":{"type":"package"}}}""";
        var win = await StoreArtifacts.DetectAsync(Zip("Product-win.zip", ("Product.exe", U("MZ")), ("Product.deps.json", U(deps))));
        Assert.Equal("windows", win.Platform);
        Assert.Equal(["Avalonia", "Serilog"], win.Privacy!.Dependencies);
        Assert.Null(win.Privacy.Permissions);
        Assert.Null(win.Privacy.NetworkHosts);

        var plain = await StoreArtifacts.DetectAsync(Zip("Plain-win.zip", ("tool.exe", U("MZ"))));
        Assert.Null(plain.Privacy!.Dependencies);
    }

    [Fact]
    public async Task Msix_capabilities_and_package_dependencies_are_read_from_the_app_manifest()
    {
        const string appx = """
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities">
              <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.22621.0" />
                <PackageDependency Name="Microsoft.VCLibs.140.00.UWPDesktop" MinVersion="14.0.0.0" Publisher="CN=Microsoft Corporation" /></Dependencies>
              <Capabilities><Capability Name="internetClient" /><rescap:Capability Name="runFullTrust" /><DeviceCapability Name="webcam" /></Capabilities>
            </Package>
            """;
        var msix = await StoreArtifacts.DetectAsync(Zip("App.msix", ("AppxManifest.xml", U(appx))));
        Assert.True(msix.IsSupported, string.Join(" ", msix.Problems));
        Assert.Equal(["internetClient", "runFullTrust", "webcam"], msix.Privacy!.Permissions);
        Assert.Equal(["Microsoft.VCLibs.140.00.UWPDesktop"], msix.Privacy.Dependencies);
        Assert.Null(msix.Privacy.NetworkHosts);
    }

    [Fact]
    public async Task Debian_dependencies_come_from_the_control_file()
    {
        Assert.Equal(["libc6", "libgtk-3-0", "mobilesubstrate", "zlib1g"],
            PrivacyDetection.DebianDependencies("libc6 (>= 2.34), libgtk-3-0 | mobilesubstrate:any, zlib1g [amd64], , libc6"));
        var deb = await StoreArtifacts.DetectAsync(Deb("tool.deb", "Package: com.example.tool\nVersion: 1.0.0\nArchitecture: amd64\nPre-Depends: dpkg (>= 1.19)\nDepends: libc6 (>= 2.34), libssl3\n"));
        Assert.Equal("linux", deb.Platform);
        Assert.Equal(["dpkg", "libc6", "libssl3"], deb.Privacy!.Dependencies);
        Assert.Null(deb.Privacy.Permissions);
    }

    [Fact]
    public async Task Formats_without_a_detector_detect_nothing_and_the_manifest_omits_every_list()
    {
        var exe = await StoreArtifacts.DetectAsync(_t.Write("setup.exe", "MZ fake"));
        Assert.Equal((null, null, null), (exe.Privacy!.Permissions, exe.Privacy.NetworkHosts, exe.Privacy.Dependencies));
        var m = PrivacyManifest.Build([exe], null);
        Assert.Equal(("hcg.privacy-manifest", 1), ((string)m["format"]!, (int)m["formatVersion"]!));
        Assert.Equal(("HCG Executable Maker", HostInfo.ProductVersion, "automated"), ((string)m["generatedBy"]!["tool"]!, (string)m["generatedBy"]!["version"]!, (string)m["generatedBy"]!["origin"]!));
        Assert.Empty(m["detected"]!.AsObject()); // absent = not detected, never "none"
        Assert.Null(m["declarationVersion"]);
        Assert.Contains(m["notes"]!.AsArray(), n => ((string)n!).StartsWith("setup.exe: ", StringComparison.Ordinal));
    }

    [Fact]
    public void The_manifest_unites_lists_per_kind_respects_the_limits_and_takes_only_a_major_minor_declaration_version()
    {
        StoreArtifactCandidate F(string name, PrivacyFacts? p) => new() { Path = _t.Combine(name), FileName = name, Platform = "windows", Format = "zip", Privacy = p };
        var a = F("a.zip", new(["webcam"], null, ["B", "A"], []));
        var b = F("b.zip", new(["internetClient", "webcam"], ["API.Example.com"], null, []));
        var c = F("c.zip", null);
        var m = PrivacyManifest.Build([a, b, c], "1.2");
        Assert.Equal("1.2", (string)m["declarationVersion"]!);
        var d = m["detected"]!.AsObject();
        Assert.Equal(["internetClient", "webcam"], d["permissions"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(["api.example.com"], d["networkHosts"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(["A", "B"], d["dependencies"]!.AsArray().Select(x => (string)x!));
        Assert.Contains(m["notes"]!.AsArray(), n => (string)n! == "c.zip: not examined for privacy facts");

        var many = F("many.zip", new(Enumerable.Range(0, 101).Select(i => "perm" + i).ToList(), null, null, []));
        var over = PrivacyManifest.Build([many], null);
        Assert.Null(over["detected"]!["permissions"]);
        Assert.Contains(over["notes"]!.AsArray(), n => ((string)n!).Contains("more than the 100", StringComparison.Ordinal));

        var crowded = PrivacyManifest.Build(Enumerable.Range(0, 30).Select(i => F($"f{i}.zip", new(null, null, null, ["one " + new string('x', 600), "two"]))).ToList(), null);
        var bounded = crowded["notes"]!.AsArray().Select(n => (string)n!).ToList();
        Assert.Equal(40, bounded.Count);
        Assert.Equal("21 more notes are not listed", bounded[^1]);
        Assert.All(bounded, n => Assert.InRange(n.Length, 1, 500));

        Assert.True(ReleasePrivacyOutcome.IsMissingEndpoint(new HcgStoreException("not_found", "Not found.", 404)));
        Assert.False(ReleasePrivacyOutcome.IsMissingEndpoint(new HcgStoreException("unknown_release", "Unknown release.", 404)));

        Assert.Throws<InvalidOperationException>(() => PrivacyManifest.Build([a], "v1"));
        Assert.Null(PrivacyManifest.DeclarationVersionProblem(""));
        Assert.NotNull(PrivacyManifest.DeclarationVersionProblem("1.0.0"));
        Assert.Null(PrivacyManifest.WithDeclarationVersion(m, null)["declarationVersion"]);
        Assert.Equal("2.0", (string)PrivacyManifest.WithDeclarationVersion(m, "2.0")["declarationVersion"]!);
    }

    [Fact]
    public async Task Store_submission_carries_the_privacy_member_and_Load_accepts_manifests_with_and_without_it()
    {
        const string deps = """{"libraries":{"Serilog/4.0.0":{"type":"package"}}}""";
        var zip = Zip("Product-win.zip", ("Product.exe", U("MZ")), ("Product.deps.json", U(deps)));
        var release = new StoreReleaseRequest { ProductId = "example-product", Version = "1.0.0", Build = "1", Distribution = "free", Eligibility = "private" };
        var manifest = await StoreSubmission.CreateAsync(release, [zip], new NullRunner(), privacyDeclarationVersion: "1.0");
        var path = _t.Combine(StoreSubmission.FileName);
        File.WriteAllText(path, StoreSubmission.Serialize(manifest));
        var privacy = StoreSubmission.LoadPrivacy(path)!;
        Assert.Equal(("hcg.privacy-manifest", "1.0", "automated"), ((string)privacy["format"]!, (string)privacy["declarationVersion"]!, (string)privacy["generatedBy"]!["origin"]!));
        Assert.Equal(["Serilog"], privacy["detected"]!["dependencies"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("example-product", StoreSubmission.Load(path).Release.ProductId);

        // A manifest from before the privacy member: Load works, and there is no privacy manifest to send from it.
        manifest.Remove("privacy");
        File.WriteAllText(path, StoreSubmission.Serialize(manifest));
        Assert.Equal(zip, StoreSubmission.Load(path).Files.Single().Path);
        Assert.Null(StoreSubmission.LoadPrivacy(path));

        manifest["privacy"] = new JsonObject { ["format"] = "something-else", ["formatVersion"] = 1 };
        File.WriteAllText(path, StoreSubmission.Serialize(manifest));
        Assert.Throws<InvalidOperationException>(() => StoreSubmission.LoadPrivacy(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => StoreSubmission.CreateAsync(release, [zip], new NullRunner(), privacyDeclarationVersion: "one"));
    }

    // ───────────── Release privacy gate calls ─────────────

    private const string ReleaseId = "rel-0123456789abcdef";

    /// <summary>A Store with the release privacy gate (or without it: <see cref="PrivacyStatus"/> 404).</summary>
    private sealed class GateStore(int privacyStatus = 200) : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public readonly List<string> PrivacyBodies = [];
        public string? IfMatch;
        private long _received;
        private string _status = "awaiting-upload";
        public int PrivacyStatus = privacyStatus;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            Calls.Add($"{r.Method} {path}");
            object Artifact() => new { id = "art-0000000000000001", fileName = "Product-win.zip", platform = "windows", format = "zip", status = _status, sha256 = _status == "verified" ? "s" : null, receivedBytes = _received };
            object Release() => new { id = ReleaseId, productId = "example-product", version = "1.0.0", build = "1", status = "draft", revision = 3, artifacts = _status == "awaiting-upload" ? Array.Empty<object>() : [Artifact()] };
            object Status() => new
            {
                releaseId = ReleaseId, productId = "example-product", version = "1.0.0", platforms = new[] { "windows" }, channel = "beta", gate = "enforce", required = true,
                declaration = new { id = "pd-1", declarationVersion = "1.0", status = "approved", contentSha256 = new string('a', 64) },
                covered = true, coverageReasons = Array.Empty<string>(),
                manifest = new { received = true, at = 1765000000000, generatedBy = new { tool = "HCG Executable Maker", version = "0.3.0", origin = "automated" } },
                changes = new { added = new[] { new { kind = "dependencies", value = "Serilog" } }, removed = Array.Empty<object>() },
                reviewRequired = true, reasons = new[] { "The build adds dependency Serilog, which the approved declaration does not list." }, approvable = false,
            };
            if (path == "/api/v1/publishing/releases" && r.Method == HttpMethod.Post) return Json(201, Release());
            if (path.EndsWith("/privacy-manifest", StringComparison.Ordinal) || path.EndsWith("/privacy", StringComparison.Ordinal))
            {
                if (r.Content is not null) PrivacyBodies.Add(await r.Content.ReadAsStringAsync(ct));
                IfMatch ??= r.Headers.TryGetValues("If-Match", out var v) ? v.Single() : null;
                return PrivacyStatus == 200 ? Json(200, Status()) : Json(PrivacyStatus, new { error = new { code = PrivacyStatus == 404 ? "not_found" : "server_error", message = "Not found." } });
            }
            if (path.EndsWith("/artifacts") && r.Method == HttpMethod.Post) { _status = "uploading"; return Json(201, new { artifact = Artifact(), uploadUrl = "https://store.test/up/1", expiresAt = 0, chunkBytes = 1 << 20 }); }
            if (path.StartsWith("/up/") && r.Method == HttpMethod.Put)
            {
                _received += (await r.Content!.ReadAsByteArrayAsync(ct)).Length;
                return Json(200, new { received = _received, size = r.Content.Headers.ContentRange!.Length });
            }
            if (path.EndsWith("/complete")) { _status = "verified"; return Json(200, new { artifact = Artifact() }); }
            if (path == "/api/v1/publishing/releases/" + ReleaseId) return Json(200, Release());
            return Json(404, new { error = new { code = "not_found", message = path } });
        }
        private static HttpResponseMessage Json(int status, object body) =>
            new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private async Task<(ShipResult Result, GateStore Store)> Ship(GateStore store, string? existing = null)
    {
        var c = await StoreArtifacts.DetectAsync(Zip(Guid.NewGuid().ToString("N") + "/Product-win.zip", ("Product.exe", U("MZ")), ("Product.deps.json", U("""{"libraries":{"Serilog/4.0.0":{"type":"package"}}}"""))));
        var client = new HcgStoreClient(new HttpClient(store), new Uri("https://store.test/"), _ => Task.FromResult<string?>("t")) { RetryDelays = [TimeSpan.Zero] };
        var req = new StoreReleaseRequest { ProductId = "example-product", Version = "1.0.0", Build = "1", Distribution = "free", Eligibility = "public" };
        return (await new ShipToStoreService(client).ShipAsync(req, [c], existing, null, CancellationToken.None, PrivacyManifest.Build([c], "1.0")), store);
    }

    [Fact]
    public async Task After_releases_create_the_manifest_is_posted_and_the_Stores_status_is_shown_as_it_is()
    {
        var (result, store) = await Ship(new GateStore());
        var create = store.Calls.IndexOf("POST /api/v1/publishing/releases");
        var post = store.Calls.IndexOf($"POST /api/v1/publishing/releases/{ReleaseId}/privacy-manifest");
        var declare = store.Calls.IndexOf($"POST /api/v1/publishing/releases/{ReleaseId}/artifacts");
        Assert.True(create >= 0 && post > create && declare > post, string.Join(", ", store.Calls));
        Assert.Contains($"GET /api/v1/publishing/releases/{ReleaseId}/privacy", store.Calls);
        Assert.DoesNotContain(store.Calls, c => c.Contains("approve", StringComparison.Ordinal) || c.Contains("/api/v1/privacy/", StringComparison.Ordinal));
        Assert.Equal("\"3\"", store.IfMatch);
        var sent = JsonNode.Parse(store.PrivacyBodies.Single())!;
        Assert.Equal(("hcg.privacy-manifest", "1.0", "automated"), ((string)sent["format"]!, (string)sent["declarationVersion"]!, (string)sent["generatedBy"]!["origin"]!));
        Assert.Equal(["Serilog"], sent["detected"]!["dependencies"]!.AsArray().Select(x => (string)x!));
        Assert.Null(sent["detected"]!["permissions"]);

        Assert.True(result.AllVerified);
        var p = result.Privacy!;
        Assert.Equal((ReleasePrivacyState.Reported, "warning", "Privacy review required"), (p.State, p.Tone, p.Headline));
        var text = p.Text;
        Assert.Contains("approved privacy declaration 1.0 (pd-1, approved) covers this release", text);
        Assert.Contains("Renewed privacy review required", text);
        Assert.Contains("adds dependency Serilog", text);
        Assert.Contains("added dependency: Serilog", text);
        Assert.Contains("refuses approval and publication", text);
        Assert.Contains("approved by a person in HCG Store", text);
    }

    [Fact]
    public async Task An_older_Store_without_the_endpoint_is_unknown_and_the_upload_continues()
    {
        var (result, store) = await Ship(new GateStore(404));
        Assert.True(result.AllVerified);
        Assert.Equal(ReleasePrivacyState.Unsupported, result.Privacy!.State);
        Assert.Contains("privacy status unknown: this Store does not support privacy declarations yet", result.Privacy.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"GET /api/v1/publishing/releases/{ReleaseId}/privacy", store.Calls); // no second 404

        var (failed, _) = await Ship(new GateStore(500));
        Assert.True(failed.AllVerified);
        Assert.Equal(ReleasePrivacyState.Failed, failed.Privacy!.State);
        Assert.Contains("did not record the privacy manifest", failed.Privacy.Text);
    }

    [Fact]
    public async Task A_continued_draft_only_reads_its_privacy_status()
    {
        var (result, store) = await Ship(new GateStore(), existing: ReleaseId);
        Assert.DoesNotContain(store.Calls, c => c.EndsWith("/privacy-manifest", StringComparison.Ordinal));
        Assert.Contains($"GET /api/v1/publishing/releases/{ReleaseId}/privacy", store.Calls);
        Assert.Equal(ReleasePrivacyState.Reported, result.Privacy!.State);
    }

    [Fact]
    public void Status_without_review_and_an_answer_for_another_release_are_shown_honestly()
    {
        var covered = new ReleasePrivacyOutcome(ReleasePrivacyState.Reported, new StoreReleasePrivacy
        {
            ReleaseId = ReleaseId, Required = false, Covered = true, Declaration = new("pd-2", "2.1", "approved", null), Manifest = new(false, null, null),
        }, null);
        Assert.Equal("success", covered.Tone);
        Assert.Contains("Renewed privacy review: not required.", covered.Text);
        Assert.Contains("does not ask for public eligibility", covered.Text);
        Assert.Contains("holds no privacy manifest", covered.Text);

        var none = new ReleasePrivacyOutcome(ReleasePrivacyState.Reported, new StoreReleasePrivacy
        {
            ReleaseId = ReleaseId, Required = true, Gate = "report", ReviewRequired = true, CoverageReasons = ["No approved declaration for the beta channel."],
            Reasons = ["No approved privacy declaration covers this release."],
        }, null);
        Assert.Contains("no approved privacy declaration covers this release", none.Text);
        Assert.Contains("No approved declaration for the beta channel.", none.Text);
        Assert.Contains("report mode", none.Text);
    }

    private string Deb(string name, string control)
    {
        static byte[] Tar(string path, string text)
        {
            using var ms = new MemoryStream();
            using (var w = new System.Formats.Tar.TarWriter(ms, leaveOpen: true))
                w.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, path) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            return ms.ToArray();
        }
        static byte[] Gz(byte[] b) { using var ms = new MemoryStream(); using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true)) gz.Write(b); return ms.ToArray(); }
        static byte[] Member(string n, byte[] data)
        {
            var h = Encoding.ASCII.GetBytes($"{n,-16}{"0",-12}{"0",-6}{"0",-6}{"100644",-8}{data.Length,-10}`\n");
            return [.. h, .. data, .. data.Length % 2 == 1 ? new byte[] { (byte)'\n' } : []];
        }
        var bytes = (byte[])[.. Encoding.ASCII.GetBytes("!<arch>\n"), .. Member("debian-binary", "2.0\n"u8.ToArray()), .. Member("control.tar.gz", Gz(Tar("./control", control))), .. Member("data.tar.gz", Gz(Tar("./x", "x")))];
        var f = _t.Combine(name);
        File.WriteAllBytes(f, bytes);
        return f;
    }

    private sealed class NullRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, Action<OutputStream, string>? onOutput, CancellationToken ct) => Task.FromResult(new ProcessResult(1, TimeSpan.Zero, false, false));
    }
}
