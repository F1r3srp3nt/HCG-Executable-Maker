using HCG.ExecutableMaker.Domain;
using HCG.ExecutableMaker.ProjectInspection.MacXcode;
using HCG.ExecutableMaker.ProjectInspection.Native;

namespace HCG.ExecutableMaker.ProjectInspection;

/// <summary>One way to build what an imported folder contains, offered when it holds more than one kind of project.</summary>
public sealed record BuildRoute(string Id, string Label, string Description)
{
    public override string ToString() => Label;
}

/// <summary>
/// Build routes of one imported folder. A folder can hold both an app project (e.g. an Xcode iOS app) and a Theos
/// jailbreak project (HCG Nexus: HCGNexus.xcodeproj next to the tweak's Makefile, control, Prefs/ and PreviewHarness/).
/// The inspection keeps the leading analysis and attaches the Theos projects (<see cref="ProjectAnalysis.Native"/>);
/// New Build then offers one route per kind and shows the chosen route's own analysis (<see cref="View"/>). The routes
/// never mix: the Theos route only produces a .deb (never an IPA), the Xcode route only an IPA/archive (never a .deb).
/// A folder can also hold a macOS Xcode app next to the project that leads (HCG LifeOS: App/LifeOS.xcodeproj for the Mac,
/// Companion/HCGLifeOSCompanion.xcodeproj for the iPhone, a root Package.swift both use). The macOS projects are attached
/// (<see cref="ProjectAnalysis.MacXcode"/>) and offered as their own route, built by the Xcode macOS provider into a .app
/// in New Build; that route never goes to Mobile Build Studio, and the iOS route is unchanged.
/// </summary>
public static class BuildRoutes
{
    /// <summary>The leading analysis of a project that is not an Xcode iOS app (e.g. a .NET or Node.js project).</summary>
    public const string Primary = "primary";
    /// <summary>The Xcode iOS app: archived and exported as an IPA in Mobile Build Studio.</summary>
    public const string XcodeIpa = "xcode-ipa";
    /// <summary>The Theos projects: built with make package into a .deb for jailbroken devices.</summary>
    public const string TheosDeb = "theos-deb";
    /// <summary>A macOS Xcode app attached to a folder led by another project: built with xcodebuild into a .app in New Build.</summary>
    public const string XcodeMac = "xcode-macos";

    public const string XcodeIpaLabel = "iOS app (IPA, Xcode)";
    public const string TheosDebLabel = "Jailbreak package (.deb, Theos)";
    public const string XcodeMacLabel = "macOS app (.app, Xcode)";

    /// <summary>
    /// macOS Xcode app projects attached to an analysis led by another provider (empty when the macOS provider leads:
    /// then they are the leading route itself).
    /// </summary>
    public static IReadOnlyList<MacXcodeProjectInfo> AttachedMacApps(ProjectAnalysis analysis) =>
        analysis.InspectorId == MacXcodeProjectInspector.InspectorId
            ? []
            : analysis.MacXcode?.Projects.Where(p => p.AppTargets.Count > 0).ToList() ?? [];

    /// <summary>"App/LifeOS.xcodeproj (LifeOS, LifeOS Release)": each macOS project with its app targets.</summary>
    public static string DescribeMacApps(IReadOnlyList<MacXcodeProjectInfo> projects) =>
        string.Join("; ", projects.Select(p => $"{p.WorkspacePath ?? p.ProjectPath} ({string.Join(", ", p.AppTargets.Select(t => t.Name))})"));

    /// <summary>Theos projects with at least one product (tweak, preference bundle, app, tool, library…).</summary>
    public static IReadOnlyList<NativeProjectInfo> TheosProjects(NativeAnalysis? native) =>
        native?.Projects.Where(p => p is { Kind: NativeProjectKind.Theos, Theos.Instances.Count: > 0 }).ToList() ?? [];

    /// <summary>
    /// The routes to choose between: none when the folder has a single kind of project (including a folder led by the
    /// Theos project itself), otherwise the leading route first, then the macOS app route, then the Theos route.
    /// </summary>
    public static IReadOnlyList<BuildRoute> For(ProjectAnalysis analysis)
    {
        if (analysis.InspectorId is "native" or "none") return [];
        var routes = new List<BuildRoute>();
        var mac = AttachedMacApps(analysis);
        if (mac.Count > 0)
            routes.Add(new BuildRoute(XcodeMac, XcodeMacLabel,
                $"Builds the macOS Xcode app project{(mac.Count > 1 ? "s" : "")} {DescribeMacApps(mac)} with xcodebuild into a .app, on this Mac, in New Build. " +
                "Uses the project as committed (its schemes, configurations and local Swift packages); never converts it and never opens Mobile Build Studio."));
        var theos = TheosProjects(analysis.Native);
        if (theos.Count > 0)
        {
            var packages = string.Join(", ", theos.Select(p => p.Theos!.PackageName ?? p.Name));
            routes.Add(new BuildRoute(TheosDeb, TheosDebLabel,
                $"Builds the Theos project{(theos.Count > 1 ? "s" : "")} ({packages}) with make package into a Debian package (.deb) for jailbroken devices. Never produces or exports an IPA."));
        }
        return routes.Count == 0 ? [] : [Lead(analysis), .. routes];
    }

    /// <summary>The leading route of an analysis (whether or not a second route exists).</summary>
    public static BuildRoute Lead(ProjectAnalysis analysis) =>
        IsXcodeIosApp(analysis)
            ? new BuildRoute(XcodeIpa, XcodeIpaLabel,
                $"Archives {analysis.Mobile!.Ios!.ProjectPath ?? "the Xcode project"} with Xcode and exports an IPA in Mobile Build Studio. Never packages a .deb.")
            : new BuildRoute(Primary, $"{analysis.ApplicationType} ({analysis.Framework})", $"Builds the {analysis.Framework} project. Never packages a .deb.");

    private static bool IsXcodeIosApp(ProjectAnalysis a) => a.Mobile is { Framework: MobileFramework.NativeIos, Ios: not null };

    /// <summary>
    /// The analysis New Build shows for a route. The leading route is the inspection result itself (its inspector is not
    /// "native", so the attached Theos projects are not offered there); the Theos route is the C/C++ (Theos) analysis of
    /// the Theos projects only, exactly as when the Theos project leads. Any other route id returns the leading view.
    /// </summary>
    public static ProjectAnalysis View(ProjectAnalysis analysis, string? routeId, ToolchainReport? toolchains)
    {
        var routes = For(analysis);
        if (routes.Count == 0) return analysis;
        if (routeId == XcodeMac && AttachedMacApps(analysis) is { Count: > 0 } mac)
        {
            // The same analysis as when the macOS project leads: New Build's Xcode panel, targets, schemes and formats.
            var view = MacXcodeProjectInspector.Build(mac, toolchains, analysis.AnalyzedAt);
            return view with
            {
                Diagnostics =
                [
                    .. view.Diagnostics,
                    new AnalysisDiagnostic(DiagnosticSeverity.Info, $"This folder also contains another project: choose “{routes[0].Label}” under Build route to build it instead. This route builds only the macOS app, with the macOS Xcode provider (never Mobile Build Studio)."),
                ],
            };
        }
        if (routeId != TheosDeb || TheosProjects(analysis.Native).Count == 0) return analysis;
        var theos = NativeProjectInspector.Build(new NativeAnalysis { Projects = TheosProjects(analysis.Native) }, toolchains, analysis.AnalyzedAt);
        var lead = routes[0];
        return theos with
        {
            DetectedIcons = analysis.DetectedIcons,
            Diagnostics =
            [
                .. theos.Diagnostics,
                new AnalysisDiagnostic(DiagnosticSeverity.Info, $"This folder also contains another project: choose “{lead.Label}” under Build route to build it instead. This route builds only the .deb."),
            ],
        };
    }
}
