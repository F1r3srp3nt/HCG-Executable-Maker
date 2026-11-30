using System.Runtime.InteropServices;

namespace HCG.ExecutableMaker.App.Services;

/// <summary>
/// Picks a macOS package — an application bundle (.app) or an Xcode project — as one item, with AppKit's own NSOpenPanel.
/// <para>
/// Why not Avalonia's picker (12.1.4, native/Avalonia.Native/src/OSX/StorageProvider.mm and src/Avalonia.Native/StorageProviderApi.cs):
/// </para>
/// <list type="number">
/// <item><b>Greyed out.</b> A pattern <c>*.app</c> becomes <c>[UTType typeWithFilenameExtension:@"app"]</c>, which only looks for
/// types conforming to <c>public.data</c>: it is <c>com.apple.application-file</c> (a flat-file application), which an app
/// bundle (a package, i.e. a directory) does not conform to, so the panel disables every app (checked on macOS by CI). The pattern also wins over <c>AppleUniformTypeIdentifiers</c>, which
/// are then not used at all.</item>
/// <item><b>Dropped.</b> Even an enabled bundle would not come back: the file picker keeps only <c>IStorageFile</c> results, and
/// a bundle is a directory, so it becomes a folder item that is filtered out.</item>
/// <item>The folder picker sets <c>treatsFilePackagesAsDirectories = YES</c>, so bundles are shown as plain folders.</item>
/// </list>
/// This panel lets the person choose files only, treats packages as single items, and allows exactly the package type
/// (<c>allowedContentTypes</c>, macOS 11+). It runs modally on the main thread; the chosen path is returned as macOS states it
/// (spaces and Unicode intact). Cancel returns <see cref="Outcome.Cancelled"/>, so callers keep their previous selection.
/// </summary>
public static class MacPackagePicker
{
    public const string ApplicationBundle = "com.apple.application-bundle";
    public const string XcodeProject = "com.apple.xcode.project";

    public enum Route { NativePackagePanel, FolderPicker, FilePicker }

    public enum Outcome { Picked, Cancelled, Unavailable }

    /// <summary>The package type for a picker's patterns, or null when they name ordinary files.</summary>
    public static string? PackageTypeFor(IReadOnlyList<string> patterns) => patterns switch
    {
        ["*.app"] => ApplicationBundle,
        ["*.xcodeproj"] => XcodeProject,
        _ => null,
    };

    /// <summary>Which picker serves a request on this computer.</summary>
    public static Route RouteFor(string? packageType, bool isMac, bool macOs11OrLater) =>
        packageType is null || !isMac ? Route.FilePicker
        : macOs11OrLater ? Route.NativePackagePanel
        : Route.FolderPicker;

    public static Route RouteForThisComputer(string? packageType) =>
        RouteFor(packageType, OperatingSystem.IsMacOS(), OperatingSystem.IsMacOSVersionAtLeast(11));

    /// <summary>
    /// A picked path without the trailing separator a directory URL carries (never shortened to nothing). Otherwise exactly
    /// as AppKit returns it: its Unicode form (often decomposed, NFD) is not changed, because a volume that does not ignore
    /// normalization (some network or exFAT volumes) would not find the item under another form. Compare paths with
    /// <see cref="SameText"/>, never by rewriting them.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var trimmed = path.TrimEnd('/', Path.DirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

    /// <summary>Whether two paths are the same text up to Unicode normalization (a typed NFC path and AppKit's NFD one).</summary>
    public static bool SameText(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(a.Normalize(System.Text.NormalizationForm.FormC), b.Normalize(System.Text.NormalizationForm.FormC), StringComparison.Ordinal);

    /// <summary>Shows the panel. <see cref="Outcome.Unavailable"/> (with the reason) when this Mac cannot show it; then use the folder picker.</summary>
    public static (Outcome Outcome, string? Path, string? Reason) Pick(string title, string packageType) => Pick(title, packageType, null);

    /// <param name="beforeRun">CI only: called with the configured panel just before it is shown (to schedule OK or Cancel).</param>
    internal static (Outcome Outcome, string? Path, string? Reason) Pick(string title, string packageType, Action<IntPtr>? beforeRun)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11)) return (Outcome.Unavailable, null, "macOS 11 or later is needed for package types.");
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            if (!ObjC.IsMainThread()) return (Outcome.Unavailable, null, "The panel runs on the main thread only.");
            var (panel, reason) = CreatePanel(title, packageType);
            if (panel == IntPtr.Zero) return (Outcome.Unavailable, null, reason);
            beforeRun?.Invoke(panel);
            var response = ObjC.SendNInt(panel, ObjC.Sel("runModal"));
            if (response != 1) return (Outcome.Cancelled, null, null);   // NSModalResponseOK = 1
            var urls = ObjC.Send(panel, ObjC.Sel("URLs"));
            if (urls == IntPtr.Zero || ObjC.SendNUInt(urls, ObjC.Sel("count")) == 0) return (Outcome.Cancelled, null, null);
            var url = ObjC.Send(urls, ObjC.Sel("objectAtIndex:"), (nuint)0);
            return (Outcome.Picked, Normalize(ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("path")))), null);
        }
        finally { ObjC.objc_autoreleasePoolPop(pool); }
    }

    /// <summary>
    /// The configured panel (autoreleased; call inside a pool on the main thread), or zero with the reason. Used by
    /// <see cref="Pick"/> and by the CI self-check, which reads the configuration back without showing the panel.
    /// </summary>
    public static (IntPtr Panel, string? Reason) CreatePanel(string title, string packageType)
    {
        ObjC.LoadFrameworks();
        var utTypeClass = ObjC.Class("UTType");
        var panelClass = ObjC.Class("NSOpenPanel");
        if (utTypeClass == IntPtr.Zero || panelClass == IntPtr.Zero) return (IntPtr.Zero, "AppKit or UniformTypeIdentifiers is not available.");
        var type = ObjC.Send(utTypeClass, ObjC.Sel("typeWithIdentifier:"), ObjC.NSString(packageType));
        if (type == IntPtr.Zero || !ObjC.SendBool(type, ObjC.Sel("isDeclared")))
            return (IntPtr.Zero, $"This Mac does not declare the type {packageType} (is the app that defines it installed?).");
        var panel = ObjC.Send(panelClass, ObjC.Sel("openPanel"));
        if (panel == IntPtr.Zero) return (IntPtr.Zero, "NSOpenPanel could not be created.");
        ObjC.SendVoid(panel, ObjC.Sel("setCanChooseFiles:"), true);
        ObjC.SendVoid(panel, ObjC.Sel("setCanChooseDirectories:"), false);
        ObjC.SendVoid(panel, ObjC.Sel("setTreatsFilePackagesAsDirectories:"), false);   // a package is one item
        ObjC.SendVoid(panel, ObjC.Sel("setAllowsMultipleSelection:"), false);
        ObjC.SendVoid(panel, ObjC.Sel("setCanCreateDirectories:"), false);
        ObjC.SendVoid(panel, ObjC.Sel("setResolvesAliases:"), true);
        ObjC.Send(panel, ObjC.Sel("setAllowedContentTypes:"), ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), type));
        ObjC.Send(panel, ObjC.Sel("setTitle:"), ObjC.NSString(title));
        ObjC.Send(panel, ObjC.Sel("setMessage:"), ObjC.NSString(title));
        ObjC.Send(panel, ObjC.Sel("setPrompt:"), ObjC.NSString("Choose"));
        return (panel, null);
    }

    /// <summary>The configuration of a panel, read back from AppKit (CI self-check).</summary>
    public static (bool ChooseFiles, bool ChooseDirectories, bool PackagesAsDirectories, bool Multiple, IReadOnlyList<string> AllowedTypes) Describe(IntPtr panel)
    {
        var allowed = new List<string>();
        var types = ObjC.Send(panel, ObjC.Sel("allowedContentTypes"));
        for (nuint i = 0; types != IntPtr.Zero && i < ObjC.SendNUInt(types, ObjC.Sel("count")); i++)
            allowed.Add(ObjC.ToManaged(ObjC.Send(ObjC.Send(types, ObjC.Sel("objectAtIndex:"), i), ObjC.Sel("identifier"))) ?? "");
        return (ObjC.SendBool(panel, ObjC.Sel("canChooseFiles")), ObjC.SendBool(panel, ObjC.Sel("canChooseDirectories")),
            ObjC.SendBool(panel, ObjC.Sel("treatsFilePackagesAsDirectories")), ObjC.SendBool(panel, ObjC.Sel("allowsMultipleSelection")), allowed);
    }

    /// <summary>Whether the item at <paramref name="path"/> has a content type that conforms to <paramref name="typeIdentifier"/> (as the panel decides).</summary>
    public static bool Conforms(string path, string typeIdentifier)
    {
        ObjC.LoadFrameworks();
        var url = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NSString(path));
        var key = ObjC.Constant(ObjC.Foundation, "NSURLContentTypeKey");
        var values = ObjC.Send(url, ObjC.Sel("resourceValuesForKeys:error:"), ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), key), IntPtr.Zero);
        var contentType = values == IntPtr.Zero ? IntPtr.Zero : ObjC.Send(values, ObjC.Sel("objectForKey:"), key);
        var wanted = ObjC.Send(ObjC.Class("UTType"), ObjC.Sel("typeWithIdentifier:"), ObjC.NSString(typeIdentifier));
        return contentType != IntPtr.Zero && wanted != IntPtr.Zero && ObjC.SendBool(contentType, ObjC.Sel("conformsToType:"), wanted);
    }

    /// <summary>The type Avalonia derives from the extension (root cause evidence): its identifier, and whether an app bundle conforms to it.</summary>
    public static (string? Identifier, bool BundleConforms) AvaloniaExtensionType(string extension)
    {
        ObjC.LoadFrameworks();
        var utType = ObjC.Class("UTType");
        var derived = ObjC.Send(utType, ObjC.Sel("typeWithFilenameExtension:"), ObjC.NSString(extension));
        var bundle = ObjC.Send(utType, ObjC.Sel("typeWithIdentifier:"), ObjC.NSString(ApplicationBundle));
        return (derived == IntPtr.Zero ? null : ObjC.ToManaged(ObjC.Send(derived, ObjC.Sel("identifier"))),
            derived != IntPtr.Zero && bundle != IntPtr.Zero && ObjC.SendBool(bundle, ObjC.Sel("conformsToType:"), derived));
    }

    /// <summary>Round-trips a path through NSURL as the panel returns it (spaces, Unicode).</summary>
    public static string? RoundTrip(string path)
    {
        ObjC.LoadFrameworks();
        var url = ObjC.Send(ObjC.Class("NSURL"), ObjC.Sel("fileURLWithPath:"), ObjC.NSString(path));
        return Normalize(ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("path"))));
    }

    public static IntPtr PushPool() => ObjC.objc_autoreleasePoolPush();
    public static void PopPool(IntPtr pool) => ObjC.objc_autoreleasePoolPop(pool);

    /// <summary>The few Objective-C runtime calls this needs (exact signatures per call shape; BOOL is one byte).</summary>
    internal static class ObjC
    {
        private const string Lib = "/usr/lib/libobjc.A.dylib";
        public const string Foundation = "/System/Library/Frameworks/Foundation.framework/Foundation";
        private static bool _loaded;

        public static void LoadFrameworks()
        {
            if (_loaded) return;
            foreach (var f in new[] { Foundation, "/System/Library/Frameworks/AppKit.framework/AppKit", "/System/Library/Frameworks/UniformTypeIdentifiers.framework/UniformTypeIdentifiers" })
                NativeLibrary.TryLoad(f, out _);
            _loaded = true;
        }

        [DllImport(Lib)] public static extern IntPtr objc_getClass(string name);
        [DllImport(Lib)] public static extern IntPtr sel_registerName(string name);
        [DllImport(Lib)] public static extern IntPtr objc_autoreleasePoolPush();
        [DllImport(Lib)] public static extern void objc_autoreleasePoolPop(IntPtr pool);

        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr receiver, IntPtr selector, nuint index);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern void SendAfterDelay(IntPtr receiver, IntPtr selector, IntPtr aSelector, IntPtr argument, double delay, IntPtr modes);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern void SendVoid(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool value);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SendBool(IntPtr receiver, IntPtr selector);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SendBool(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern nint SendNInt(IntPtr receiver, IntPtr selector);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] public static extern nuint SendNUInt(IntPtr receiver, IntPtr selector);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr SendCString(IntPtr receiver, IntPtr selector, byte[] utf8);

        public static IntPtr Class(string name) => objc_getClass(name);
        public static IntPtr Sel(string name) => sel_registerName(name);
        public static bool IsMainThread() => SendBool(Class("NSThread"), Sel("isMainThread"));

        public static IntPtr NSString(string value)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(value + "\0");
            return SendCString(Class("NSString"), Sel("stringWithUTF8String:"), bytes);
        }

        public static string? ToManaged(IntPtr nsString) =>
            nsString == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(nsString, Sel("UTF8String")));

        /// <summary>The value of an exported NSString* constant (e.g. NSURLContentTypeKey).</summary>
        public static IntPtr Constant(string library, string symbol) =>
            NativeLibrary.TryLoad(library, out var lib) && NativeLibrary.TryGetExport(lib, symbol, out var address) ? Marshal.ReadIntPtr(address) : IntPtr.Zero;
    }
}
