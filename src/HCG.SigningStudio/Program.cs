using Avalonia;
using HCG.SigningStudio.Core;

namespace HCG.SigningStudio;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine($"HCG Signing Studio {typeof(Program).Assembly.GetName().Version} · client of {HCG.Signing.Contract.SigningProtocol.Id} (signing by HCG Executable Maker)");
            return 0;
        }
        if (args.Contains("--headless-slice")) return HeadlessSlice.Run(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}

/// <summary>
/// <c>HCGSigningStudio --headless-slice --maker &lt;HCGExecutableMaker&gt; --app &lt;X.app&gt; --entitlements &lt;plist&gt;
/// --out &lt;dir&gt; [--product &lt;id&gt;] [--version 1.0.0] [--build 1]</c>: the first end-to-end path without the window
/// (import → Maker's engine → verified TEST-signed copy → private Store draft handoff). Exit 0 when every check passed.
/// </summary>
internal static class HeadlessSlice
{
    public static int Run(string[] args)
    {
        string? Arg(string n) => args.SkipWhile(a => a != n).Skip(1).FirstOrDefault();
        if (Arg("--app") is not { } app || Arg("--out") is not { } output || Arg("--entitlements") is not { } ent)
        {
            Console.Error.WriteLine("Usage: --headless-slice [--maker <HCGExecutableMaker>] --app <X.app> --entitlements <plist> --out <dir> [--product <id>] [--version V] [--build B]");
            return 2;
        }
        var installs = MakerLocator.FindAllAsync(Arg("--maker") is { } m ? Path.GetFullPath(m) : StudioSettings.Load().MakerPath).GetAwaiter().GetResult();
        foreach (var i in installs) Console.WriteLine($"Maker candidate: {i.Path} ({i.Source}) — {i.State}: {i.Explanation}");
        if (installs.FirstOrDefault(i => i.IsCompatible) is not { } maker)
        {
            Console.Error.WriteLine(installs.Count == 0 ? MakerLocator.MissingExplanation : "No compatible Executable Maker: see the reasons above.");
            return 3;
        }
        Console.WriteLine($"Using {maker.Label}");
        var outcome = new VerticalSlice(new MakerClient(maker, Path.Combine(Path.GetTempPath(), "hcg-signing-studio-" + Guid.NewGuid().ToString("N")[..8])), Console.WriteLine)
            .RunAsync(Path.GetFullPath(app), Path.GetFullPath(ent), Path.GetFullPath(output), Arg("--product") ?? "hcg-signing-studio-slice", Arg("--version") ?? "1.0.0", Arg("--build") ?? "1", CancellationToken.None)
            .GetAwaiter().GetResult();
        Console.WriteLine(outcome.Passed ? "Vertical slice: all checks passed (TEST signature; not for distribution)." : "Vertical slice: a check failed.");
        return outcome.Passed ? 0 : 1;
    }
}
