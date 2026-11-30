using HCG.ExecutableMaker.App.Services;

namespace HCG.ExecutableMaker.Tests;

/// <summary>
/// The application picker's routing and path handling (MacPackagePicker.cs is compiled into this project; it has no UI
/// dependencies). The AppKit panel itself is checked on a real Mac by the macOS CI job (hcg-ui-driver --package-picker-selftest).
/// </summary>
public sealed class MacPackagePickerTests
{
    [Fact]
    public void Apps_and_Xcode_projects_are_packages_and_other_patterns_are_files()
    {
        Assert.Equal(MacPackagePicker.ApplicationBundle, MacPackagePicker.PackageTypeFor(["*.app"]));
        Assert.Equal(MacPackagePicker.XcodeProject, MacPackagePicker.PackageTypeFor(["*.xcodeproj"]));
        Assert.Null(MacPackagePicker.PackageTypeFor(["*.zip"]));
        Assert.Null(MacPackagePicker.PackageTypeFor(["*.app", "*.zip"]));
        Assert.Null(MacPackagePicker.PackageTypeFor([]));
    }

    [Theory]
    [InlineData(MacPackagePicker.ApplicationBundle, true, true, MacPackagePicker.Route.NativePackagePanel)]
    [InlineData(MacPackagePicker.XcodeProject, true, true, MacPackagePicker.Route.NativePackagePanel)]
    [InlineData(MacPackagePicker.ApplicationBundle, true, false, MacPackagePicker.Route.FolderPicker)]   // macOS 10.15: no package types
    [InlineData(MacPackagePicker.ApplicationBundle, false, false, MacPackagePicker.Route.FilePicker)]   // Windows, Linux: unchanged
    [InlineData(null, true, true, MacPackagePicker.Route.FilePicker)]                                   // ordinary files: unchanged
    public void The_route_depends_on_the_package_type_and_the_computer(string? type, bool mac, bool mac11, MacPackagePicker.Route expected) =>
        Assert.Equal(expected, MacPackagePicker.RouteFor(type, mac, mac11));

    [Theory]
    [InlineData("/Applications/HCG Mail.app/", "/Applications/HCG Mail.app")]
    [InlineData("/Applications/HCG Mail.app", "/Applications/HCG Mail.app")]
    [InlineData("/Users/ola/Nedlastinger/Ålesund – Ünïcødé/HCG Mail.app//", "/Users/ola/Nedlastinger/Ålesund – Ünïcødé/HCG Mail.app")]
    [InlineData("/Volumes/Build Disk/Xcode 16.app/", "/Volumes/Build Disk/Xcode 16.app")]
    [InlineData("/", "/")]
    public void Picked_paths_keep_spaces_and_Unicode_and_lose_only_the_trailing_slash(string picked, string expected) =>
        Assert.Equal(expected, MacPackagePicker.Normalize(picked));

    [Fact]
    public void A_decomposed_path_from_AppKit_is_kept_as_returned_and_compares_equal_to_the_typed_one()
    {
        var typed = "/Users/ola/Ålesund – Ünïcødé/HCG Mail.app";
        var fromAppKit = typed.Normalize(System.Text.NormalizationForm.FormD);
        Assert.NotEqual(typed, fromAppKit);
        Assert.Equal(fromAppKit, MacPackagePicker.Normalize(fromAppKit + "/"));      // the bytes that reach the item
        Assert.True(MacPackagePicker.SameText(typed, MacPackagePicker.Normalize(fromAppKit)));
        Assert.False(MacPackagePicker.SameText(typed, "/Users/ola/Alesund/HCG Mail.app"));
    }

    [Fact]
    public void A_picked_Unicode_path_opens_the_item_on_this_file_system()
    {
        using var t = new TempDir();
        var app = Directory.CreateDirectory(t.Combine("Ålesund – Ünïcødé", "Hello Avalonia.app", "Contents")).Parent!.FullName;
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), "<plist/>");
        var picked = MacPackagePicker.Normalize(app + "/")!;
        Assert.True(File.Exists(Path.Combine(picked, "Contents", "Info.plist")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Nothing_picked_stays_nothing(string? picked) => Assert.Null(MacPackagePicker.Normalize(picked));
}
