using HCG.ExecutableMaker.Packaging.Jailbreak;

namespace HCG.ExecutableMaker.BuildEngine.MacDistribution;

/// <summary>
/// Finds the one macOS app in an extracted ZIP. Supported layouts:
/// <list type="bullet">
/// <item>the app at the top (<c>ditto -c -k --keepParent X.app</c>, Finder's Compress on the app);</item>
/// <item>the app inside one enclosing distribution folder, up to two levels deep (Finder's Compress on a folder such as
/// <c>HCG Mail-1.0.0-osx-arm64/HCG Mail.app</c>, possibly beside a README).</item>
/// </list>
/// The search never enters an app, so helper apps inside a bundle (Contents/Helpers/…app, Contents/Library/LoginItems/…)
/// are never candidates. Symbolic links are never followed or chosen; <c>__MACOSX</c> and hidden folders are skipped. An
/// archive with more than one app, or none, is refused with what it does hold (a portable build folder, a ZIP inside the
/// ZIP, an incomplete bundle). Nothing is guessed and nested ZIPs are not opened.
/// </summary>
public static class ZipAppLocator
{
    public const int MaxEnclosingDepth = 2;

    public sealed record Result(string? App, string? Location, string? Problem);

    public static Result Locate(string extractedRoot, string zipName)
    {
        var root = Path.GetFullPath(extractedRoot);
        if (!Directory.Exists(root)) return new(null, null, $"{zipName} could not be extracted.");
        var apps = new List<string>();
        var bundlesWithoutInfo = new List<string>();
        var looseExecutables = new List<string>();
        var innerZips = new List<string>();
        void Walk(string dir, int depth)
        {
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name == "__MACOSX" || name.StartsWith('.')) continue;
                if (IsLink(child)) continue;                                   // never followed, never chosen
                if (name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    // Never entered: helpers inside a bundle are part of it, not candidates.
                    (File.Exists(Path.Combine(child, "Contents", "Info.plist")) ? apps : bundlesWithoutInfo).Add(child);
                    continue;
                }
                if (depth < MaxEnclosingDepth) Walk(child, depth + 1);
            }
            if (depth <= MaxEnclosingDepth)
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
                        if (IsLink(f)) continue;
                        else if (f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) innerZips.Add(f);
                        else if (MachOLinkage.IsMachO(f)) looseExecutables.Add(f);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Walk(root, 0);
        string Rel(string p) => Path.GetRelativePath(root, p).Replace('\\', '/');
        if (apps.Count == 1)
        {
            var app = apps[0];
            if (!Path.GetFullPath(app).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return new(null, null, $"{zipName}: the app resolved outside the extraction folder; refused.");
            var where = Path.GetDirectoryName(Rel(app))?.Replace('\\', '/');
            return new(app, string.IsNullOrEmpty(where) ? "at the top of the archive" : $"inside the enclosing folder \"{where}\"", null);
        }
        if (apps.Count > 1)
            return new(null, null, $"{zipName} holds {apps.Count} apps ({string.Join(", ", apps.Select(Rel))}); HCG does not choose between them. Choose the app itself, or a ZIP with exactly one.");
        if (bundlesWithoutInfo.Count > 0)
            return new(null, null, $"{zipName} holds {string.Join(", ", bundlesWithoutInfo.Select(Rel))}, but without Contents/Info.plist, so it is not a complete app bundle.");
        if (innerZips.Count > 0)
            return new(null, null, $"{zipName} holds no .app: it holds {string.Join(", ", innerZips.Select(Rel))}, a ZIP inside this ZIP (as a downloaded " +
                                   "GitHub Actions artifact does). Extract this one and choose the inner ZIP, with the checksum list that names it. " +
                                   "Nested ZIPs are not opened automatically.");
        if (looseExecutables.Count > 0)
            return new(null, null, $"{zipName} holds no .app bundle: it holds a portable folder with the executable {Rel(looseExecutables[0])} " +
                                   "(the portable ZIP of a build, not the app). Choose the .app, or the .app.zip next to it.");
        var top = Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Where(n => n is not ("__MACOSX" or null) && !n.StartsWith('.')).Take(6).ToList();
        return new(null, null, $"{zipName} holds no .app (top level, or inside an enclosing folder up to {MaxEnclosingDepth} levels deep). " +
                               (top.Count == 0 ? "It is empty." : $"Its top level: {string.Join(", ", top)}."));
    }

    private static bool IsLink(string path)
    {
        try { return new FileInfo(path).LinkTarget is not null || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }
}
