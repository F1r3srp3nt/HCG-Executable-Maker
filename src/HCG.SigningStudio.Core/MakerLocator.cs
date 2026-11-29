using System.Diagnostics;
using System.Text.Json;
using HCG.Signing.Contract;

namespace HCG.SigningStudio.Core;

public enum MakerState { Compatible, NotFound, NotExecutable, Untrusted, NoSigningInterface, IncompatibleProtocol, TooOld, PlatformUnavailable }

/// <summary>One Executable Maker found on this computer, what it reports and whether Signing Studio can use it.</summary>
public sealed record MakerInstallation(string Path, string Source, MakerState State, string Explanation, Capabilities? Capabilities)
{
    public bool IsCompatible => State == MakerState.Compatible;
    public string Label => Capabilities is { } c ? $"HCG Executable Maker {c.MakerVersion}{(c.SourceCommit is { } s ? $" ({s[..Math.Min(12, s.Length)]})" : "")} — {Path}" : Path;
}

/// <summary>
/// Finds HCG Executable Maker and asks it what it offers (<c>--signing-api capabilities</c>). Signing Studio never signs
/// on its own: every operation is Maker's. A candidate is used only when it answers with hcg-signing/1, a version this
/// Studio supports, and (on a Mac) macOS signing.
/// </summary>
public static class MakerLocator
{
    public static readonly Version MinimumMaker = new(0, 4, 0);
    public const int RequiredMinor = 0;
    public const string ExecutableName = "HCGExecutableMaker";
    public const string EnvironmentVariable = "HCG_EXECUTABLE_MAKER";

    /// <summary>Where Maker is installed or built, most specific first. Each comes with how it was found.</summary>
    public static IReadOnlyList<(string Path, string Source)> Candidates(string? chosen, Func<string, string?> env, string home, bool mac, bool windows)
    {
        var list = new List<(string, string)>();
        void Add(string? p, string source) { if (!string.IsNullOrWhiteSpace(p) && list.All(x => x.Item1 != p)) list.Add((p, source)); }
        Add(chosen, "chosen in Signing Studio");
        Add(env(EnvironmentVariable), $"environment variable {EnvironmentVariable}");
        var exe = windows ? ExecutableName + ".exe" : ExecutableName;
        if (mac)
        {
            foreach (var root in new[] { "/Applications", System.IO.Path.Combine(home, "Applications") })
                Add(System.IO.Path.Combine(root, "HCG Executable Maker.app", "Contents", "MacOS", exe), root);
            // Builds made by tools/build-local-mac.sh: newest first.
            var builds = System.IO.Path.Combine(home, "HCG-Executable-Maker-builds");
            if (Directory.Exists(builds))
                foreach (var app in SafeEnumerate(builds, "*.app").OrderByDescending(Directory.GetLastWriteTimeUtc).Take(5))
                    Add(System.IO.Path.Combine(app, "Contents", "MacOS", exe), "local build (tools/build-local-mac.sh)");
        }
        else if (windows)
        {
            foreach (var root in new[] { env("LOCALAPPDATA") is { } la ? System.IO.Path.Combine(la, "Programs") : null, env("ProgramFiles") })
                if (root is not null) Add(System.IO.Path.Combine(root, "HCG Executable Maker", exe), root);
        }
        else
        {
            Add(System.IO.Path.Combine(home, ".local", "share", "hcg-executable-maker", exe), "~/.local/share");
            Add(System.IO.Path.Combine("/opt", "hcg-executable-maker", exe), "/opt");
        }
        return list;
    }

    private static IEnumerable<string> SafeEnumerate(string root, string pattern)
    {
        try { return Directory.EnumerateDirectories(root, pattern, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true }).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Checks the file and asks Maker for its capabilities (direct start, argument list, bounded).</summary>
    public static async Task<MakerInstallation> ProbeAsync(string path, string source, bool mac, CancellationToken ct = default)
    {
        if (!System.IO.Path.IsPathFullyQualified(path)) return new(path, source, MakerState.NotFound, "Not an absolute path.", null);
        if (!File.Exists(path)) return new(path, source, MakerState.NotFound, "No Executable Maker here.", null);
        if (TrustProblem(path) is { } trust) return new(path, source, MakerState.Untrusted, trust, null);
        string stdout;
        try
        {
            var psi = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(SigningProtocol.CommandFlag);
            psi.ArgumentList.Add("capabilities");
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start");
            var read = p.StandardOutput.ReadToEndAsync(ct);
            _ = p.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                return new(path, source, MakerState.NoSigningInterface, "It did not answer within 30 s.", null);
            }
            stdout = await read.ConfigureAwait(false);
            if (p.ExitCode != 0) return new(path, source, MakerState.NoSigningInterface, $"It does not offer the signing interface (exit {p.ExitCode}). {Upgrade}", null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(path, source, MakerState.NotExecutable, "It could not be started: " + ex.Message, null);
        }
        return Judge(path, source, stdout, mac);
    }

    public const string Upgrade = "Signing Studio needs HCG Executable Maker 0.4.0 or later built with the signing interface (hcg-signing/1). Choose another installation, or build Maker from main (tools/build-local-mac.sh).";

    /// <summary>Whether a capabilities answer is one this Studio can use (pure; tested).</summary>
    public static MakerInstallation Judge(string path, string source, string capabilitiesJson, bool mac)
    {
        Capabilities? c;
        try { c = JsonSerializer.Deserialize<Capabilities>(capabilitiesJson.Trim(), SigningProtocol.Lenient); }
        catch (JsonException) { c = null; }
        if (c is null) return new(path, source, MakerState.NoSigningInterface, "Its answer is not a signing-interface capabilities object. " + Upgrade, null);
        var expected = $"{SigningProtocol.Name}/{SigningProtocol.Major}";
        if (c.Protocol != expected)
            return new(path, source, MakerState.IncompatibleProtocol, $"It speaks {c.Protocol}; this Signing Studio speaks {expected}. Use a Maker and a Signing Studio from the same release line.", c);
        if (c.ProtocolMinor < RequiredMinor)
            return new(path, source, MakerState.IncompatibleProtocol, $"It speaks {c.Protocol}.{c.ProtocolMinor}; this Signing Studio needs .{RequiredMinor} or later. " + Upgrade, c);
        if (!Version.TryParse(c.MakerVersion.Split('-', '+')[0], out var v) || v < MinimumMaker)
            return new(path, source, MakerState.TooOld, $"Executable Maker {c.MakerVersion} is older than {MinimumMaker}. " + Upgrade, c);
        var macos = c.Platforms.FirstOrDefault(x => x.Platform == "macos");
        if (mac && macos?.Support != PlatformSupport.Supported)
            return new(path, source, MakerState.PlatformUnavailable, "It does not offer macOS signing on this Mac: " + (macos?.Detail ?? "not listed."), c);
        return new(path, source, MakerState.Compatible,
            mac ? $"Compatible: {c.Protocol}.{c.ProtocolMinor}, macOS signing available." : $"Compatible for inspection: {c.Protocol}.{c.ProtocolMinor}. Signing macOS apps needs a Mac.", c);
    }

    /// <summary>A Maker anyone can replace is not started (writable by others, or not a regular file).</summary>
    public static string? TrustProblem(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is { } target && !File.Exists(info.ResolveLinkTarget(true)?.FullName)) return $"It is a link to {target}, which does not exist.";
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(info.ResolveLinkTarget(true)?.FullName ?? path);
                if ((mode & UnixFileMode.OtherWrite) != 0 || (mode & UnixFileMode.GroupWrite) != 0)
                    return "Other users can change this file (group/world-writable), so Signing Studio does not start it. Fix its permissions (chmod go-w).";
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) return "The file is not executable.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "It could not be read: " + ex.Message; }
        return null;
    }

    /// <summary>Every candidate, probed. The first compatible one is the default.</summary>
    public static async Task<IReadOnlyList<MakerInstallation>> FindAllAsync(string? chosen, CancellationToken ct = default)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var found = new List<MakerInstallation>();
        foreach (var (path, source) in Candidates(chosen, Environment.GetEnvironmentVariable, home, OperatingSystem.IsMacOS(), OperatingSystem.IsWindows()))
        {
            var m = await ProbeAsync(path, source, OperatingSystem.IsMacOS(), ct).ConfigureAwait(false);
            if (m.State != MakerState.NotFound || source.StartsWith("chosen", StringComparison.Ordinal) || source.StartsWith("environment", StringComparison.Ordinal)) found.Add(m);
        }
        return found;
    }

    public static string MissingExplanation =>
        "No HCG Executable Maker was found. Signing Studio signs with Executable Maker's engine and needs it installed: in /Applications or ~/Applications " +
        "(HCG Executable Maker.app), a local build from tools/build-local-mac.sh, or the path in HCG_EXECUTABLE_MAKER. Choose its executable " +
        "(…/HCG Executable Maker.app/Contents/MacOS/HCGExecutableMaker) with Choose Maker….";
}
