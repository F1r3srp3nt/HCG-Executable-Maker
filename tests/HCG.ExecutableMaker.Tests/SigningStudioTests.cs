using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using HCG.ExecutableMaker.Account.Store;
using HCG.ExecutableMaker.BuildEngine.Distribution;
using HCG.ExecutableMaker.BuildEngine.SigningApi;
using HCG.Signing.Contract;
using HCG.SigningStudio.Core;
using Xunit;

namespace HCG.ExecutableMaker.Tests;

/// <summary>The hcg-signing/1 interface on Maker's side: validation, capabilities, publisher claims, the Store handoff.</summary>
public sealed class SigningApiTests : IDisposable
{
    private readonly TempDir _t = new();
    public void Dispose() => _t.Dispose();

    private static SigningRequest Sign(SignRequest s) => new() { Protocol = SigningProtocol.Id, Operation = SigningOperation.Sign, Sign = s };

    [Fact]
    public void A_request_is_strict_JSON_with_absolute_paths_and_no_test_identity_mix()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SigningRequest>("""{"protocol":"hcg-signing/1","operation":"inspect","inspect":{"input":"/x"},"shell":"rm -rf /"}""", SigningProtocol.Json));
        Assert.Contains(SigningApiService.Validate(new SigningRequest { Protocol = "hcg-signing/2", Operation = SigningOperation.Diagnose }), p => p.Contains("speaks hcg-signing/1"));
        var app = Directory.CreateDirectory(_t.Combine("A.app")).FullName;
        Assert.Contains(SigningApiService.Validate(Sign(new SignRequest { Input = "relative/A.app", OutputDirectory = _t.Combine("out") })), p => p.Contains("absolute path"));
        Assert.Contains(SigningApiService.Validate(Sign(new SignRequest { Input = app, OutputDirectory = _t.Combine("out"), TestSignature = true, IdentitySha1 = new string('A', 40) })),
            p => p.Contains("TEST signature uses no certificate"));
        Assert.Contains(SigningApiService.Validate(Sign(new SignRequest { Input = app, OutputDirectory = _t.Combine("out"), IdentitySha1 = "$(whoami)" })), p => p.Contains("40-character SHA-1"));
        Assert.Contains(SigningApiService.Validate(Sign(new SignRequest { Input = app, OutputDirectory = _t.Combine("out"), NotaryProfile = "a\nb" })), p => p.Contains("not a valid profile name"));
        Assert.Empty(SigningApiService.Validate(Sign(new SignRequest { Input = app, OutputDirectory = _t.Combine("out"), TestSignature = true })));
    }

    [Fact]
    public void Capabilities_offer_macOS_only_where_it_runs_and_never_claim_an_unexposed_platform()
    {
        var linux = SigningApiService.Capabilities("/opt/maker", mac: false);
        Assert.Equal("hcg-signing/1", linux.Protocol);
        Assert.Equal(PlatformSupport.NotOnThisHost, linux.Platforms.Single(p => p.Platform == "macos").Support);
        Assert.All(linux.Platforms.Where(p => p.Platform != "macos"), p => { Assert.Equal(PlatformSupport.NotYetExposed, p.Support); Assert.Empty(p.Operations); });
        Assert.Equal(PlatformSupport.Supported, SigningApiService.Capabilities("/x", mac: true).Platforms.Single(p => p.Platform == "macos").Support);
        Assert.Equal("--ship-to-store", linux.StoreUpload.Flag);
    }

    [Fact]
    public void Owner_and_publisher_are_recorded_only_where_the_registry_states_them_and_never_as_the_certificate_identity()
    {
        var silent = SigningApiService.ClaimFor(new StoreProduct("hcg-mail", "HCG Mail", "central") { CentralId = "hcg.mail" });
        Assert.False(silent.Verified);
        Assert.Null(silent.Owner);
        Assert.Null(silent.Publisher);
        Assert.Contains("does not state an owner or publisher", silent.Statement);
        var stated = SigningApiService.ClaimFor(new StoreProduct("hcg-mail", "HCG Mail", "central") { Owner = "Hakmi Capital Group", Publisher = "Hakmi Capital Group" });
        Assert.True(stated.Verified);
        Assert.Equal("Hakmi Capital Group", stated.Publisher);
        Assert.Contains("not, the legal identity in the platform certificate", stated.Statement);
        var products = SigningApiService.Products([new StoreProduct("hcg-mail", "HCG Mail", "central")], "https://store.example/", "me@example.test");
        Assert.Contains("verified by HCG Store", products.ToJsonString());
    }

    [Fact]
    public void Engine_step_lines_become_step_events()
    {
        Assert.Equal(("Copy", "passed", "App.app copied"), SigningApiService.StepLine("PASS  Copy — App.app copied"));
        Assert.Equal(("Notary credentials", "failed", "Not started: x"), SigningApiService.StepLine("FAIL  Notary credentials — Not started: x"));
        Assert.Null(SigningApiService.StepLine("some tool output"));
    }

    /// <summary>A signed output folder as a TEST sign run leaves it: a real ZIP of an app, and Studio's report naming it.</summary>
    private (string Dir, string Zip) SignedOutput(bool test, bool ready)
    {
        var dir = Directory.CreateDirectory(_t.Combine("signed")).FullName;
        var app = _t.Combine("stage", "Demo.app");
        Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"),
            "<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>Demo</string><key>CFBundleIdentifier</key><string>com.example.demo</string>" +
            "<key>CFBundleShortVersionString</key><string>1.0.0</string><key>CFBundleVersion</key><string>3</string><key>CFBundlePackageType</key><string>APPL</string><key>LSMinimumSystemVersion</key><string>12.0</string></dict></plist>");
        File.WriteAllBytes(Path.Combine(app, "Contents", "MacOS", "Demo"), MachOFixture.Build(platform: 1, minos: "12.0", dylibs: ["/usr/lib/libSystem.B.dylib"]));
        var zip = Path.Combine(dir, "Demo-adhoc-TEST-not-for-distribution.app.zip");
        ZipFile.CreateFromDirectory(Path.GetDirectoryName(app)!, zip);
        var sha = HCG.ExecutableMaker.Core.Checksums.Sha256FileAsync(zip).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(dir, SigningApiService.StudioReportName), JsonSerializer.Serialize(new
        {
            testSignature = test, files = new[] { new SignedFile(zip, sha, new FileInfo(zip).Length, null) },
            readyForStore = ready ? new[] { zip } : [], storeNote = ready ? null : "Not ready for Ship to Store: not notarized.",
            platformSigner = new PlatformSigner { Kind = test ? "ad-hoc" : "developer-id", TestSignature = test, Statement = "s" },
        }, SigningProtocol.Report));
        return (dir, zip);
    }

    private SigningApiService Api() => new(new RecordingProcessRunner(_ => (1, "", "codesign: not on this host")), _t.Combine("logs"), isMac: false, tempDirectory: _t.Path);

    private static StoreHandoffRequest Handoff(string dir, string zip) => new()
    {
        SignedOutput = dir, Files = [zip], ProductId = "hcg-signing-studio-slice", ReleaseVersion = "1.0.0", BuildNumber = "3",
        Product = new ProductSelection("hcg-signing-studio-slice", null, null, SigningApiService.Unverified("Chosen for a test.")),
    };

    [Fact]
    public async Task A_TEST_handoff_is_a_labelled_private_draft_that_publishes_nothing_and_only_a_local_TEST_Store_accepts()
    {
        var (dir, zip) = SignedOutput(test: true, ready: false);
        var h = await Api().StoreHandoffAsync(Handoff(dir, zip), CancellationToken.None);
        Assert.True(h.TestSignature);
        Assert.False(h.Publishes);
        var manifest = JsonNode.Parse(File.ReadAllText(h.Manifest))!;
        Assert.Equal("private", (string?)manifest["release"]!["eligibility"]);
        Assert.False(manifest["publishes"]!.GetValue<bool>());
        Assert.True(manifest["testSignature"]!.GetValue<bool>());
        Assert.StartsWith("TEST SIGNATURE", (string?)manifest["release"]!["releaseNotes"]![0]);
        Assert.Equal(h.Files.Single().Sha256, (string?)manifest["artifacts"]![0]!["declare"]!["sha256"]);
        var handoff = JsonNode.Parse(File.ReadAllText(h.Handoff))!;
        Assert.False(handoff["publishes"]!.GetValue<bool>());
        Assert.False(handoff["product"]!["claim"]!["verified"]!.GetValue<bool>());
        Assert.Contains("legal identity", (string?)handoff["publisherStatement"]);

        // Maker's own Ship to Store loads the manifest, and refuses a real Store for TEST signatures.
        var (release, files) = StoreSubmission.Load(h.Manifest);
        Assert.Equal("private", release.Eligibility);
        Assert.Single(files);
        Assert.True(StoreSubmission.IsTestSignature(h.Manifest));
        Assert.Contains("never go to store.hakmicapitalgroup.com", StoreSubmission.UploadRefusal(true, new Uri("https://store.hakmicapitalgroup.com/")));
        Assert.Null(StoreSubmission.UploadRefusal(true, new Uri("http://127.0.0.1:8787/")));
        Assert.Null(StoreSubmission.UploadRefusal(false, new Uri("https://store.hakmicapitalgroup.com/")));
    }

    [Fact]
    public async Task Only_unchanged_files_of_this_sign_run_and_only_ready_Developer_ID_files_are_handed_off()
    {
        var (dir, zip) = SignedOutput(test: false, ready: false);
        Assert.Equal("not-ready", (await Assert.ThrowsAsync<SigningApiException>(() => Api().StoreHandoffAsync(Handoff(dir, zip), CancellationToken.None))).Code);
        var other = _t.Write("signed/other.zip", "x");
        Assert.Equal("not-from-this-run", (await Assert.ThrowsAsync<SigningApiException>(() => Api().StoreHandoffAsync(Handoff(dir, other), CancellationToken.None))).Code);
        File.AppendAllText(zip, "tampered");
        Assert.Equal("changed", (await Assert.ThrowsAsync<SigningApiException>(() => Api().StoreHandoffAsync(Handoff(dir, zip), CancellationToken.None))).Code);
        File.Delete(Path.Combine(dir, SigningApiService.StudioReportName));
        Assert.Equal("not-signed-here", (await Assert.ThrowsAsync<SigningApiException>(() => Api().StoreHandoffAsync(Handoff(dir, zip), CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Inspect_reads_an_app_inside_a_ZIP_without_extracting_outside_its_staging_folder()
    {
        var (dir, zip) = SignedOutput(test: true, ready: false);
        var o = await Api().InspectAsync(new InspectRequest(zip), CancellationToken.None);
        Assert.True(o["isZip"]!.GetValue<bool>());
        Assert.Equal("com.example.demo", (string?)o["bundleIdentifier"]);
        Assert.Null((string?)o["problem"]);
        Assert.Empty(Directory.EnumerateDirectories(_t.Path, "hcg-signing-inspect-*")); // staging removed
    }

    [Fact]
    public async Task Inspect_finds_the_app_inside_an_enclosing_folder_and_refuses_an_ambiguous_ZIP()
    {
        var (_, zip) = SignedOutput(test: true, ready: false);
        var staged = _t.Combine("stage", "Demo.app");
        var root = _t.Combine("finder");
        foreach (var f in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(root, "Demo 1.0 – Ünïcødé", "Demo.app", Path.GetRelativePath(staged, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target);
        }
        var enclosed = _t.Combine("in", "Demo 1.0.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(enclosed)!);
        ZipFile.CreateFromDirectory(root, enclosed);
        var o = await Api().InspectAsync(new InspectRequest(enclosed), CancellationToken.None);
        Assert.Null((string?)o["problem"]);
        Assert.Equal("com.example.demo", (string?)o["bundleIdentifier"]);

        Directory.Move(Path.Combine(root, "Demo 1.0 – Ünïcødé", "Demo.app"), Path.Combine(root, "Demo.app"));
        ZipFile.ExtractToDirectory(zip, Path.Combine(root, "Second"));
        var ambiguous = _t.Combine("in", "Two.zip");
        ZipFile.CreateFromDirectory(root, ambiguous);
        var two = await Api().InspectAsync(new InspectRequest(ambiguous), CancellationToken.None);
        Assert.Contains("holds 2 apps", (string?)two["problem"]);
        Assert.Empty(Directory.EnumerateDirectories(_t.Path, "hcg-signing-inspect-*"));
    }
}

/// <summary>Signing Studio's client side: finding Maker, compatibility, trust, and starting it without a shell.</summary>
public sealed class SigningStudioClientTests : IDisposable
{
    private readonly TempDir _t = new();
    public void Dispose() => _t.Dispose();

    private static string Caps(string protocol = "hcg-signing/1", int minor = 0, string version = "0.4.0", PlatformSupport mac = PlatformSupport.Supported) =>
        JsonSerializer.Serialize(new Capabilities
        {
            Protocol = protocol, ProtocolMinor = minor, MakerVersion = version, SourceCommit = new string('a', 40), Executable = "/x", Host = "macos",
            Platforms = [new PlatformCapability("macos", mac, ["sign"], "d"), new PlatformCapability("windows", PlatformSupport.NotYetExposed, [], "not yet")],
            StoreUpload = new StoreUploadCommand("--ship-to-store", [], ""),
        }, SigningProtocol.Lenient);

    [Fact]
    public void Compatibility_is_judged_from_Maker_own_capabilities_and_explained()
    {
        Assert.Equal(MakerState.Compatible, MakerLocator.Judge("/m", "test", Caps(), mac: true).State);
        Assert.Equal(MakerState.IncompatibleProtocol, MakerLocator.Judge("/m", "test", Caps("hcg-signing/2"), mac: true).State);
        Assert.Equal(MakerState.TooOld, MakerLocator.Judge("/m", "test", Caps(version: "0.3.1"), mac: true).State);
        Assert.Equal(MakerState.PlatformUnavailable, MakerLocator.Judge("/m", "test", Caps(mac: PlatformSupport.NotOnThisHost), mac: true).State);
        Assert.Equal(MakerState.Compatible, MakerLocator.Judge("/m", "test", Caps(mac: PlatformSupport.NotOnThisHost), mac: false).State); // inspection elsewhere
        var junk = MakerLocator.Judge("/m", "test", "HCG Executable Maker 0.3.0 (usage …)", mac: true);
        Assert.Equal(MakerState.NoSigningInterface, junk.State);
        Assert.Contains("0.4.0 or later", junk.Explanation);
    }

    [Fact]
    public void Candidates_put_the_chosen_Maker_first_then_the_environment_then_standard_locations()
    {
        var home = _t.Combine("home");
        var build = Directory.CreateDirectory(Path.Combine(home, "HCG-Executable-Maker-builds", "abc123", "package", "HCG Executable Maker.app")).FullName;
        var c = MakerLocator.Candidates("/chosen/HCGExecutableMaker", n => n == MakerLocator.EnvironmentVariable ? "/env/HCGExecutableMaker" : null, home, mac: true, windows: false);
        Assert.Equal("/chosen/HCGExecutableMaker", c[0].Path);
        Assert.Equal("/env/HCGExecutableMaker", c[1].Path);
        Assert.Contains(c, x => x.Path == Path.Combine("/Applications", "HCG Executable Maker.app", "Contents", "MacOS", "HCGExecutableMaker"));
        Assert.Contains(c, x => x.Path == Path.Combine(build, "Contents", "MacOS", "HCGExecutableMaker") && x.Source.StartsWith("local build", StringComparison.Ordinal));
    }

    /// <summary>A stand-in Maker: records its exact arguments, answers capabilities, streams events, honours "cancel".</summary>
    private string FakeMaker(string mode)
    {
        var args = _t.Combine("args.txt");
        var caps = _t.Write("caps.json", Caps(mac: PlatformSupport.NotOnThisHost));
        var script = _t.Write("bin/HCGExecutableMaker", string.Join("\n",
            "#!/bin/sh",
            $"printf '%s\\n' \"$@\" > '{args}'",
            $"if [ \"$2\" = capabilities ]; then cat '{caps}'; exit 0; fi",
            "echo '{\"type\":\"log\",\"text\":\"started\"}'",
            mode == "slow" ? "read line; echo '{\"type\":\"error\",\"code\":\"cancelled\",\"text\":\"Cancelled.\"}'; exit 130" : "",
            "echo '{\"type\":\"step\",\"step\":\"Copy\",\"status\":\"passed\",\"text\":\"copied\"}'",
            "echo '{\"type\":\"result\",\"result\":{\"ok\":true}}'", ""));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Fact]
    public async Task Maker_is_started_directly_with_fixed_arguments_and_request_data_never_reaches_a_command_line()
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in is a POSIX script
        var maker = await MakerLocator.ProbeAsync(FakeMaker("fast"), "test", mac: false);
        Assert.True(maker.IsCompatible, maker.Explanation);
        var client = new MakerClient(maker, _t.Combine("work"));
        var hostile = _t.Combine("x$(touch PWNED)`touch PWNED2`; rm -rf ~ &.app");
        Directory.CreateDirectory(hostile);
        var events = new List<SigningEvent>();
        var result = await client.RunAsync(new SigningRequest { Protocol = "", Operation = SigningOperation.Inspect, Inspect = new InspectRequest(hostile) }, events.Add, CancellationToken.None);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Contains(events, e => e.Type == EventType.Step && e.Step == "Copy");
        var args = File.ReadAllLines(_t.Combine("args.txt"));
        Assert.Equal(["--signing-api", "run", "--request"], args[..3]);
        Assert.Equal("--stdin-control", args[4]);
        Assert.DoesNotContain(args, a => a.Contains("PWNED", StringComparison.Ordinal));
        Assert.False(File.Exists(_t.Combine("work", "PWNED")) || File.Exists(_t.Combine("PWNED")));
        Assert.Empty(Directory.EnumerateFiles(_t.Combine("work"), "request-*.json")); // the request file is removed
    }

    [Fact]
    public async Task Cancelling_tells_Maker_on_standard_input_and_reports_the_cancellation()
    {
        if (OperatingSystem.IsWindows()) return;
        var maker = await MakerLocator.ProbeAsync(FakeMaker("slow"), "test", mac: false);
        var client = new MakerClient(maker, _t.Combine("work"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var events = new List<SigningEvent>();
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.RunAsync(new SigningRequest { Protocol = "", Operation = SigningOperation.Diagnose }, events.Add, cts.Token));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Contains(events, e => e.Type == EventType.Error && e.Code == "cancelled");
    }

    [Fact]
    public async Task A_Maker_others_can_replace_is_not_started()
    {
        if (OperatingSystem.IsWindows()) return;
        var script = FakeMaker("fast");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
        var m = await MakerLocator.ProbeAsync(script, "test", mac: false);
        Assert.Equal(MakerState.Untrusted, m.State);
        Assert.False(File.Exists(_t.Combine("args.txt")));  // never started
        Assert.Equal(MakerState.NotFound, (await MakerLocator.ProbeAsync(_t.Combine("nope"), "test", mac: false)).State);
    }

    [Fact]
    public void Settings_never_hold_secrets_only_the_chosen_Maker()
    {
        new StudioSettings { MakerPath = "/Applications/HCG Executable Maker.app/Contents/MacOS/HCGExecutableMaker", StoreOrigin = "https://store.example/" }.Save(_t.Path);
        var text = File.ReadAllText(_t.Combine("settings.json"));
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("https://store.example/", StudioSettings.Load(_t.Path).StoreOrigin);
    }
}
