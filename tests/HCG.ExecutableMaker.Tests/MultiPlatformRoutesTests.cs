using HCG.ExecutableMaker.BuildEngine.MacXcode;
using HCG.ExecutableMaker.Domain;
using HCG.ExecutableMaker.ProjectInspection;
using HCG.ExecutableMaker.ProjectInspection.MacXcode;
using HCG.ExecutableMaker.ProjectInspection.Swift;
using Xunit;

namespace HCG.ExecutableMaker.Tests;

/// <summary>
/// One repository, an iPhone app and a macOS app, shaped like HCG LifeOS (synthetic: no product's source):
/// <list type="bullet">
/// <item>Package.swift at the root, the shared package both apps use as the local package "..";</item>
/// <item>App/Desk.xcodeproj, the macOS app, with two app targets and a shared scheme each ("Desk" for the founder
/// edition, "Desk Release" for the public one);</item>
/// <item>Companion/HelloIOS.xcodeproj, the iPhone app, which leads the inspection;</item>
/// <item>a Node.js tool in integration/.</item>
/// </list>
/// Imported as a whole, the iPhone app leads as before, and the macOS app is offered as its own build route: built by
/// the macOS Xcode provider in New Build, never routed to Mobile Build Studio. Neither project is converted.
/// </summary>
public sealed class MultiPlatformRoutesTests : IDisposable
{
    private readonly TempDir _t = new();
    public void Dispose() => _t.Dispose();

    private const string MacPbx = """
        // !$*UTF8*$!
        {
        	archiveVersion = 1;
        	objectVersion = 60;
        	objects = {
        		T1 = {
        			isa = PBXNativeTarget;
        			buildConfigurationList = L1;
        			buildPhases = ( );
        			name = "Desk Release";
        			packageProductDependencies = ( D1 );
        			productName = "Desk Release";
        			productType = "com.apple.product-type.application";
        		};
        		T2 = {
        			isa = PBXNativeTarget;
        			buildConfigurationList = L2;
        			buildPhases = ( );
        			name = Desk;
        			packageProductDependencies = ( D1, D2 );
        			productName = Desk;
        			productType = "com.apple.product-type.application";
        		};
        		L1 = {isa = XCConfigurationList; buildConfigurations = ( C1, C2 ); };
        		C1 = {isa = XCBuildConfiguration; name = Debug; buildSettings = { CODE_SIGN_IDENTITY = "-"; GENERATE_INFOPLIST_FILE = YES; MACOSX_DEPLOYMENT_TARGET = 14.0; MARKETING_VERSION = 0.2.0; CURRENT_PROJECT_VERSION = 2; PRODUCT_BUNDLE_IDENTIFIER = com.example.desk.release; PRODUCT_NAME = "Example Desk"; SDKROOT = macosx; }; };
        		C2 = {isa = XCBuildConfiguration; name = Release; buildSettings = { CODE_SIGN_IDENTITY = "-"; GENERATE_INFOPLIST_FILE = YES; MACOSX_DEPLOYMENT_TARGET = 14.0; MARKETING_VERSION = 0.2.0; CURRENT_PROJECT_VERSION = 2; PRODUCT_BUNDLE_IDENTIFIER = com.example.desk.release; PRODUCT_NAME = "Example Desk"; SDKROOT = macosx; }; };
        		L2 = {isa = XCConfigurationList; buildConfigurations = ( C3, C4 ); };
        		C3 = {isa = XCBuildConfiguration; name = Debug; buildSettings = { CODE_SIGN_IDENTITY = "-"; GENERATE_INFOPLIST_FILE = YES; MACOSX_DEPLOYMENT_TARGET = 14.0; MARKETING_VERSION = 0.2.0; CURRENT_PROJECT_VERSION = 2; PRODUCT_BUNDLE_IDENTIFIER = com.example.desk; PRODUCT_NAME = "$(TARGET_NAME)"; SWIFT_ACTIVE_COMPILATION_CONDITIONS = "FOUNDER DEBUG"; SDKROOT = macosx; }; };
        		C4 = {isa = XCBuildConfiguration; name = Release; buildSettings = { CODE_SIGN_IDENTITY = "-"; GENERATE_INFOPLIST_FILE = YES; MACOSX_DEPLOYMENT_TARGET = 14.0; MARKETING_VERSION = 0.2.0; CURRENT_PROJECT_VERSION = 2; PRODUCT_BUNDLE_IDENTIFIER = com.example.desk; PRODUCT_NAME = "$(TARGET_NAME)"; SWIFT_ACTIVE_COMPILATION_CONDITIONS = FOUNDER; SDKROOT = macosx; }; };
        		B1 = {isa = XCConfigurationList; buildConfigurations = ( B2, B3 ); };
        		B2 = {isa = XCBuildConfiguration; name = Debug; buildSettings = { SDKROOT = macosx; }; };
        		B3 = {isa = XCBuildConfiguration; name = Release; buildSettings = { SDKROOT = macosx; }; };
        		R1 = {isa = XCLocalSwiftPackageReference; relativePath = ..; };
        		D1 = {isa = XCSwiftPackageProductDependency; package = R1; productName = DeskCore; };
        		D2 = {isa = XCSwiftPackageProductDependency; package = R1; productName = DeskFounderData; };
        		P1 = {isa = PBXProject; buildConfigurationList = B1; targets = ( T1, T2 ); packageReferences = ( R1 ); };
        	};
        	rootObject = P1;
        }
        """;

    private static string Scheme(string target, string id, string product) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <Scheme LastUpgradeVersion = "1600" version = "1.7">
           <BuildAction parallelizeBuildables = "YES" buildImplicitDependencies = "YES">
              <BuildActionEntries>
                 <BuildActionEntry buildForTesting = "YES" buildForRunning = "YES" buildForProfiling = "YES" buildForArchiving = "YES" buildForAnalyzing = "YES">
                    <BuildableReference BuildableIdentifier = "primary" BlueprintIdentifier = "{id}" BuildableName = "{product}.app" BlueprintName = "{target}" ReferencedContainer = "container:Desk.xcodeproj"/>
                 </BuildActionEntry>
              </BuildActionEntries>
           </BuildAction>
           <ArchiveAction buildConfiguration = "Release" revealArchiveInOrganizer = "YES"/>
        </Scheme>
        """;

    /// <summary>The repository: root package, App/ (macOS), Companion/ (iOS, from the HelloIOS fixture), integration/ (Node.js).</summary>
    private string Repo(bool withIos = true)
    {
        var root = _t.Combine(withIos ? "Desk repo" : "Desk mac only");
        void W(string rel, string text) { var p = Path.Combine(root, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W("Package.swift", "// swift-tools-version:5.9\nimport PackageDescription\nlet package = Package(name: \"DeskKit\", platforms: [.macOS(.v14), .iOS(.v17)], products: [.library(name: \"DeskCore\", targets: [\"DeskCore\"]), .library(name: \"DeskFounderData\", targets: [\"DeskFounderData\"])], targets: [.target(name: \"DeskCore\"), .target(name: \"DeskFounderData\")])\n");
        W("Sources/DeskCore/Core.swift", "public struct Core {}\n");
        W("Sources/DeskFounderData/Data.swift", "public struct FounderData {}\n");
        W("App/Desk.xcodeproj/project.pbxproj", MacPbx);
        W("App/Desk.xcodeproj/xcshareddata/xcschemes/Desk Release.xcscheme", Scheme("Desk Release", "T1", "Example Desk"));
        W("App/Desk.xcodeproj/xcshareddata/xcschemes/Desk.xcscheme", Scheme("Desk", "T2", "Desk"));
        W("App/Desk/DeskApp.swift", "import SwiftUI\n@main struct DeskApp: App { var body: some Scene { WindowGroup { Text(\"x\") } } }\n");
        W("integration/contract-check/package.json", "{\"name\":\"contract-check\",\"private\":true,\"devDependencies\":{\"pg\":\"8.13.1\"}}");
        if (withIos) MobileTestKit.CopyTree(Path.Combine(Fixtures.RepoRoot, "tests", "Fixtures", "HelloIOS"), Path.Combine(root, "Companion"));
        return root;
    }

    private Task<ProjectAnalysis> InspectAsync(string dir) => MacXcodeTests.Service().InspectAsync(dir, MacXcodeTests.MacReport(_t), CancellationToken.None);

    [Fact]
    public void A_local_package_path_climbing_out_of_the_project_folder_is_resolved_inside_the_source_only()
    {
        Assert.Equal("", MacXcodeProjectAnalyzer.ResolveInSource("App", ".."));
        Assert.Equal("", MacXcodeProjectAnalyzer.ResolveInSource("App", "../"));
        Assert.Equal("Packages/Core", MacXcodeProjectAnalyzer.ResolveInSource("Apps/Mac", "../../Packages/./Core"));
        Assert.Equal("App/Packages/Core", MacXcodeProjectAnalyzer.ResolveInSource("App", "Packages/Core"));
        Assert.Null(MacXcodeProjectAnalyzer.ResolveInSource("", ".."));            // above the imported folder
        Assert.Null(MacXcodeProjectAnalyzer.ResolveInSource("App", "../../x"));
        Assert.Null(MacXcodeProjectAnalyzer.ResolveInSource("App", "/Users/x/pkg"));
    }

    [Fact]
    public async Task The_iPhone_app_still_leads_and_the_macOS_app_is_attached_with_its_root_package()
    {
        var repo = Repo();
        var a = await InspectAsync(repo);

        // The iOS path is unchanged: the Xcode iOS project leads and goes to Mobile Build Studio.
        Assert.Equal("mobile", a.InspectorId);
        Assert.Equal(MobileFramework.NativeIos, a.Mobile!.Framework);
        Assert.Equal("Companion/HelloIOS.xcodeproj", a.Mobile.Ios!.ProjectPath);

        // The macOS app is attached, with its local package ".." found at the repository root.
        var mac = Assert.Single(a.MacXcode!.Projects);
        Assert.Equal("App/Desk.xcodeproj", mac.ProjectPath);
        Assert.Equal(["Desk Release", "Desk"], mac.AppTargets.Select(t => t.Name));
        var local = Assert.Single(mac.PackageReferences);
        Assert.Equal(("..", "Package.swift"), (local.Location, local.ManifestPath));

        // It is offered, not listed as "not part of this build"; neither is the root package (it is the app's dependency).
        Assert.Contains(a.Diagnostics, d => d.Message.StartsWith("macOS app project App/Desk.xcodeproj (app targets Desk Release, Desk; schemes ", StringComparison.Ordinal)
                                            && d.Message.Contains($"choose “{BuildRoutes.XcodeMacLabel}” under Build route", StringComparison.Ordinal));
        var also = Assert.Single(a.Diagnostics, d => d.Message.StartsWith("Also found files for:", StringComparison.Ordinal));
        Assert.DoesNotContain(MacXcodeProjectInspector.KindLabel, also.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Swift", also.Message, StringComparison.Ordinal);
        Assert.Equal(0, new SwiftProjectInspector(TimeProvider.System).Match(SourceIndex.Build(repo)));
    }

    [Fact]
    public async Task New_build_offers_the_iOS_route_first_and_the_macOS_route_with_the_macOS_providers_own_analysis()
    {
        var a = await InspectAsync(Repo());
        var routes = BuildRoutes.For(a);
        Assert.Equal([BuildRoutes.XcodeIpa, BuildRoutes.XcodeMac], routes.Select(r => r.Id));
        Assert.Equal(BuildRoutes.XcodeIpaLabel, routes[0].Label);
        Assert.Contains("App/Desk.xcodeproj (Desk Release, Desk)", routes[1].Description, StringComparison.Ordinal);

        // The iOS route (and the default, no route chosen) is the inspection as it was: Mobile Build Studio.
        Assert.Same(a, BuildRoutes.View(a, BuildRoutes.XcodeIpa, null));
        Assert.Same(a, BuildRoutes.View(a, null, null));

        // The macOS route is the macOS Xcode provider's analysis: no mobile project, so never Mobile Build Studio.
        var mac = BuildRoutes.View(a, BuildRoutes.XcodeMac, MacXcodeTests.MacReport(_t));
        Assert.Equal(MacXcodeProjectInspector.InspectorId, mac.InspectorId);
        Assert.Null(mac.Mobile);
        Assert.Equal(SupportLevel.Supported, mac.Support);
        Assert.Equal("App/Desk.xcodeproj", mac.PrimaryProjectPath);
        Assert.Equal(["Example Desk", "Desk"], mac.Projects.Select(p => p.Name));
        Assert.All(mac.Projects, p => Assert.Equal([TargetPlatform.MacOS], p.CompatiblePlatforms));
        Assert.Contains(PackagingFormat.MacAppBundle, mac.RecommendedFormats);
        Assert.Contains(mac.Diagnostics, d => d.Message.StartsWith("Local Swift package .. (in the source; no download)", StringComparison.Ordinal));
        Assert.Contains(mac.Diagnostics, d => d.Message.Contains($"choose “{BuildRoutes.XcodeIpaLabel}” under Build route", StringComparison.Ordinal));
        Assert.DoesNotContain(mac.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task The_macOS_route_plans_xcodebuild_for_the_chosen_scheme_of_the_unchanged_project()
    {
        var a = await InspectAsync(Repo());
        var xp = BuildRoutes.View(a, BuildRoutes.XcodeMac, null).MacXcode!.Projects.Single();
        var founder = xp.AppTargets.Single(t => t.Name == "Desk");
        Assert.Equal("Desk", MacXcodeProjectAnalyzer.SchemeFor(xp, founder)!.Name);
        Assert.Equal("Desk Release", MacXcodeProjectAnalyzer.SchemeFor(xp, xp.AppTargets.Single(t => t.Name == "Desk Release"))!.Name);
        // A chosen scheme selects the app target it builds (New Build and --scheme): never the other edition's target.
        Assert.Equal(("Desk Release", "Example Desk"), MacXcodeProjectAnalyzer.TargetBuiltBy(xp, "Desk Release") is { } r ? (r.Name, r.ProductName) : default);
        Assert.Same(founder, MacXcodeProjectAnalyzer.TargetBuiltBy(xp, "Desk"));
        Assert.Null(MacXcodeProjectAnalyzer.TargetBuiltBy(xp, "Nonexistent"));

        var options = new MacXcodeBuildOptions
        {
            ProjectPath = xp.ProjectPath, Scheme = "Desk", Configuration = "Release", Architecture = MacXcodeArchitecture.AppleSilicon,
            AppTarget = founder.Name, ProductName = founder.ProductName, BundleIdentifier = founder.BundleIdentifier,
        };
        var settings = new BuildSettings
        {
            ProjectRelativePath = xp.ProjectPath, Platform = TargetPlatform.MacOS, Architecture = TargetArchitecture.Arm64,
            OutputDirectory = "/out", PackagingFormats = [PackagingFormat.MacAppBundle], MacXcode = options,
            Identity = new AppIdentity { ApplicationName = "Desk", Version = "0.2.0", ApplicationId = "com.example.desk", Publisher = "", Description = "" },
        };
        var layout = new MacXcodeBuildPlanner.Layout("/b/xcode", "/b/xcode/source", "/b/xcode/source/App/Desk.xcodeproj", false, "/b/xcode/DerivedData", "/b/xcode/Desk.xcresult", "/b/xcode/SourcePackages");
        var steps = MacXcodeBuildPlanner.Plan(settings, layout, "/src", "/X/xcodebuild", null, new Dictionary<string, string>(), hostArch: "arm64");
        var build = steps.Single(s => s.Process.Arguments.Contains("build"));
        Assert.Contains("/b/xcode/source/App/Desk.xcodeproj", build.Process.Arguments);
        Assert.Contains("Desk", build.Process.Arguments);
        Assert.Contains("Release", build.Process.Arguments);
        Assert.Contains("ARCHS=arm64", build.Process.Arguments);
        Assert.All(steps, s => Assert.DoesNotContain(s.Process.Arguments, x => x.Contains("HelloIOS", StringComparison.Ordinal) || x.Contains("iphoneos", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Without_the_iPhone_app_the_macOS_app_leads_instead_of_its_own_root_package()
    {
        // Before the ".." fix the root Package.swift (shallower than App/) made the Swift package flow lead.
        var a = await InspectAsync(Repo(withIos: false));
        Assert.Equal(MacXcodeProjectInspector.InspectorId, a.InspectorId);
        Assert.Empty(BuildRoutes.For(a));
        Assert.Equal("Package.swift", a.MacXcode!.Projects.Single().PackageReferences.Single().ManifestPath);
    }
}
