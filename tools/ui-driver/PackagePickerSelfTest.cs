using System.Diagnostics;
using HCG.ExecutableMaker.App.Services;
using HCG.ExecutableMaker.Packaging.MacDistribution;
using ObjC = HCG.ExecutableMaker.App.Services.MacPackagePicker.ObjC;

namespace HCG.ExecutableMaker.UiDriver;

/// <summary>
/// macOS CI check of the application picker (MacPackagePicker) against the real AppKit:
/// the panel's configuration read back, which items it allows (an app bundle yes; a plain folder or file no), the root cause
/// (the type Avalonia derives from "*.app" matches no bundle), path round trips, and the real panel shown and answered by
/// AppKit itself (OK with the app chosen; Cancel). It does not move the pointer; a person choosing in the panel is still
/// checked by hand.
/// <code>hcg-ui-driver --package-picker-selftest --app "&lt;dir with spaces&gt;/X.app" --folder &lt;plain dir&gt; --file &lt;plain file&gt; [--show-panel]</code>
/// </summary>
internal static class PackagePickerSelfTest
{
    public static int Run(Dictionary<string, string> args)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11)) { Console.Error.WriteLine("The package picker check runs on macOS 11 or later."); return 2; }
        var app = Path.GetFullPath(args["app"]);
        var folder = Path.GetFullPath(args["folder"]);
        var file = Path.GetFullPath(args["file"]);
        var expectedId = MacAppFacts.Read(app).BundleIdentifier ?? "(none)";
        if (args.TryGetValue("screens", out var screens)) _screens = Directory.CreateDirectory(screens).FullName;
        var failures = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "✓ " : "✗ ") + what);
            if (!ok) failures++;
        }

        var pool = MacPackagePicker.PushPool();
        try
        {
            Check(MacPackagePicker.RouteForThisComputer(MacPackagePicker.ApplicationBundle) == MacPackagePicker.Route.NativePackagePanel,
                "applications are chosen with AppKit's package panel on this Mac");
            Check(MacPackagePicker.RouteForThisComputer(MacPackagePicker.PackageTypeFor(["*.xcodeproj"])) == MacPackagePicker.Route.NativePackagePanel,
                "Xcode projects too");

            // Root cause: what Avalonia 12.1.4 sends to the panel for Patterns = ["*.app"].
            var (derived, bundleConforms) = MacPackagePicker.AvaloniaExtensionType("app");
            Check(!bundleConforms, $"root cause: [UTType typeWithFilenameExtension:@\"app\"] is {derived ?? "(none)"}, a flat-file type an app bundle does not conform to (so Avalonia's picker greys apps out)");

            ObjC.Send(ObjC.Class("NSApplication"), ObjC.Sel("sharedApplication"));
            var (panel, reason) = MacPackagePicker.CreatePanel("Choose an app (CI)", MacPackagePicker.ApplicationBundle);
            Check(panel != IntPtr.Zero, "the panel is created" + (reason is null ? "" : $" ({reason})"));
            if (panel != IntPtr.Zero)
            {
                var d = MacPackagePicker.Describe(panel);
                Check(d.ChooseFiles && !d.ChooseDirectories, $"files only (canChooseFiles={d.ChooseFiles}, canChooseDirectories={d.ChooseDirectories})");
                Check(!d.PackagesAsDirectories, "packages are single items (treatsFilePackagesAsDirectories=NO)");
                Check(!d.Multiple, "one item at a time");
                Check(d.AllowedTypes.SequenceEqual([MacPackagePicker.ApplicationBundle]), "allowedContentTypes = " + string.Join(", ", d.AllowedTypes));
            }
            Check(MacPackagePicker.Conforms(app, MacPackagePicker.ApplicationBundle), $"the app bundle is allowed: {app}");
            Check(!MacPackagePicker.Conforms(folder, MacPackagePicker.ApplicationBundle), $"a plain folder is not: {folder}");
            Check(!MacPackagePicker.Conforms(file, MacPackagePicker.ApplicationBundle), $"a plain file is not: {file}");
            var round = MacPackagePicker.RoundTrip(app);
            Check(MacPackagePicker.SameText(round, app), $"the path comes back through NSURL as the same text (spaces, Unicode{(round == app ? "" : "; AppKit's form differs in normalization and is kept as is")}): {round}");
            Check(round is not null && Opens(round, expectedId), $"that exact path opens the app and its Info.plist reads ({expectedId})");
            Check(MacPackagePicker.Normalize(app + "/") == app, "a trailing slash is removed");

            if (args.ContainsKey("show-panel"))
            {
                // The real panel, run modally, operated with the keyboard the way a person does (System Events keystrokes:
                // ⌘⇧G, the path, Return, Return to Open; Escape to cancel). The panel runs out of process on current macOS,
                // so no in-process call can choose an item in it; nothing here does. A Cancel after 60 s ends a stuck panel.
                var nsApp = ObjC.Send(ObjC.Class("NSApplication"), ObjC.Sel("sharedApplication"));
                ObjC.SendVoid(nsApp, ObjC.Sel("setActivationPolicy:"), IntPtr.Zero);   // NSApplicationActivationPolicyRegular
                ObjC.SendVoid(nsApp, ObjC.Sel("activateIgnoringOtherApps:"), true);

                var shown = IntPtr.Zero;
                Process? typist = null;
                var chosen = MacPackagePicker.Pick("Choose an app (CI: typed path, Open)", MacPackagePicker.ApplicationBundle,
                    p => { Guard(shown = p); typist = Keystrokes(open: app); });
                Forget(shown);
                Report(typist);
                Check(chosen.Outcome == MacPackagePicker.Outcome.Picked && MacPackagePicker.SameText(chosen.Path, app),
                    $"shown, the app's path typed and Open pressed: {chosen.Outcome} {chosen.Path ?? chosen.Reason}");
                Check(chosen.Path is not null && Opens(chosen.Path, expectedId), "the path the panel returned opens the app and its Info.plist reads");
                // AppKit's exact bytes, for the CI step that then inspects and signs the app through that path.
                if (chosen.Path is not null && args.TryGetValue("picked-out", out var pickedOut))
                    File.WriteAllText(pickedOut, chosen.Path, new System.Text.UTF8Encoding(false));

                var cancelled = MacPackagePicker.Pick("Choose an app (CI: Escape)", MacPackagePicker.ApplicationBundle,
                    p => { Guard(shown = p); typist = Keystrokes(open: null); });
                Forget(shown);
                Report(typist);
                Check(cancelled.Outcome == MacPackagePicker.Outcome.Cancelled && cancelled.Path is null, $"Escape cancels and returns nothing: {cancelled.Outcome}");
            }
        }
        finally { MacPackagePicker.PopPool(pool); }

        Console.WriteLine(failures == 0 ? "Package picker check: all checks passed." : $"Package picker check: {failures} failed.");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>The path reaches the bundle: it is a directory, and Maker's own Info.plist reader finds the expected identifier.</summary>
    private static bool Opens(string path, string expectedId) =>
        Directory.Exists(path) && MacAppFacts.Read(path) is { Problem: null } facts && facts.BundleIdentifier == expectedId;

    /// <summary>Drops the Cancel still scheduled for a panel that has closed (it would end the next panel).</summary>
    private static void Forget(IntPtr panel)
    {
        if (panel != IntPtr.Zero) ObjC.SendVoid(ObjC.Class("NSObject"), ObjC.Sel("cancelPreviousPerformRequestsWithTarget:"), panel);
    }

    /// <summary>A Cancel after 60 s from the panel's own run loop, so the check always ends.</summary>
    private static void Guard(IntPtr panel)
    {
        var modes = ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("array"));
        modes = ObjC.Send(modes, ObjC.Sel("arrayByAddingObject:"), ObjC.NSString("NSModalPanelRunLoopMode"));
        modes = ObjC.Send(modes, ObjC.Sel("arrayByAddingObject:"), ObjC.NSString("kCFRunLoopDefaultMode"));
        ObjC.SendAfterDelay(panel, ObjC.Sel("performSelector:withObject:afterDelay:inModes:"), ObjC.Sel("cancel:"), IntPtr.Zero, 60, modes);
    }

    /// <summary>
    /// Types into the frontmost window (the panel) with System Events, as a person would: ⌘⇧G, the path, Return (the panel
    /// goes to the item and selects it), Return (Open); or only Escape. The path is passed as an argument, never as script.
    /// </summary>
    private static Process Keystrokes(string? open)
    {
        var start = new ProcessStartInfo("/usr/bin/osascript") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        // Screenshots after each stage (best effort), so a failure shows where the panel stopped.
        const string shot = "do shell script \"screencapture -x \" & quoted form of ((item 2 of argv) & \"/package-picker-\" & ";
        string[] lines = open is null
            ? ["on run argv", "delay 4", shot + "\"1-before-escape.png\")", "tell application \"System Events\" to key code 53", "end run"]
            : ["on run argv", "delay 4", shot + "\"1-shown.png\")",
               // The path is pasted, not typed: keystroke drops characters that are not on the keyboard layout (Å, ü, –).
               "set the clipboard to (item 1 of argv)",
               "tell application \"System Events\" to keystroke \"g\" using {command down, shift down}", "delay 2",
               "tell application \"System Events\" to keystroke \"v\" using command down", "delay 2",
               shot + "\"2-go-to-path.png\")",
               "tell application \"System Events\" to key code 36", "delay 3",      // Return: go to the item and select it
               shot + "\"3-selected.png\")",
               "tell application \"System Events\" to key code 36", "delay 3",      // Return: Open
               shot + "\"4-after-open.png\")",
               "tell application \"System Events\" to keystroke \"o\" using command down", "end run"];   // ⌘O if Return did not open
        foreach (var line in lines) { start.ArgumentList.Add("-e"); start.ArgumentList.Add(line); }
        start.ArgumentList.Add(open ?? "");
        start.ArgumentList.Add(_screens);
        return Process.Start(start)!;
    }

    private static string _screens = Path.GetTempPath();

    private static void Report(Process? typist)
    {
        if (typist is null) return;
        if (!typist.WaitForExit(30_000)) { typist.Kill(); Console.WriteLine("  (keystrokes: osascript did not finish)"); return; }
        var err = typist.StandardError.ReadToEnd().Trim();
        Console.WriteLine($"  (keystrokes: osascript exit {typist.ExitCode}{(err.Length == 0 ? "" : ": " + err)})");
    }
}
