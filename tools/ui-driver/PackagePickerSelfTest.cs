using System.Runtime.InteropServices;
using HCG.ExecutableMaker.App.Services;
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
            Check(round == app, $"the path comes back unchanged through NSURL (spaces, Unicode): {round}");
            Check(MacPackagePicker.Normalize(app + "/") == app, "a trailing slash is removed");

            if (args.ContainsKey("show-panel"))
            {
                // The real panel, run modally, answered by AppKit's own OK and Cancel actions (the buttons' actions).
                var nsApp = ObjC.Send(ObjC.Class("NSApplication"), ObjC.Sel("sharedApplication"));
                ObjC.SendVoid(nsApp, ObjC.Sel("setActivationPolicy:"), IntPtr.Zero);   // NSApplicationActivationPolicyRegular
                ObjC.SendVoid(nsApp, ObjC.Sel("activateIgnoringOtherApps:"), true);

                var shown = IntPtr.Zero;
                var chosen = MacPackagePicker.Pick("Choose an app (CI: OK)", MacPackagePicker.ApplicationBundle, p => Answer(shown = p, select: app, pressOk: true));
                Forget(shown);
                Check(chosen.Outcome == MacPackagePicker.Outcome.Picked && chosen.Path == app,
                    $"shown, the app chosen and OK pressed: {chosen.Outcome} {chosen.Path ?? chosen.Reason}");

                var cancelled = MacPackagePicker.Pick("Choose an app (CI: Cancel)", MacPackagePicker.ApplicationBundle, p => Answer(shown = p, select: app, pressOk: false));
                Forget(shown);
                Check(cancelled.Outcome == MacPackagePicker.Outcome.Cancelled && cancelled.Path is null, $"Cancel returns nothing: {cancelled.Outcome}");
            }
        }
        finally { MacPackagePicker.PopPool(pool); }

        Console.WriteLine(failures == 0 ? "Package picker check: all checks passed." : $"Package picker check: {failures} failed.");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Drops the answers still scheduled for a panel that has closed (its guard Cancel would end the next panel).</summary>
    private static void Forget(IntPtr panel)
    {
        foreach (var target in new[] { panel, _probe })
            if (target != IntPtr.Zero) ObjC.SendVoid(ObjC.Class("NSObject"), ObjC.Sel("cancelPreviousPerformRequestsWithTarget:"), target);
    }

    // A tiny Objective-C object whose tick: runs managed code inside the panel's modal run loop: it records what the panel
    // has selected, then sends the panel's own ok: (or cancel:).
    private delegate void TickFn(IntPtr self, IntPtr selector, IntPtr argument);
    private static TickFn? _tickFn;
    private static IntPtr _probe, _panel;
    private static bool _pressOk;
    private static string _selectionBeforeOk = "";

    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nint extraBytes);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern void objc_registerClassPair(IntPtr cls);
    [DllImport("/usr/lib/libobjc.A.dylib")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool class_addMethod(IntPtr cls, IntPtr selector, IntPtr imp, string types);

    private static IntPtr Probe()
    {
        if (_probe != IntPtr.Zero) return _probe;
        var cls = objc_allocateClassPair(ObjC.Class("NSObject"), "HCGPackagePickerProbe", 0);
        _tickFn = Tick;
        class_addMethod(cls, ObjC.Sel("tick:"), Marshal.GetFunctionPointerForDelegate(_tickFn), "v@:@");
        objc_registerClassPair(cls);
        return _probe = ObjC.Send(ObjC.Send(cls, ObjC.Sel("alloc")), ObjC.Sel("init"));
    }

    private static void Tick(IntPtr self, IntPtr selector, IntPtr argument)
    {
        _selectionBeforeOk = Selection(_panel);
        Console.WriteLine($"  (the panel's selection {(_pressOk ? "before OK" : "before Cancel")}: {(_selectionBeforeOk.Length == 0 ? "none" : _selectionBeforeOk)})");
        ObjC.SendVoid(_panel, ObjC.Sel(_pressOk ? "ok:" : "cancel:"), IntPtr.Zero);
    }

    private static string Selection(IntPtr panel)
    {
        var urls = ObjC.Send(panel, ObjC.Sel("URLs"));
        var paths = new List<string>();
        for (nuint i = 0; urls != IntPtr.Zero && i < ObjC.SendNUInt(urls, ObjC.Sel("count")); i++)
            paths.Add(ObjC.ToManaged(ObjC.Send(ObjC.Send(urls, ObjC.Sel("objectAtIndex:"), i), ObjC.Sel("path"))) ?? "");
        return string.Join(", ", paths);
    }

    /// <summary>
    /// Opens the panel in the app's folder with the app named (directoryURL + nameFieldStringValue, AppKit's way of
    /// preselecting an item), then answers from the panel's own run loop: OK, or Cancel.
    /// </summary>
    private static void Answer(IntPtr panel, string select, bool pressOk)
    {
        _panel = panel;
        _pressOk = pressOk;
        _selectionBeforeOk = "";
        var folder = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:isDirectory:"), ObjC.NSString(Path.GetDirectoryName(select)!), (IntPtr)1);
        ObjC.SendVoid(panel, ObjC.Sel("setDirectoryURL:"), folder);
        ObjC.SendVoid(panel, ObjC.Sel("setNameFieldStringValue:"), ObjC.NSString(Path.GetFileName(select)));
        var modes = ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("array"));
        modes = ObjC.Send(modes, ObjC.Sel("arrayByAddingObject:"), ObjC.NSString("NSModalPanelRunLoopMode"));
        modes = ObjC.Send(modes, ObjC.Sel("arrayByAddingObject:"), ObjC.NSString("kCFRunLoopDefaultMode"));
        var perform = ObjC.Sel("performSelector:withObject:afterDelay:inModes:");
        ObjC.SendAfterDelay(Probe(), perform, ObjC.Sel("tick:"), IntPtr.Zero, 4, modes);
        // A Cancel after that in any case, so the check ends even if OK did nothing (an item that is not allowed).
        ObjC.SendAfterDelay(panel, perform, ObjC.Sel("cancel:"), IntPtr.Zero, 20, modes);
    }
}
