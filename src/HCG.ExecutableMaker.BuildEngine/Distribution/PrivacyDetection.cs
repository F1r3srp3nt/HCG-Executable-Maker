using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using HCG.ExecutableMaker.Packaging.Jailbreak;
using HCG.ExecutableMaker.Packaging.Mobile;

namespace HCG.ExecutableMaker.BuildEngine.Distribution;

/// <summary>
/// The facts Executable Maker could determine in one release file for the privacy manifest: permissions and entitlements,
/// network hosts, dependency names. A list that is null was not detected (it never means "none"). An empty permissions
/// list means the file's permission declarations were read and name none. <see cref="Notes"/> say what was read and what
/// could not be; they never describe the product's privacy.
/// </summary>
public sealed record PrivacyFacts(IReadOnlyList<string>? Permissions, IReadOnlyList<string>? NetworkHosts, IReadOnlyList<string>? Dependencies, IReadOnlyList<string> Notes)
{
    public static PrivacyFacts Nothing(string note) => new(null, null, null, [note]);
}

/// <summary>
/// Small, honest detectors over the files Ship to Store already inspects. Each reads only declarations in the file and
/// never runs it:
/// <list type="bullet">
/// <item>Apple app bundles (IPA, macOS app ZIP): Info.plist usage-description keys and the code-signature entitlements of
/// the main executable (permissions); App Transport Security exception domains (network hosts); frameworks and libraries
/// embedded in the bundle, and a .NET <c>.deps.json</c> (dependencies).</item>
/// <item>MSIX: AppxManifest.xml capabilities (permissions) and package dependencies.</item>
/// <item>Windows ZIP: NuGet packages from a .NET <c>.deps.json</c> (dependencies).</item>
/// <item>Debian packages: Depends and Pre-Depends of the control file (dependencies).</item>
/// </list>
/// Nothing is read from .exe, .msi, .dmg, .pkg, .rpm or .AppImage files: those lists stay absent.
/// </summary>
public static partial class PrivacyDetection
{
    /// <summary>Entitlements that state the signer's identity or a debug setting, not something the app may use.</summary>
    private static readonly HashSet<string> IdentityEntitlements = new(StringComparer.Ordinal)
    {
        "application-identifier", "com.apple.application-identifier", "com.apple.developer.team-identifier", "get-task-allow",
        "com.apple.security.get-task-allow", "beta-reports-active",
    };

    private const long MaxExecutableBytes = 1L << 30;
    private const long MaxManifestBytes = 16L << 20;

    public static PrivacyFacts Detect(string path, string? platform, string? format)
    {
        var name = Path.GetFileName(path);
        try
        {
            return format switch
            {
                "ipa" => Zip(path, z => AppleBundle(z, IpaAppDir(z), ios: true)),
                "zip" when platform == "macos" => Zip(path, z => AppleBundle(z, MacAppDir(z), ios: false)),
                "zip" when platform == "windows" => Zip(path, WindowsZip),
                "msix" => Zip(path, Msix),
                "deb" => Deb(path),
                null => PrivacyFacts.Nothing("not examined (not a file HCG Store accepts)"),
                _ => PrivacyFacts.Nothing($"no permissions, network hosts or dependencies are read from .{format} files"),
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or XmlException or FormatException or InvalidCastException or UnauthorizedAccessException)
        {
            return PrivacyFacts.Nothing($"{name} could not be read for privacy facts ({ex.Message}); nothing detected");
        }
    }

    private static PrivacyFacts Zip(string path, Func<ZipArchive, PrivacyFacts> read)
    {
        using var z = ZipFile.OpenRead(path);
        return read(z);
    }

    private static string? IpaAppDir(ZipArchive z) =>
        z.Entries.Select(e => AppInPayload().Match(e.FullName)).FirstOrDefault(m => m.Success)?.Groups[1].Value;

    private static string? MacAppDir(ZipArchive z) =>
        z.Entries.Select(e => MacApp().Match(e.FullName)).FirstOrDefault(m => m.Success)?.Groups[1].Value;

    // ───────────── Apple app bundles ─────────────

    /// <param name="appDir">"Payload/X.app/" (iOS) or "X.app/" (macOS), with the trailing slash.</param>
    private static PrivacyFacts AppleBundle(ZipArchive z, string? appDir, bool ios)
    {
        if (appDir is null) return PrivacyFacts.Nothing("no app bundle found; nothing detected");
        var contents = ios ? appDir : appDir + "Contents/";
        var notes = new List<string>();
        if (z.GetEntry(contents + "Info.plist") is not { } plistEntry || plistEntry.Length > MaxManifestBytes)
            return PrivacyFacts.Nothing("the app's Info.plist is missing; nothing detected");
        var info = PlistReader.ParseDictionary(Bytes(plistEntry));

        var permissions = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in info.Keys.Where(k => k.StartsWith("NS", StringComparison.Ordinal) && k.EndsWith("UsageDescription", StringComparison.Ordinal)))
            permissions.Add(key);

        var executable = info.GetValueOrDefault("CFBundleExecutable") as string;
        var exeEntry = executable is null || executable.Contains('/') ? null : z.GetEntry(contents + (ios ? "" : "MacOS/") + executable);
        var entitlements = exeEntry is null ? null : EntitlementKeys(exeEntry, out var why) is { } keys ? keys : Note(notes, why);
        if (exeEntry is null) notes.Add("permissions: the main executable named by CFBundleExecutable was not found, so code-signature entitlements were not read");
        if (entitlements is not null) foreach (var k in entitlements) permissions.Add(k);
        notes.Add("permissions: Info.plist usage-description keys" + (entitlements is null ? "" : " and the main executable's code-signature entitlements") +
                  " (identity entitlements such as application-identifier are not listed)");

        List<string>? hosts = null;
        if (info.GetValueOrDefault("NSAppTransportSecurity") is Dictionary<string, object> ats
            && ats.GetValueOrDefault("NSExceptionDomains") is Dictionary<string, object> domains && domains.Count > 0)
        {
            hosts = domains.Keys.Select(h => h.Trim().TrimEnd('.').ToLowerInvariant()).Where(IsHost).Distinct().Order(StringComparer.Ordinal).ToList();
            notes.Add("networkHosts: only the App Transport Security exception domains in Info.plist; other hosts the app contacts are not detected");
        }
        else notes.Add("networkHosts: not detected (hosts are read only from App Transport Security exception domains, and there are none)");

        var deps = new SortedSet<string>(StringComparer.Ordinal);
        var frameworks = contents + "Frameworks/";
        foreach (var e in z.Entries.Where(e => e.FullName.StartsWith(frameworks, StringComparison.Ordinal)))
        {
            var top = e.FullName[frameworks.Length..].Split('/')[0];
            var dep = top.EndsWith(".framework", StringComparison.Ordinal) ? top[..^".framework".Length]
                    : top.EndsWith(".dylib", StringComparison.Ordinal) && e.FullName.Length == frameworks.Length + top.Length ? top[..^".dylib".Length] : null;
            // The Swift runtime that older deployment targets embed is part of the toolchain, not a chosen dependency.
            if (dep is { Length: > 0 } && !dep.StartsWith("libswift", StringComparison.Ordinal)) deps.Add(dep);
        }
        foreach (var d in DepsJsonPackages(z, contents)) deps.Add(d);
        notes.Add(deps.Count > 0
            ? "dependencies: frameworks and libraries embedded in the bundle and NuGet packages in a .deps.json; statically linked libraries are not visible"
            : "dependencies: not detected (none embedded in the bundle; statically linked libraries are not visible)");
        return new(permissions.ToList(), hosts, deps.Count > 0 ? deps.ToList() : null, notes);
    }

    private static IReadOnlyList<string>? Note(List<string> notes, string? note)
    {
        if (note is not null) notes.Add(note);
        return null;
    }

    /// <summary>
    /// The entitlement keys embedded in the main executable's code signature (every Mach-O slice), except identity keys and
    /// entitlements set to false. An unsigned executable has none (an empty list). Null with the reason when they could not
    /// be read.
    /// </summary>
    private static IReadOnlyList<string>? EntitlementKeys(ZipArchiveEntry exe, out string? why)
    {
        why = null;
        if (exe.Length > MaxExecutableBytes) { why = "permissions: the main executable is too large to read its entitlements here; they were not read"; return null; }
        using (var head = exe.Open())
        {
            Span<byte> magic = stackalloc byte[4];
            if (head.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4 || !IsMachOMagic(magic))
            {
                why = "permissions: the main executable is not a Mach-O file, so its entitlements were not read";
                return null;
            }
        }
        var temp = Path.Combine(Path.GetTempPath(), "hcg-privacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            exe.ExtractToFile(temp);
            var slices = MachOLinkage.Read(temp);
            if (slices.Count == 0) { why = "permissions: the main executable could not be parsed, so its entitlements were not read"; return null; }
            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var slice in slices)
            {
                if (slice.EntitlementsXml is not { Length: > 0 } xml) continue;
                Dictionary<string, object> ents;
                try { ents = PlistReader.ParseDictionary(System.Text.Encoding.UTF8.GetBytes(xml)); }
                catch (Exception ex) when (ex is InvalidDataException or XmlException or FormatException)
                {
                    why = "permissions: the embedded entitlements are not a valid property list, so they were not read";
                    return null;
                }
                foreach (var (k, v) in ents)
                    if (!IdentityEntitlements.Contains(k) && v is not false) keys.Add(k);
            }
            return keys.ToList();
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    private static bool IsMachOMagic(ReadOnlySpan<byte> m)
    {
        var be = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(m);
        var le = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(m);
        return be is 0xCAFEBABE or 0xCAFEBABF || le is 0xFEEDFACF or 0xFEEDFACE;
    }

    // ───────────── Windows ─────────────

    private static PrivacyFacts WindowsZip(ZipArchive z)
    {
        var deps = DepsJsonPackages(z, "");
        return new(null, null, deps.Count > 0 ? deps : null,
        [
            "permissions: not detected (a Windows ZIP declares no permissions Executable Maker can read)",
            "networkHosts: not detected",
            deps.Count > 0 ? "dependencies: NuGet packages listed in the app's .deps.json; native libraries are not listed" : "dependencies: not detected (no .deps.json with packages)",
        ]);
    }

    private static PrivacyFacts Msix(ZipArchive z)
    {
        if (z.GetEntry("AppxManifest.xml") is not { } m || m.Length > MaxManifestBytes) return PrivacyFacts.Nothing("AppxManifest.xml is missing; nothing detected");
        XDocument doc;
        using (var s = m.Open())
        using (var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            doc = XDocument.Load(r);
        var caps = doc.Descendants().Where(e => e.Name.LocalName == "Capabilities").Elements()
            .Where(e => e.Name.LocalName is "Capability" or "DeviceCapability" && e.Attribute("Name")?.Value is { Length: > 0 })
            .Select(e => e.Attribute("Name")!.Value).Distinct().Order(StringComparer.Ordinal).ToList();
        var deps = doc.Descendants().Where(e => e.Name.LocalName == "Dependencies").Elements()
            .Where(e => e.Name.LocalName == "PackageDependency" && e.Attribute("Name")?.Value is { Length: > 0 })
            .Select(e => e.Attribute("Name")!.Value).Distinct().Order(StringComparer.Ordinal).ToList();
        return new(caps, null, deps.Count > 0 ? deps : null,
        [
            "permissions: capabilities declared in AppxManifest.xml",
            "networkHosts: not detected",
            deps.Count > 0 ? "dependencies: package dependencies declared in AppxManifest.xml; libraries inside the package are not listed" : "dependencies: not detected (no package dependencies declared)",
        ]);
    }

    /// <summary>NuGet package names from the shallowest <c>*.deps.json</c> under <paramref name="under"/> (.NET apps).</summary>
    private static List<string> DepsJsonPackages(ZipArchive z, string under)
    {
        var entry = z.Entries.Where(e => e.FullName.StartsWith(under, StringComparison.Ordinal) && e.FullName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) && e.Length <= MaxManifestBytes)
            .OrderBy(e => e.FullName.Count(c => c == '/')).ThenBy(e => e.FullName, StringComparer.Ordinal).FirstOrDefault();
        if (entry is null) return [];
        using var s = entry.Open();
        using var doc = JsonDocument.Parse(s);
        if (!doc.RootElement.TryGetProperty("libraries", out var libs) || libs.ValueKind != JsonValueKind.Object) return [];
        return libs.EnumerateObject()
            .Where(l => l.Value.ValueKind == JsonValueKind.Object && l.Value.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "package")
            .Select(l => l.Name.Split('/')[0]).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    // ───────────── Debian packages ─────────────

    private static PrivacyFacts Deb(string path)
    {
        var control = StoreArtifacts.ReadDebControl(path);
        if (control is null) return PrivacyFacts.Nothing("the control file is not gzip-compressed, so its dependencies were not read; nothing detected");
        var deps = DebianDependencies(string.Join(", ", new[] { "Pre-Depends", "Depends" }.Select(k => control.GetValueOrDefault(k)).Where(v => v is { Length: > 0 })));
        return new(null, null, deps.Count > 0 ? deps : null,
        [
            "permissions: not detected",
            "networkHosts: not detected",
            deps.Count > 0 ? "dependencies: Pre-Depends and Depends of the package's control file" : "dependencies: not detected (the control file names none)",
        ]);
    }

    /// <summary>Package names from a Debian relationship field: "a (>= 1), b | c, d:any" → a, b, c, d.</summary>
    public static List<string> DebianDependencies(string field) =>
        field.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(group => group.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(alt => DebPackageName().Match(alt)).Where(m => m.Success).Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private static bool IsHost(string h) => h.Length is > 0 and <= 253 && HostName().IsMatch(h);

    private static byte[] Bytes(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    [GeneratedRegex(@"^(Payload/[^/]+\.app/)")] private static partial Regex AppInPayload();
    [GeneratedRegex(@"^([^/]+\.app/)Contents/")] private static partial Regex MacApp();
    [GeneratedRegex(@"^([a-z0-9][a-z0-9+.\-]+)(:[a-z0-9]+)?(\s|\(|\[|$)")] private static partial Regex DebPackageName();
    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$")] private static partial Regex HostName();
}
