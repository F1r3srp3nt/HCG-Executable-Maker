using HCG.ExecutableMaker.BuildEngine.MacDistribution;

namespace HCG.ExecutableMaker.Tests;

/// <summary>
/// Which app a signing ZIP holds. Supported: the app at the top (ditto --keepParent) or inside one enclosing distribution
/// folder (Finder's Compress on "HCG Mail-1.0.0-osx-arm64/"). Never a helper app inside a bundle; ambiguous or app-less
/// archives are refused with what they hold.
/// </summary>
public sealed class ZipAppLocatorTests : IDisposable
{
    private readonly TempDir _t = new();
    public void Dispose() => _t.Dispose();

    private string Root => _t.Combine("x");

    private string App(string relative, bool info = true)
    {
        var app = Path.Combine([Root, .. relative.Split('/')]);   // native separators, as the locator returns them (Windows too)
        Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
        if (info) File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), "<plist/>");
        return app;
    }

    private static readonly byte[] MachO = [0xCF, 0xFA, 0xED, 0xFE, .. new byte[60]];

    [Fact]
    public void The_app_at_the_top_is_found()
    {
        var app = App("HCG Mail.app");
        var r = ZipAppLocator.Locate(Root, "HCG Mail.app.zip");
        Assert.Equal(app, r.App);
        Assert.Equal("at the top of the archive", r.Location);
    }

    [Theory]
    [InlineData("HCG Mail-1.0.0-osx-arm64/HCG Mail.app", "HCG Mail-1.0.0-osx-arm64")]
    [InlineData("Distribution/HCG Mail-1.0.0/HCG Mail.app", "Distribution/HCG Mail-1.0.0")]
    [InlineData("Ålesund Utgåve 2/Ünïcødé App.app", "Ålesund Utgåve 2")]
    public void An_app_inside_an_enclosing_distribution_folder_is_found(string relative, string folder)
    {
        var app = App(relative);
        File.WriteAllText(Path.Combine(Root, relative.Split('/')[0], "README.txt"), "read me");
        var r = ZipAppLocator.Locate(Root, "HCG Mail-1.0.0-osx-arm64.zip");
        Assert.Equal(app, r.App);
        Assert.Equal($"inside the enclosing folder \"{folder}\"", r.Location);
        Assert.Null(r.Problem);
    }

    [Fact]
    public void A_helper_app_inside_the_bundle_is_never_a_candidate()
    {
        var app = App("HCG Mail-1.0.0/HCG Mail.app");
        App("HCG Mail-1.0.0/HCG Mail.app/Contents/Helpers/HCG Mail Helper.app");
        App("HCG Mail-1.0.0/HCG Mail.app/Contents/Library/LoginItems/Launcher.app");
        Assert.Equal(app, ZipAppLocator.Locate(Root, "m.zip").App);
    }

    [Fact]
    public void A_helper_app_alone_in_a_folder_three_levels_down_is_not_searched_for()
    {
        App("a/b/c/Deep.app");
        var r = ZipAppLocator.Locate(Root, "deep.zip");
        Assert.Null(r.App);
        Assert.Contains("holds no .app", r.Problem);
    }

    [Theory]
    [InlineData("HCG Mail.app", "Other.app")]
    [InlineData("HCG Mail-1.0.0/HCG Mail.app", "HCG Mail-1.0.0/HCG Mail Beta.app")]
    [InlineData("arm64/HCG Mail.app", "x64/HCG Mail.app")]
    public void Two_apps_are_refused_without_choosing(string a, string b)
    {
        App(a);
        App(b);
        var r = ZipAppLocator.Locate(Root, "two.zip");
        Assert.Null(r.App);
        Assert.Contains("holds 2 apps", r.Problem);
        Assert.Contains("does not choose", r.Problem);
        Assert.Contains(a, r.Problem);
        Assert.Contains(b, r.Problem);
    }

    [Fact]
    public void The_portable_publish_folder_is_explained_not_signed()
    {
        // Maker's portable ZIP: "<Product>-<version>-osx-arm64/" with the executable and its libraries, no bundle.
        var dir = Directory.CreateDirectory(Path.Combine(Root, "HCG Mail-1.0.0-osx-arm64")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "HCGMail"), MachO);
        File.WriteAllBytes(Path.Combine(dir, "libSkiaSharp.dylib"), MachO);
        var r = ZipAppLocator.Locate(Root, "HCG Mail-1.0.0-osx-arm64.zip");
        Assert.Null(r.App);
        Assert.Contains("holds no .app bundle", r.Problem);
        Assert.Contains("portable", r.Problem);
        Assert.Contains("HCG Mail-1.0.0-osx-arm64/", r.Problem);
    }

    [Fact]
    public void A_ZIP_inside_the_ZIP_is_named_and_not_opened()
    {
        // A downloaded GitHub Actions artifact: signing-input/<the real ZIP> + its checksum list, and a log.
        var dir = Directory.CreateDirectory(Path.Combine(Root, "signing-input")).FullName;
        File.WriteAllText(Path.Combine(dir, "HCGMail-1.0.0-osx-arm64-unsigned-app.zip"), "PK");
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS-signing-input.txt"), "x");
        File.WriteAllText(Path.Combine(Root, "package.log"), "log");
        var r = ZipAppLocator.Locate(Root, "hcg-mail-macos-signing-input-1.0.0.zip");
        Assert.Null(r.App);
        Assert.Contains("signing-input/HCGMail-1.0.0-osx-arm64-unsigned-app.zip, a ZIP inside this ZIP", r.Problem);
    }

    [Fact]
    public void Finder_metadata_and_hidden_folders_are_ignored()
    {
        var app = App("HCG Mail.app");
        App("__MACOSX/._HCG Mail.app");
        App(".hidden/Other.app");
        Assert.Equal(app, ZipAppLocator.Locate(Root, "m.zip").App);
    }

    [Fact]
    public void A_bundle_without_Info_plist_is_reported_as_incomplete()
    {
        App("Folder/Broken.app", info: false);
        var r = ZipAppLocator.Locate(Root, "b.zip");
        Assert.Null(r.App);
        Assert.Contains("without Contents/Info.plist", r.Problem);
    }

    [Fact]
    public void A_symbolic_link_to_an_app_is_never_followed_or_chosen()
    {
        var outside = _t.Combine("elsewhere", "Real.app");
        Directory.CreateDirectory(Path.Combine(outside, "Contents"));
        File.WriteAllText(Path.Combine(outside, "Contents", "Info.plist"), "<plist/>");
        Directory.CreateDirectory(Root);
        Directory.CreateSymbolicLink(Path.Combine(Root, "Link.app"), outside);
        Directory.CreateSymbolicLink(Path.Combine(Root, "Folder"), Path.GetDirectoryName(outside)!);
        var r = ZipAppLocator.Locate(Root, "l.zip");
        Assert.Null(r.App);
        Assert.Contains("holds no .app", r.Problem);
    }

    [Fact]
    public void An_empty_archive_says_so()
    {
        Directory.CreateDirectory(Root);
        Assert.Contains("It is empty.", ZipAppLocator.Locate(Root, "e.zip").Problem);
    }
}
