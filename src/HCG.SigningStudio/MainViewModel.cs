using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HCG.Signing.Contract;
using HCG.SigningStudio.Core;

namespace HCG.SigningStudio;

public sealed record Choice(string? Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ProductChoice(ProductSelection? Selection, string Label)
{
    public override string ToString() => Label;
}

public sealed record FileRow(string Name, string Sha256, string Size, string Passport);

/// <summary>
/// HCG Signing Studio's one window. Every operation runs in HCG Executable Maker through hcg-signing/1 (Maker's engine);
/// the view model only collects choices, shows Maker's answers and checks nothing it could get wrong on its own.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly Window _window;
    private StudioSettings _settings = StudioSettings.Load();
    private MakerClient? _client;
    private CancellationTokenSource? _cts;
    private SignResult? _signed;
    private string? _manifest;

    public MainViewModel(Window window)
    {
        _window = window;
        StoreOrigin = _settings.StoreOrigin ?? "";
        OutputDirectory = _settings.LastOutputDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "HCG Signing Studio");
        _ = DetectMakerAsync();
    }

    public bool IsMac => OperatingSystem.IsMacOS();

    // ---------- Engine (HCG Executable Maker) ----------
    public ObservableCollection<MakerInstallation> Installations { get; } = [];
    [ObservableProperty] private MakerInstallation? _selectedInstallation;
    [ObservableProperty] private string _engineSummary = "Looking for HCG Executable Maker…";
    [ObservableProperty] private bool _engineReady;

    // ---------- 1. Import ----------
    [ObservableProperty] private string _inputPath = "";
    [ObservableProperty] private string _inspectSummary = "Choose an already-built macOS .app, or a ZIP holding one.";
    [ObservableProperty] private string _currentSignature = "";

    // ---------- 2. Certificates and keys ----------
    public IReadOnlyList<Choice> Modes { get; } =
    [
        new("developer-id", "Developer ID — for distribution outside the Mac App Store (certificate and private key in your keychain)"),
        new("test", "TEST signature (ad-hoc) — no certificate, never notarized, NOT FOR DISTRIBUTION"),
    ];
    [ObservableProperty] private Choice? _selectedMode;
    public bool IsTest => SelectedMode?.Value == "test";
    public ObservableCollection<Choice> Identities { get; } = [];
    [ObservableProperty] private Choice? _selectedIdentity;
    public ObservableCollection<Choice> InstallerIdentities { get; } = [];
    [ObservableProperty] private Choice? _selectedInstaller;
    public ObservableCollection<string> Diagnosis { get; } = [];
    [ObservableProperty] private string _notaryResult = "";

    // ---------- 3. Product, owner and publisher ----------
    public ObservableCollection<ProductChoice> Products { get; } = [];
    [ObservableProperty] private ProductChoice? _selectedProduct;
    [ObservableProperty] private string _storeOrigin = "";
    [ObservableProperty] private string _productNote = "Products come from HCG Store: the ones Executable Maker's HCG session may publish. Owner and publisher are recorded only where HCG's registry states them.";
    [ObservableProperty] private string _unlistedProductId = "";

    // ---------- 4. Entitlements and preview ----------
    [ObservableProperty] private string _entitlementsPath = "";
    [ObservableProperty] private bool _entitlementsReviewed;
    public ObservableCollection<string> PreviewLines { get; } = [];
    [ObservableProperty] private bool _canSign;

    // ---------- 5. Sign, package, verify, notarize ----------
    [ObservableProperty] private string _outputDirectory;
    [ObservableProperty] private bool _makePkg;
    [ObservableProperty] private bool _makeDmg;
    [ObservableProperty] private bool _notarize;
    [ObservableProperty] private string _notaryProfile = "";
    [ObservableProperty] private string _releaseVersion = "";
    [ObservableProperty] private string _buildNumber = "";
    [ObservableProperty] private string _sourceRepository = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CancelCommand))] private bool _isBusy;
    [ObservableProperty] private string _log = "";

    // ---------- 6. Results ----------
    public ObservableCollection<FileRow> Files { get; } = [];
    public ObservableCollection<string> Steps { get; } = [];
    [ObservableProperty] private string _signerSummary = "";
    [ObservableProperty] private string _resultSummary = "";
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _resultIsTest;

    // ---------- 7. Ship to Store ----------
    [ObservableProperty] private string _handoffSummary = "";
    [ObservableProperty] private string _receiptSummary = "";
    [ObservableProperty] private string? _controlCenterUrl;
    [ObservableProperty] private bool _hasHandoff;

    private void Append(string line) => Dispatcher.UIThread.Post(() => Log = (Log.Length > 200_000 ? Log[^150_000..] : Log) + line + "\n");

    private void OnEvent(SigningEvent e)
    {
        if (e.Type == EventType.Step) Dispatcher.UIThread.Post(() => Steps.Add($"[{e.Status}] {e.Step} — {e.Text}"));
        else if (e.Type is EventType.Log or EventType.Error) Append(e.Text ?? "");
    }

    private async Task<JsonElement?> RunAsync(SigningRequest request)
    {
        if (_client is null) { Append("No compatible HCG Executable Maker is selected."); return null; }
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try { return await Task.Run(() => _client.RunAsync(request, OnEvent, _cts.Token)); }
        catch (OperationCanceledException) { Append("Cancelled."); return null; }
        catch (MakerOperationException ex) { Append($"Executable Maker: {ex.Message} ({ex.Code})"); return null; }
        finally { IsBusy = false; }
    }

    // ---------- Engine ----------

    [RelayCommand]
    private async Task DetectMakerAsync()
    {
        EngineSummary = "Looking for HCG Executable Maker…";
        var found = await Task.Run(() => MakerLocator.FindAllAsync(_settings.MakerPath));
        Installations.Clear();
        foreach (var m in found) Installations.Add(m);
        SelectedInstallation = found.FirstOrDefault(m => m.IsCompatible) ?? found.FirstOrDefault();
        if (found.Count == 0) EngineSummary = MakerLocator.MissingExplanation;
    }

    partial void OnSelectedInstallationChanged(MakerInstallation? value)
    {
        EngineReady = value?.IsCompatible == true;
        _client = EngineReady ? new MakerClient(value!, StudioSettings.WorkFolder) : null;
        EngineSummary = value is null ? MakerLocator.MissingExplanation
            : $"{value.Label}\nFound via {value.Source}. {value.Explanation}" +
              (value.Capabilities is { } c ? "\nPlatforms: " + string.Join(" · ", c.Platforms.Select(p => $"{p.Platform}: {p.Support switch { PlatformSupport.Supported => "supported", PlatformSupport.NotOnThisHost => "not on this computer", _ => "not offered yet" }}")) : "");
        if (EngineReady) { _ = DiagnoseAsync(); }
    }

    [RelayCommand]
    private async Task ChooseMakerAsync()
    {
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose HCG Executable Maker (…/HCG Executable Maker.app/Contents/MacOS/HCGExecutableMaker)", AllowMultiple = false,
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        var probed = await Task.Run(() => MakerLocator.ProbeAsync(path, "chosen in Signing Studio", OperatingSystem.IsMacOS()));
        Installations.Insert(0, probed);
        SelectedInstallation = probed;
        if (probed.IsCompatible) { _settings = _settings with { MakerPath = path }; _settings.Save(); }
    }

    // ---------- Import ----------

    [RelayCommand]
    private async Task ImportAppAsync()
    {
        var folder = await _window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the built .app", AllowMultiple = false });
        if (folder.FirstOrDefault()?.TryGetLocalPath() is { } p) { InputPath = p.TrimEnd('/'); await InspectAsync(); }
    }

    [RelayCommand]
    private async Task ImportZipAsync()
    {
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a ZIP that holds the .app", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("ZIP archives") { Patterns = ["*.zip"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p) { InputPath = p; await InspectAsync(); }
    }

    [RelayCommand]
    private async Task InspectAsync()
    {
        if (InputPath.Length == 0) return;
        if (await RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Inspect, Inspect = new InspectRequest(InputPath) }) is not { } r) return;
        string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        InspectSummary = r.TryGetProperty("problem", out var pr) && pr.ValueKind == JsonValueKind.String
            ? "Not signable as it is: " + pr.GetString()
            : $"{S("label")} · {S("bundleIdentifier")} · version {S("shortVersion")} (build {S("buildVersion")}) · {string.Join("/", r.GetProperty("architectures").EnumerateArray().Select(a => a.GetString()))} · " +
              $"minimum macOS {S("minimumSystemVersion")} · {r.GetProperty("machOFiles").GetInt32()} Mach-O file(s){(r.GetProperty("dotNet").GetBoolean() ? " · .NET app (needs com.apple.security.cs.allow-jit)" : "")}\nSHA-256 of the input: {S("sha256")}";
        CurrentSignature = r.TryGetProperty("currentSignature", out var cs) && cs.ValueKind == JsonValueKind.Object
            ? "Current signature: " + string.Join(" · ", cs.EnumerateObject().Where(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False).Select(p => $"{p.Name} {p.Value}"))
            : "";
        if (ReleaseVersion.Length == 0) ReleaseVersion = S("shortVersion");
        if (BuildNumber.Length == 0) BuildNumber = S("buildVersion");
        await PreviewAsync();
    }

    // ---------- Certificates and keys ----------

    [RelayCommand]
    private async Task DiagnoseAsync()
    {
        if (await RunAsync(new SigningRequest
            {
                Protocol = SigningProtocol.Id, Operation = SigningOperation.Diagnose,
                Diagnose = new DiagnoseRequest(MakePkg, Notarize && NotaryProfile.Trim().Length > 0 ? NotaryProfile.Trim() : null),
            }) is not { } r) return;
        Diagnosis.Clear();
        Identities.Clear();
        InstallerIdentities.Clear();
        InstallerIdentities.Add(new Choice(null, "Unsigned .pkg — local testing only"));
        if (!r.GetProperty("supported").GetBoolean()) { Diagnosis.Add(r.GetProperty("note").GetString() ?? ""); return; }
        foreach (var i in r.GetProperty("applicationIdentities").EnumerateArray()) Identities.Add(new Choice(i.GetProperty("sha1").GetString(), i.GetProperty("subject").GetString() ?? ""));
        foreach (var i in r.GetProperty("installerIdentities").EnumerateArray()) InstallerIdentities.Add(new Choice(i.GetProperty("sha1").GetString(), i.GetProperty("subject").GetString() ?? ""));
        var d = r.GetProperty("diagnosis");
        foreach (var key in new[] { "application", "installer" })
        {
            var f = d.GetProperty(key);
            Diagnosis.Add($"{f.GetProperty("title").GetString()}: {f.GetProperty("detail").GetString()}");
            if (f.TryGetProperty("remedy", out var rem) && rem.ValueKind == JsonValueKind.String) Diagnosis.Add("    What to do: " + rem.GetString());
        }
        if (d.TryGetProperty("otherIdentities", out var others)) foreach (var o in others.EnumerateArray()) Diagnosis.Add(o.GetString() ?? "");
        SelectedIdentity = Identities.FirstOrDefault();
        SelectedInstaller = InstallerIdentities.Skip(1).FirstOrDefault() ?? InstallerIdentities[0];
        NotaryResult = r.TryGetProperty("notary", out var n) ? n.GetProperty("detail").GetString() ?? "" : "";
        SelectedMode ??= Identities.Count > 0 ? Modes[0] : Modes[1];
        await PreviewAsync();
    }

    partial void OnSelectedModeChanged(Choice? value) { OnPropertyChanged(nameof(IsTest)); if (IsTest) Notarize = false; _ = PreviewAsync(); }
    partial void OnSelectedIdentityChanged(Choice? value) => _ = PreviewAsync();
    partial void OnEntitlementsReviewedChanged(bool value) => _ = PreviewAsync();
    partial void OnMakePkgChanged(bool value) => _ = PreviewAsync();

    // ---------- Product ----------

    [RelayCommand]
    private async Task LoadProductsAsync()
    {
        if (await RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Products, Products = new ProductsRequest(StoreOrigin.Trim().Length > 0 ? StoreOrigin.Trim() : null) }) is not { } r) return;
        Products.Clear();
        if (!r.GetProperty("available").GetBoolean()) { ProductNote = r.GetProperty("reason").GetString() ?? "HCG Store is not available."; return; }
        foreach (var p in r.GetProperty("products").EnumerateArray())
        {
            var claim = p.GetProperty("claim").Deserialize<PublisherClaim>(SigningProtocol.Lenient)!;
            var sel = new ProductSelection(p.GetProperty("productId").GetString()!, p.TryGetProperty("centralId", out var c) ? c.GetString() : null, p.GetProperty("title").GetString(), claim);
            Products.Add(new ProductChoice(sel, $"{sel.Title} ({sel.ProductId}) — publishing permission verified by HCG Store" +
                                               (claim.Verified ? $"; owner {claim.Owner ?? "not stated"}, publisher {claim.Publisher ?? "not stated"} (registry)" : "; owner/publisher not stated by the registry")));
        }
        ProductNote = $"{Products.Count} product(s) this account may publish, from {r.GetProperty("store").GetString()} ({r.GetProperty("account").GetString()}). " +
                      "A publisher label never changes the certificate's legal identity; both are recorded separately.";
        SelectedProduct = Products.FirstOrDefault();
    }

    private ProductSelection? Product() => SelectedProduct?.Selection ?? (UnlistedProductId.Trim() is { Length: > 0 } id
        ? new ProductSelection(id, null, null, new PublisherClaim(null, null, false, "not verified",
            "Typed in Signing Studio, not confirmed by HCG's registry: no owner or publisher is recorded."))
        : null);

    // ---------- Entitlements and preview ----------

    [RelayCommand]
    private async Task ChooseEntitlementsAsync()
    {
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "The app's entitlements plist", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("Entitlements") { Patterns = ["*.entitlements", "*.plist"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p) { EntitlementsPath = p; EntitlementsReviewed = false; await PreviewAsync(); }
    }

    private SignRequest Request() => new()
    {
        Input = InputPath, OutputDirectory = OutputDirectory, TestSignature = IsTest,
        IdentitySha1 = IsTest ? null : SelectedIdentity?.Value,
        Entitlements = EntitlementsPath.Length > 0 ? EntitlementsPath : null, EntitlementsReviewed = EntitlementsReviewed,
        MakePkg = MakePkg, MakeDmg = MakeDmg, InstallerSha1 = MakePkg && !IsTest ? SelectedInstaller?.Value : null,
        NotaryProfile = Notarize && !IsTest && NotaryProfile.Trim().Length > 0 ? NotaryProfile.Trim() : null,
        ReleaseVersion = ReleaseVersion.Length > 0 ? ReleaseVersion : null, BuildNumber = BuildNumber.Length > 0 ? BuildNumber : null,
        SourceRepository = SourceRepository.Length > 0 ? SourceRepository : null, Product = Product(),
    };

    [RelayCommand]
    private async Task PreviewAsync()
    {
        PreviewLines.Clear();
        CanSign = false;
        if (InputPath.Length == 0 || _client is null || IsBusy) return;
        if (await RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Preview, Sign = Request() }) is not { } r) return;
        CanSign = r.GetProperty("canRun").GetBoolean();
        if (IsTest) PreviewLines.Add("TEST SIGNATURE: ad-hoc, no certificate, never notarized. The files are labelled TEST and are never offered for public distribution.");
        if (r.TryGetProperty("identity", out var id) && id.ValueKind == JsonValueKind.Object)
            PreviewLines.Add($"Signer: {id.GetProperty("subject").GetString()} · team {id.GetProperty("teamId").GetString()} · SHA-1 {id.GetProperty("sha1").GetString()}");
        foreach (var key in new[] { "problems", "warnings", "entitlements", "outputs" })
            if (r.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var x in a.EnumerateArray()) PreviewLines.Add(key switch { "problems" => "✗ ", "warnings" => "⚠ ", "entitlements" => "entitlement: ", _ => "output: " } + x.GetString());
        if (r.TryGetProperty("note", out var note)) PreviewLines.Add(note.GetString() ?? "");
        if (Notarize && !IsTest) PreviewLines.Add("Notarization was requested explicitly: the notary profile is checked with Apple before anything is signed.");
    }

    // ---------- Sign ----------

    [RelayCommand]
    private async Task SignAsync()
    {
        Steps.Clear(); Files.Clear(); HasResult = false; HasHandoff = false; _manifest = null;
        _settings = _settings with { LastOutputDirectory = OutputDirectory }; _settings.Save();
        if (await RunAsync(new SigningRequest { Protocol = SigningProtocol.Id, Operation = SigningOperation.Sign, Sign = Request() }) is not { } r) return;
        _signed = r.Deserialize<SignResult>(SigningProtocol.Lenient)!;
        ResultIsTest = _signed.TestSignature;
        foreach (var f in _signed.Files) Files.Add(new FileRow(Path.GetFileName(f.Path), f.Sha256, $"{f.Size:N0} bytes", f.Passport is null ? "—" : Path.GetFileName(f.Passport)));
        SignerSummary = _signed.Signer is { } s
            ? (s.TestSignature ? "TEST SIGNATURE (ad-hoc): no certificate, no signer identity. " : $"Certificate subject: {s.CertificateSubject} · team {s.TeamId} · SHA-1 {s.CertificateSha1} · SHA-256 {s.CertificateSha256 ?? "not read"}. ") + s.Statement
            : "Signer details are read on a Mac.";
        ResultSummary = (_signed.Succeeded ? "Signed and verified by Executable Maker." : "Signing did not complete; the steps say why.") +
                        $" Source commit: {_signed.SourceCommit ?? "unknown (choose the app's source checkout to record it)"}." +
                        (_signed.Report is { } rep ? $"\nSigning report: {rep}" : "") + (_signed.StudioReport is { } sr ? $"\nStudio report: {sr}" : "") +
                        (_signed.Product is { } p ? $"\nProduct: {p.ProductId}; owner/publisher: {(p.Claim.Verified ? $"{p.Claim.Owner ?? "—"} / {p.Claim.Publisher ?? "—"} (registry)" : "not recorded (not stated by HCG's registry)")}." : "") +
                        $"\n{_signed.StoreNote}";
        HasResult = true;
    }

    private bool CanCancel() => IsBusy;
    [RelayCommand(CanExecute = nameof(CanCancel))] private void Cancel() => _cts?.Cancel();

    // ---------- Ship to Store ----------

    [RelayCommand]
    private async Task PrepareHandoffAsync()
    {
        if (_signed is null || Product() is not { } product) { HandoffSummary = "Sign first, and choose a product (from HCG Store, or type its ID)."; return; }
        var files = _signed.TestSignature ? _signed.Files.Where(f => f.Path.EndsWith(".zip", StringComparison.Ordinal)).Select(f => f.Path).ToList() : _signed.ReadyForStore.ToList();
        if (files.Count == 0) { HandoffSummary = "Nothing to hand off: " + (_signed.StoreNote ?? "no file is ready for HCG Store."); return; }
        if (await RunAsync(new SigningRequest
            {
                Protocol = SigningProtocol.Id, Operation = SigningOperation.StoreHandoff,
                StoreHandoff = new StoreHandoffRequest { SignedOutput = OutputDirectory, Files = files, ProductId = product.ProductId, ReleaseVersion = ReleaseVersion, BuildNumber = BuildNumber, Product = product },
            }) is not { } r) return;
        var h = r.Deserialize<StoreHandoffResult>(SigningProtocol.Lenient)!;
        _manifest = h.Manifest;
        HandoffSummary = $"Prepared (nothing sent, nothing published):\n{h.Manifest}\n{h.Handoff}\n{h.UploadPolicy}";
        HasHandoff = true;
    }

    [RelayCommand]
    private async Task ShipToStoreAsync()
    {
        if (_manifest is null || _client is null) return;
        _settings = _settings with { StoreOrigin = StoreOrigin.Trim().Length > 0 ? StoreOrigin.Trim() : null }; _settings.Save();
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var receipt = await Task.Run(() => _client.ShipToStoreAsync(_manifest, StoreOrigin.Trim().Length > 0 ? StoreOrigin.Trim() : null, Append, _cts.Token));
            string S(string n) => receipt.TryGetProperty(n, out var v) ? v.ToString() : "";
            ReceiptSummary = $"Private draft {S("releaseId")}: {S("productTitle")} {S("version")} (build {S("build")}) — {S("status")}, requested {S("requestedEligibility")}. Published: no." +
                             (S("testSignature") == "True" ? " TEST SIGNATURE: on a TEST Store only." : "");
            ControlCenterUrl = receipt.TryGetProperty("controlCenterUrl", out var u) ? u.GetString() : null;
        }
        catch (MakerOperationException ex) { ReceiptSummary = ex.Message; }
        catch (OperationCanceledException) { ReceiptSummary = "Cancelled."; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void OpenControlCenter()
    {
        // Only http(s) links from HCG Store's own receipt are opened, by the system's browser.
        if (ControlCenterUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)))
            Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
    }
}
