using HCG.ExecutableMaker.Core;
using HCG.ExecutableMaker.Domain;

namespace HCG.ExecutableMaker.ProjectInspection;

public sealed class ProjectInspectionService(IEnumerable<IProjectInspector> inspectors, TimeProvider time) : IProjectInspectionService
{
    private readonly IReadOnlyList<IProjectInspector> _inspectors = inspectors.ToList();

    public async Task<ProjectAnalysis> InspectAsync(string sourceDirectory, ToolchainReport? toolchains, CancellationToken cancellationToken)
    {
        var index = await Task.Run(() => SourceIndex.Build(sourceDirectory, cancellationToken), cancellationToken).ConfigureAwait(false);
        var ranked = _inspectors
            .Select(i => (Inspector: i, Score: i.Match(index)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ToList();

        if (ranked.Count == 0)
        {
            return new ProjectAnalysis
            {
                InspectorId = "none",
                ProjectName = new DirectoryInfo(sourceDirectory).Name,
                Language = "Unknown",
                Framework = "Unknown",
                ApplicationType = "Unknown",
                Support = SupportLevel.Unrecognized,
                SupportSummary = "No supported project files were found. M0.1 builds .NET projects (.sln, .slnx, .csproj).",
                Diagnostics = index.Files.Count == 0
                    ? [new AnalysisDiagnostic(DiagnosticSeverity.Error, "The workspace is empty.")]
                    : [new AnalysisDiagnostic(DiagnosticSeverity.Warning, $"Scanned {index.Files.Count:N0} files; no recognizable project definition found.")],
                AnalyzedAt = time.GetUtcNow(),
            };
        }

        var analysis = await ranked[0].Inspector.InspectAsync(index, toolchains, cancellationToken).ConfigureAwait(false);
        var others = ranked.Skip(1).Select(r => r.Inspector).ToList();
        var extra = new List<AnalysisDiagnostic>();
        // Node.js projects are reported whichever ecosystem leads, so an Electron app inside another repository is visible.
        // Projects inside test-fixture folders (tests/Fixtures/…) are samples for the repository's own tests: they are listed
        // once below and never attached as this repository's mobile app, Electron app or Theos package.
        var own = index.WithoutTestFixtures();
        if (analysis.Node is null && own.Named("package.json").Any())
        {
            var node = Node.NodeProjectInspector.Analyze(own);
            if (node.Projects.Count > 0)
            {
                analysis = analysis with { Node = node };
                foreach (var p in node.Projects.Where(p => p.Kind == NodeProjectKind.ElectronDesktop))
                    extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Info,
                        $"Electron desktop app {p.DisplayName} found in {p.DisplayDirectory}. This build uses the {analysis.Framework} project; import {p.DisplayDirectory} on its own to build the Electron app.", p.ManifestPath));
            }
        }
        // A .NET iOS head in a repository led by its desktop app (HCG Mail): attached, so Mobile Build Studio can build it.
        if (analysis.Mobile is null && Mobile.MobileProjectInspector.AnalyzeDotNetIos(index) is { } ios)
        {
            analysis = analysis with { Mobile = ios };
            extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Info,
                $"iPhone/iPad app {ios.DotNetIos!.ProjectPath} ({ios.DotNetIos.TargetFramework}) found. Build it in Mobile Build Studio; New Build publishes the desktop app.", ios.DotNetIos.ProjectPath));
        }
        // A Theos jailbreak project in a folder led by another project (HCG Nexus: HCGNexus.xcodeproj next to the tweak's
        // Makefile and control): attached, so New Build offers both routes and builds either with its own planner.
        if (analysis.Native is null && BuildRoutes.TheosProjects(Native.NativeProjectInspector.Analyze(own)) is { Count: > 0 } theos)
        {
            analysis = analysis with { Native = new NativeAnalysis { Projects = theos } };
            var lead = BuildRoutes.Lead(analysis);
            foreach (var p in theos)
                extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Info,
                    $"Theos project {p.Name} in {p.DisplayDirectory} ({p.Theos!.Summary}). In New Build, choose “{BuildRoutes.TheosDebLabel}” under Build route to build its .deb; “{lead.Label}” builds the {analysis.Framework} project.", p.ManifestPath));
            // The note below lists what is not built: the C/C++ inspector only when it found more than Theos projects.
            if (Native.NativeProjectInspector.Analyze(own).Projects.All(p => p.Kind == NativeProjectKind.Theos))
                others.RemoveAll(i => i.Id == "native");
        }
        // A macOS Xcode app in a folder led by another project (HCG LifeOS: the iPhone Companion's Xcode project leads,
        // App/LifeOS.xcodeproj is the Mac app): attached, so New Build offers it as its own route and builds it with the
        // macOS Xcode provider, never through Mobile Build Studio. The leading route is unchanged.
        if (analysis.MacXcode is null && analysis.InspectorId is not (MacXcode.MacXcodeProjectInspector.InspectorId or "native")
            && MacXcode.MacXcodeProjectInspector.AppProjectInfos(own) is { Count: > 0 } macApps)
        {
            analysis = analysis with { MacXcode = new MacXcodeAnalysis { Projects = macApps } };
            var lead = BuildRoutes.Lead(analysis);
            foreach (var p in macApps)
                extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Info,
                    $"macOS app project {p.WorkspacePath ?? p.ProjectPath} (app target{(p.AppTargets.Count > 1 ? "s" : "")} {string.Join(", ", p.AppTargets.Select(t => t.Name))}" +
                    $"{(p.Schemes.Count > 0 ? $"; scheme{(p.Schemes.Count > 1 ? "s" : "")} {string.Join(", ", p.Schemes.Select(s => s.Name))}" : "")}). " +
                    $"In New Build, choose “{BuildRoutes.XcodeMacLabel}” under Build route to build it into a .app with Xcode; “{lead.Label}” builds {analysis.ProjectName} ({analysis.ApplicationType}) as before.",
                    p.ProjectPath));
            // Built through its own route now, so not listed below as "not part of this build".
            others.RemoveAll(i => i.Id == MacXcode.MacXcodeProjectInspector.InspectorId);
        }
        if (analysis.Mobile is null && Mobile.MobileProjectInspector.FixtureAppProjects(index) is { Count: > 0 } fixtureApps)
            extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Info,
                $"{fixtureApps.Count} mobile project(s) inside test-fixture folders ({string.Join(", ", fixtureApps.Take(3))}{(fixtureApps.Count > 3 ? ", …" : "")}) are samples for this repository's tests, not its app. They are not offered in Mobile Build Studio; import a fixture folder on its own to build it."));
        var otherNames = others.Select(i => i.DisplayName).Distinct().ToList();
        if (otherNames.Count > 0)
            extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Info, $"Also found files for: {string.Join(", ", otherNames)}. These are not part of this build."));
        if (index.Truncated)
            extra.Add(new AnalysisDiagnostic(DiagnosticSeverity.Warning, $"Only the first {SourceIndex.MaxFiles:N0} files were scanned."));
        return extra.Count == 0 ? analysis : analysis with { Diagnostics = [.. analysis.Diagnostics, .. extra] };
    }
}
