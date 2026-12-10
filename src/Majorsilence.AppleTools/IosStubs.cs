using System.Text.RegularExpressions;

namespace Majorsilence.AppleTools;

/// <summary>
/// Builds the iOS linker stub sysroot (src/sysroot) from the .NET packs, open-source rules and the
/// imports of common third-party libraries - no Apple SDK file is read.
///
/// <b>Which symbols.</b> Those an app can import: the undefined symbols of the iOS runtime packs'
/// native libraries and of well-known third-party static libraries (MAUI's Swift interop; Firebase
/// Analytics and Google App Measurement, of whose binaries only these names are read),
/// Microsoft.iOS.dll's P/Invoke entry points and <c>[Field]</c> globals, zig's libSystem list, and
/// the C++ ABI's runtime entry points.
///
/// <b>Which library.</b> Decided the way Microsoft.iOS itself does, from open sources:
/// <list type="bullet">
/// <item>Functions and globals: the library the bindings name. Those paths are exercised at run
///   time - Mono resolves each P/Invoke and field with <c>dlopen(path)</c> + <c>dlsym</c>.</item>
/// <item>libSystem: zig's list (MIT). libobjc, libc++, zlib, ICU: their open-source projects' API
///   names and install names.</item>
/// <item>Swift: the module encoded in each mangled name - its overlay library if it is one of
///   Swift's historical Darwin overlays (<see cref="HistoricalOverlays"/>), else the overlay or framework
///   the inputs' own objects autolink (<c>-lswiftX</c> / <c>-framework X</c>); and the library splits in
///   <see cref="LibraryMoves"/>.</item>
/// <item>Objective-C classes: listed under the framework their binding namespace names, as a hint
///   only - which framework an app using the class must load. Microsoft.iOS never names a class's
///   library (it finds classes with <c>objc_getClass</c>), and classes do move between frameworks
///   (NSLayoutConstraint: UIKit's namespace, Foundation's binary), so the link doesn't bind them to
///   it: <see cref="StubLink"/> leaves them to dyld's flat lookup, which finds a class wherever it
///   lives on the running OS version.</item>
/// </list>
/// Compatibility versions are 0.0.0 (dyld only requires the installed library's to be at least
/// the recorded one); current versions are left out.
///
/// The same rules make the Mac Catalyst stubs (<see cref="StubPlatform.MacCatalyst"/>) from the
/// Microsoft.MacCatalyst packs. Its frameworks keep the install names the bindings use
/// (<c>/System/Library/Frameworks/UIKit.framework/UIKit</c>): dyld loads the iOSSupport copy for a
/// Catalyst process.
/// </summary>
public static class IosStubs
{
    public const string LibSystem = "/usr/lib/libSystem.B.dylib";  // Libsystem (APSL)
    public const string LibObjc = "/usr/lib/libobjc.A.dylib";      // objc4 (APSL)
    public const string LibCxx = "/usr/lib/libc++.1.dylib";        // LLVM libc++ (Apache-2.0)

    /// <summary>
    /// Linker names of <c>/usr/lib</c> libraries apps link (the workload names <c>-lz -liconv
    /// -lcompression -licucore -lobjc -lc++ -ldl -lm</c>), to their install names as each open-source
    /// project builds them (zlib, GNU libiconv, ICU, objc4, Libsystem, LLVM libc++).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> UsrLib = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["libSystem.dylib"] = LibSystem, ["libSystem.B.dylib"] = LibSystem, ["libc.dylib"] = LibSystem,
        ["libdispatch.dylib"] = LibSystem,
        ["libobjc.dylib"] = LibObjc, ["libobjc.A.dylib"] = LibObjc,
        ["libc++.dylib"] = LibCxx, ["libc++.1.dylib"] = LibCxx,
        ["libz.dylib"] = "/usr/lib/libz.1.dylib",
        ["libiconv.dylib"] = "/usr/lib/libiconv.2.dylib",
        ["libicucore.dylib"] = "/usr/lib/libicucore.A.dylib",
        ["libcompression.dylib"] = "/usr/lib/libcompression.dylib",
        ["libsqlite3.dylib"] = "/usr/lib/libsqlite3.dylib",
        ["libxml2.dylib"] = "/usr/lib/libxml2.2.dylib",
    };

    // The linker names Libsystem's own build installs as aliases of libSystem.
    static readonly string[] LibSystemAliases = ["libc", "libm", "libdl", "libpthread", "libinfo", "libdbm", "libpoll", "libproc", "librpcsvc"];

    /// <summary>
    /// The Darwin overlay modules of Swift 5.1 - the first release whose Swift libraries ship in
    /// iOS (12.2) - as listed in Swift's open-source tree (swift-5.1-RELEASE stdlib/public/Darwin,
    /// plus Darwin from stdlib/public/Platform). Each is <c>/usr/lib/swift/libswift&lt;Module&gt;.dylib</c>
    /// on every iOS version since, so a symbol of one of these modules binds to it: where an
    /// overlay's code later moved (CGFloat into the CoreFoundation overlay, much of Foundation's
    /// into Foundation itself), the old library still provides it for the apps built against it.
    /// </summary>
    public static readonly IReadOnlySet<string> HistoricalOverlays = new HashSet<string>(StringComparer.Ordinal)
    {
        "ARKit", "AVFoundation", "Accelerate", "AppKit", "AssetsLibrary", "CallKit", "CloudKit", "Compression", "Contacts",
        "CoreAudio", "CoreData", "CoreFoundation", "CoreGraphics", "CoreImage", "CoreLocation", "CoreMedia", "CryptoTokenKit",
        "Dispatch", "Foundation", "GLKit", "GameplayKit", "HomeKit", "IOKit", "Intents", "MapKit", "MediaPlayer", "Metal",
        "MetalKit", "ModelIO", "NaturalLanguage", "Network", "ObjectiveC", "OpenCL", "Photos", "QuartzCore", "SafariServices",
        "SceneKit", "SpriteKit", "UIKit", "Vision", "WatchKit", "XCTest", "XPC", "os", "simd", "Darwin",
    };

    /// <summary>
    /// Libraries split out of another one, with the OS range in which apps must bind to the old
    /// library instead - written as the library-wide <c>$ld$previous$</c> directives Swift's own
    /// build adds (swift stdlib/public/ClangOverlays/linker-support/magic-symbols-for-install-name.c).
    /// Swift 6 split Darwin's C modules out of libswiftDarwin in iOS 18: _Builtin_float, and the
    /// modules of the C library's headers (_errno, _math, _signal, _stdio, _time, sys_time,
    /// unistd), which Swift code built with Xcode 16 or later autolinks. The range starts at the
    /// first OS version with Swift (<see cref="StubPlatform.SwiftInOS"/>).
    /// </summary>
    public static readonly (string Library, string PreviousLibrary, string End)[] LibraryMoves =
        new[] { "_Builtin_float", "_errno", "_math", "_signal", "_stdio", "_time", "sys_time", "unistd" }
            .Select(m => ($"/usr/lib/swift/libswift{m}.dylib", "/usr/lib/swift/libswiftDarwin.dylib", "18.0")).ToArray();

    /// <summary>The install name of Swift's overlay library for <paramref name="module"/>.</summary>
    public static string SwiftOverlay(string module, StubPlatform platform) =>
        platform.IosSupportOverlays.Contains(module) ? $"/System/iOSSupport/usr/lib/swift/libswift{module}.dylib" : $"/usr/lib/swift/libswift{module}.dylib";

    // Documented C API prefixes of the frameworks the runtime packs' native code calls directly.
    static readonly (string Prefix, string Framework)[] CPrefixes =
    [
        ("_CFHTTP", "CFNetwork"), ("_kCFHTTP", "CFNetwork"), ("_CFReadStreamCreateForHTTPRequest", "CFNetwork"), ("_CFNetwork", "CFNetwork"),
        ("_CF", "CoreFoundation"), ("_kCF", "CoreFoundation"), ("___CF", "CoreFoundation"),
        ("_Sec", "Security"), ("_kSec", "Security"), ("_SSL", "Security"), ("_sec_", "Security"),
        ("_nw_", "Network"), ("__nw_", "Network"),
        ("_gss_", "GSS"), ("_GSS", "GSS"), ("___gss", "GSS"),
        ("_NS", "Foundation"), ("_UI", "UIKit"),
        // Google Maps' geometry: ImageIO's CGImage{Source,Destination,Metadata} before the rest of CG.
        ("_CGImageSource", "ImageIO"), ("_CGImageDestination", "ImageIO"), ("_CGImageMetadata", "ImageIO"),
        ("_kCGImageSource", "ImageIO"), ("_kCGImageDestination", "ImageIO"), ("_kCGImageMetadata", "ImageIO"), ("_kCGImageProperty", "ImageIO"),
        ("_CG", "CoreGraphics"), ("_kCG", "CoreGraphics"),
        ("_CATransform3D", "QuartzCore"), ("_CACurrentMediaTime", "QuartzCore"),
        ("_CTRun", "CoreText"), ("_CTLine", "CoreText"), ("_CTFont", "CoreText"), ("_CTFrame", "CoreText"),
        ("_CTTypesetter", "CoreText"), ("_CTParagraphStyle", "CoreText"),
        ("_CLLocationCoordinate2D", "CoreLocation"), ("_kCLLocationCoordinate2DInvalid", "CoreLocation"),
    ];

    /// <summary>What to generate from.</summary>
    /// <param name="NativeInputs">Static libraries and objects whose undefined symbols apps import (runtime packs, third-party libraries).</param>
    /// <param name="PlatformAssemblies">Microsoft.iOS.dll of every workload version the stubs serve, newest first:
    /// symbols are the union; where versions disagree on a framework mapping the newest wins.</param>
    /// <param name="ZigLibSystem">zig's <c>lib/libc/darwin/libSystem.tbd</c>.</param>
    /// <param name="SdkVersion">The iOS SDK version the workload targets (zig records it in LC_BUILD_VERSION).</param>
    /// <param name="Platform">iOS (device and simulator; the default) or Mac Catalyst.</param>
    /// <param name="AppFrameworks">The frameworks the native inputs themselves are (FirebaseAnalytics,
    /// GoogleAppMeasurement): when one autolinks another (Firebase Analytics names GoogleAppMeasurement) it
    /// gets no stub, which the link would take in place of the app's own framework.</param>
    public sealed record Inputs(IReadOnlyList<string> NativeInputs, IReadOnlyList<string> PlatformAssemblies, string ZigLibSystem, string SdkVersion,
        StubPlatform? Platform = null, IReadOnlyCollection<string>? AppFrameworks = null);

    public sealed record Result(int Wanted, int Attributed, int Libraries, int Files, IReadOnlyList<string> Unattributed);

    /// <summary>The C++ runtime entry points compiled C++ (the generated registrar) calls implicitly.</summary>
    public static readonly string[] CxxRuntime =
    [
        "__Znwm", "__Znam", "__ZnwmRKSt9nothrow_t", "__ZnamRKSt9nothrow_t",
        "__ZnwmSt11align_val_t", "__ZnamSt11align_val_t", "__ZnwmSt11align_val_tRKSt9nothrow_t", "__ZnamSt11align_val_tRKSt9nothrow_t",
        "__ZdlPv", "__ZdaPv", "__ZdlPvm", "__ZdaPvm", "__ZdlPvRKSt9nothrow_t", "__ZdaPvRKSt9nothrow_t",
        "__ZdlPvSt11align_val_t", "__ZdaPvSt11align_val_t", "__ZdlPvmSt11align_val_t", "__ZdaPvmSt11align_val_t",
        "__ZSt7nothrow", "__ZSt9terminatev", "__ZSt15get_new_handlerv", "__ZSt15set_new_handlerPFvvE",
        "___cxa_allocate_exception", "___cxa_free_exception", "___cxa_throw", "___cxa_rethrow",
        "___cxa_begin_catch", "___cxa_end_catch", "___cxa_get_exception_ptr", "___cxa_current_exception_type",
        "___cxa_call_unexpected", "___dynamic_cast", "___cxa_pure_virtual", "___cxa_deleted_virtual", "___cxa_bad_cast", "___cxa_bad_typeid",
        "___cxa_guard_acquire", "___cxa_guard_release", "___cxa_guard_abort", "___cxa_demangle", "___gxx_personality_v0",
        "__ZTVN10__cxxabiv117__class_type_infoE", "__ZTVN10__cxxabiv120__si_class_type_infoE", "__ZTVN10__cxxabiv121__vmi_class_type_infoE",
        "__ZTVN10__cxxabiv119__pointer_type_infoE", "__ZTVN10__cxxabiv123__fundamental_type_infoE",
        "__ZTISt9exception", "__ZTISt9bad_alloc", "__ZTISt20bad_array_new_length", "__ZTVSt9bad_alloc",
        "__ZNSt9bad_allocC1Ev", "__ZNSt9bad_allocD1Ev", "__ZNSt9exceptionD2Ev", "__ZNKSt9exception4whatEv",
        "__ZNSt20bad_array_new_lengthC1Ev", "__ZNSt20bad_array_new_lengthD1Ev", "__ZTVSt20bad_array_new_length",
    ];

    /// <summary>
    /// CoreGraphics' geometry and affine transform functions and constants (CGGeometry.h,
    /// CGAffineTransform.h; CGRectMake, CGPointMake and CGSizeMake are inline): Objective-C
    /// libraries call these more than any other C API, and not every library that does is among
    /// the inputs (Telerik UI for MAUI's libTelerikUI.a is not on nuget.org).
    /// </summary>
    public static readonly string[] CoreGraphicsGeometry =
    [.. new[]
    {
        "AffineTransformMake", "AffineTransformMakeTranslation", "AffineTransformMakeScale", "AffineTransformMakeRotation",
        "AffineTransformIsIdentity", "AffineTransformTranslate", "AffineTransformScale", "AffineTransformRotate",
        "AffineTransformInvert", "AffineTransformConcat", "AffineTransformEqualToTransform", "AffineTransformIdentity",
        "PointApplyAffineTransform", "SizeApplyAffineTransform", "RectApplyAffineTransform",
        "RectGetMinX", "RectGetMidX", "RectGetMaxX", "RectGetMinY", "RectGetMidY", "RectGetMaxY", "RectGetWidth", "RectGetHeight",
        "RectEqualToRect", "RectStandardize", "RectIsEmpty", "RectIsNull", "RectIsInfinite", "RectInset", "RectIntegral",
        "RectUnion", "RectIntersection", "RectOffset", "RectDivide", "RectContainsPoint", "RectContainsRect", "RectIntersectsRect",
        "RectNull", "RectInfinite", "RectZero", "PointZero", "SizeZero", "PointEqualToPoint", "SizeEqualToSize",
        "RectMakeWithDictionaryRepresentation", "RectCreateDictionaryRepresentation", "PointMakeWithDictionaryRepresentation",
        "PointCreateDictionaryRepresentation", "SizeMakeWithDictionaryRepresentation", "SizeCreateDictionaryRepresentation",
    }.Select(n => "_CG" + n)];

    /// <summary>Writes the sysroot into <paramref name="output"/> (replacing its System/ and usr/).</summary>
    public static Result Generate(Inputs inputs, string output)
    {
        var wanted = new Dictionary<string, string?>(StringComparer.Ordinal); // symbol -> library the binding names
        void Want(string symbol, string? library)
        {
            if (!wanted.TryGetValue(symbol, out var existing) || existing is null)
                wanted[symbol] = library;
        }

        var objects = inputs.NativeInputs.SelectMany(MachoAutolink.ReadObjects).ToList();
        foreach (var s in External(objects))
            Want(s, null);
        foreach (var assembly in inputs.PlatformAssemblies)
            foreach (var b in BindingSymbols.Read(assembly))
                Want(b.Symbol, b.Library);
        foreach (var s in CxxRuntime)
            Want(s, LibCxx);
        foreach (var s in CoreGraphicsGeometry)
            Want(s, null);
        var zigLibSystem = Tbd.Parse(File.ReadAllText(inputs.ZigLibSystem))
            .SelectMany(l => l.Exports.Keys).Where(s => !s.StartsWith("$ld$", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        foreach (var s in zigLibSystem)
            Want(s, LibSystem);

        var platform = inputs.Platform ?? StubPlatform.Ios;
        var context = new Context(
            zigLibSystem,
            Autolinked(objects, "-l", "swift"),
            // Not the frameworks apps bring themselves: a stub must not stand in for one.
            Autolinked(objects, "-framework", "").Except(inputs.AppFrameworks ?? []).ToHashSet(StringComparer.Ordinal),
            inputs.PlatformAssemblies.SelectMany(BindingSymbols.FrameworkConstants).ToHashSet(StringComparer.Ordinal),
            NewestWins(inputs.PlatformAssemblies.Select(BindingSymbols.NamespaceLibraries)))
        { Platform = platform };

        var assigned = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal); // install name -> list key -> symbols
        var unattributed = new List<string>();
        foreach (var (symbol, named) in wanted.OrderBy(w => w.Key, StringComparer.Ordinal))
        {
            if (Attribute(symbol, named, context) is not { } library)
            {
                unattributed.Add(symbol);
                continue;
            }
            Add(assigned, library, ListKey(symbol), symbol);
        }

        foreach (var (library, previous, end) in LibraryMoves)
            foreach (int id in platform.PlatformIds)
                Add(assigned, library, "symbols", $"$ld$previous${previous}$${id}${platform.SwiftInOS}${end}$$");

        // Every library a link line may name gets a stub, even without symbols: the workload
        // passes -framework for each binding namespace an app uses, and -l for /usr/lib ones.
        foreach (var library in context.Frameworks.Concat(UsrLib.Values)
                     .Concat(context.SwiftOverlays.Select(o => SwiftOverlay(o["swift".Length..], platform)))
                     .Concat(HistoricalOverlays.Concat(platform.IosSupportOverlays).Select(m => SwiftOverlay(m, platform)))
                     .Concat(context.AutolinkFrameworks.Select(FrameworkPath)))
            assigned.TryAdd(library, new(StringComparer.Ordinal));

        foreach (var dir in new[] { "System", "usr" })
            if (Directory.Exists(Path.Combine(output, dir)))
                Directory.Delete(Path.Combine(output, dir), recursive: true);
        int files = 0;
        foreach (var (library, kinds) in assigned)
        {
            string text = Tbd.Write(library, platform.Targets, kinds.ToDictionary(k => k.Key, k => (IReadOnlyCollection<string>)k.Value), compatibilityVersion: "0.0.0");
            foreach (var rel in StubPaths(library))
            {
                string path = Path.Combine(output, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                files++;
            }
        }
        File.WriteAllText(Path.Combine(output, "SDKSettings.json"),
            $"{{\n  \"Version\": \"{inputs.SdkVersion}\",\n  \"MinimalDisplayName\": \"{inputs.SdkVersion}\"\n}}\n");

        int attributed = assigned.Values.Sum(k => k.Values.Sum(v => v.Count(s => !s.StartsWith("$ld$", StringComparison.Ordinal))));
        return new Result(wanted.Count, attributed, assigned.Count(a => a.Value.Count > 0), files, unattributed);
    }

    static Dictionary<string, string> NewestWins(IEnumerable<Dictionary<string, string>> newestFirst)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var map in newestFirst)
            foreach (var (k, v) in map)
                result.TryAdd(k, v);
        return result;
    }

    /// <summary>Everything the attribution rules look at besides the symbol.</summary>
    public sealed record Context(
        IReadOnlySet<string> ZigLibSystem,
        IReadOnlySet<string> SwiftOverlays,       // "swiftFoundation" for every -lswiftFoundation the inputs autolink
        IReadOnlySet<string> AutolinkFrameworks,  // "StoreKit" for every -framework StoreKit they autolink
        IReadOnlySet<string> Frameworks,          // Microsoft.iOS ObjCRuntime.Constants framework paths
        IReadOnlyDictionary<string, string> NamespaceLibraries)
    {
        public StubPlatform Platform { get; init; } = StubPlatform.Ios;
    }

    /// <summary>The library a symbol is attributed to, or null when no rule applies (symbols the app defines itself).</summary>
    public static string? Attribute(string symbol, string? namedLibrary, Context context)
    {
        string s = symbol;
        // Linker-synthesized: selector stubs, section bounds.
        if (s.StartsWith("_objc_msgSend$", StringComparison.Ordinal) || s.StartsWith("section$", StringComparison.Ordinal) || s.StartsWith("segment$", StringComparison.Ordinal))
            return null;
        if (s.StartsWith("__ZN9libunwind", StringComparison.Ordinal))
            return LibSystem;
        // C++ runtime: Itanium-mangled names and the __cxa ABI (libc++ / libc++abi). __cxa_atexit is libSystem's.
        if (s.StartsWith("__Z", StringComparison.Ordinal) || s.StartsWith("___cxa_", StringComparison.Ordinal) || s is "___gxx_personality_v0" or "___dynamic_cast")
            return s is "___cxa_atexit" or "___cxa_thread_atexit" or "___cxa_finalize" ? LibSystem : LibCxx;
        if (SwiftLibrary(s, context) is { } swift)
            return swift;
        // objc4 defines NSObject; zig's libSystem list beats a binding's approximate library name
        // for C functions (the bindings P/Invoke _Block_copy "from" libobjc).
        if (s is "_OBJC_CLASS_$_NSObject" or "_OBJC_METACLASS_$_NSObject")
            return LibObjc;
        if (context.ZigLibSystem.Contains(s))
            return LibSystem;
        if (namedLibrary is not null)
            return Normalize(namedLibrary, context);
        // objc4's public runtime API.
        if (Regex.IsMatch(s, @"^_(objc_|class_|object_|sel_|method_|ivar_|property_|protocol_|imp_)") || s is "__objc_empty_cache" or "___objc_personality_v0")
            return LibObjc;
        // zlib's and ICU's public C APIs.
        if (Regex.IsMatch(s, @"^_(crc32|adler32|deflate|inflate|compress|uncompress|gz|zlibVersion|zError|get_crc_table)"))
            return "/usr/lib/libz.1.dylib";
        if (Regex.IsMatch(s, @"^_u[a-z0-9]*_[a-zA-Z]"))
            return "/usr/lib/libicucore.A.dylib";
        // SQLite's public C API (sqlite3.h): the SDK's libsqlite3, which libraries ask for with
        // -lsqlite3 (Google App Measurement). An app that also links its own SQLite archive keeps
        // binding to that: a loaded archive member wins over a library.
        if (s.StartsWith("_sqlite3_", StringComparison.Ordinal))
            return "/usr/lib/libsqlite3.dylib";
        // What Objective-C literals compile to (@YES and @NO, empty @[] and @{}): CoreFoundation's.
        if (s is "___kCFBooleanTrue" or "___kCFBooleanFalse" or "___NSArray0__struct" or "___NSDictionary0__struct" or "___NSArray0__" or "___NSDictionary0__")
            return FrameworkPath("CoreFoundation");
        // @catch (id): the catch-all exception type objc4 defines.
        if (s == "_OBJC_EHTYPE_id")
            return LibObjc;
        // The empty-collection singletons Swift code (Google Maps') refers to by C name.
        if (s is "__swiftEmptyArrayStorage" or "__swiftEmptyDictionarySingleton" or "__swiftEmptySetSingleton")
            return "/usr/lib/swift/libswiftCore.dylib";
        // OpenGL ES (Google Maps' renderer): Khronos' gl* entry points, in Apple's OpenGLES framework.
        if (Regex.IsMatch(s, @"^_gl[A-Z]"))
            return FrameworkPath("OpenGLES");
        // NS names that aren't Foundation's: NSException's names are CoreFoundation's (Foundation
        // re-exports it), the merge policies CoreData's (nothing re-exports CoreData).
        if (s is "_NSGenericException" or "_NSRangeException" or "_NSInvalidArgumentException" or "_NSInternalInconsistencyException" or "_NSMallocException")
            return FrameworkPath("CoreFoundation");
        if (s.StartsWith("_NS", StringComparison.Ordinal) && s.EndsWith("MergePolicy", StringComparison.Ordinal))
            return FrameworkPath("CoreData");
        foreach (var (prefix, framework) in CPrefixes)
            if (s.StartsWith(prefix, StringComparison.Ordinal))
                return FrameworkPath(framework);
        if (s == "_OBJC_EHTYPE_$_NSException")
            return FrameworkPath("CoreFoundation");
        return null;
    }

    /// <summary>The library for a Swift symbol, from the module its mangled name encodes; null if not Swift.</summary>
    static string? SwiftLibrary(string s, Context context)
    {
        const string forceLoad = "__swift_FORCE_LOAD_$_";
        if (s.StartsWith(forceLoad, StringComparison.Ordinal))
        {
            string lib = s[forceLoad.Length..];
            // Toolchain-only static libraries; the link step supplies placeholders.
            if (lib.StartsWith("swiftCompatibility", StringComparison.Ordinal))
                return null;
            return lib.StartsWith("swift", StringComparison.Ordinal) ? SwiftOverlay(lib["swift".Length..], context.Platform) : $"/usr/lib/swift/lib{lib}.dylib";
        }
        if (s.StartsWith("_swift_", StringComparison.Ordinal) || s.StartsWith("__swift_", StringComparison.Ordinal))
            return "/usr/lib/swift/libswiftCore.dylib";
        if (!s.StartsWith("_$s", StringComparison.Ordinal))
            return null;
        if (SwiftModule(s) is { } module)
        {
            if (module == "main")
                return null; // the app's own Swift code
            if (HistoricalOverlays.Contains(module) || context.Platform.IosSupportOverlays.Contains(module))
                return SwiftOverlay(module, context.Platform);
            if (module == "_Concurrency")
                return "/usr/lib/swift/libswift_Concurrency.dylib";
            if (context.SwiftOverlays.Contains("swift" + module))
                return SwiftOverlay(module, context.Platform);
            if (context.AutolinkFrameworks.Contains(module))
                return FrameworkPath(module);
            // Not a module any input links: a standard-library entity (associated types such as RawValue).
        }
        return "/usr/lib/swift/libswiftCore.dylib";
    }

    // The module a mangled Swift name's entity belongs to (Swift's docs/ABI/Mangling.rst), or null
    // when the name doesn't start with one (standard-library substitutions).
    static string? SwiftModule(string s)
    {
        int pos = "_$s".Length;
        // An associated type descriptor, <associated type><protocol>Tl, is the protocol's: Body of
        // SwiftUI.ViewModifier is $s4Body7SwiftUI12ViewModifierPTl (RawValue of the standard
        // library's RawRepresentable, $s8RawValueSYTl, names no module).
        if (s.EndsWith("Tl", StringComparison.Ordinal) && Identifier(s, ref pos) is not null)
            return Identifier(s, ref pos);
        // An extension of a standard-library type, <type><module>E, is the extending module's:
        // Dictionary's Foundation bridging is $sSD10FoundationE19_bridgeToObjectiveC...
        // (So is the imported Objective-C module, below.)
        if (pos + 2 < s.Length && s[pos] == 'S' && s[pos + 1] != 'o' && char.IsAsciiLetter(s[pos + 1]) && char.IsAsciiDigit(s[pos + 2]))
        {
            int after = pos + 2;
            if (Identifier(s, ref after) is { } extending && after < s.Length && s[after] == 'E')
                return extending;
            return null;
        }
        // $s<len><Module>..., or $sSo<len><ObjCType><kind><len><Module>... for extensions of imported types.
        var m = Regex.Match(s, @"^_\$s(?:So\d+[A-Za-z_][A-Za-z0-9_]*?[CVO](?=\d))?(\d+)([A-Za-z_][A-Za-z0-9_]*)");
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) && n <= m.Groups[2].Value.Length ? m.Groups[2].Value[..n] : null;
    }

    // A mangled identifier, <length><text>, at pos; null (pos unchanged) if there isn't one.
    static string? Identifier(string s, ref int pos)
    {
        int digits = pos;
        while (digits < s.Length && char.IsAsciiDigit(s[digits]))
            digits++;
        if (digits == pos || !int.TryParse(s.AsSpan(pos, digits - pos), out int length) || length == 0 || digits + length > s.Length)
            return null;
        pos = digits + length;
        return s.Substring(digits, length);
    }

    // A binding's library name -> the install name to stub it in.
    static string Normalize(string named, Context context)
    {
        if (UsrLib.TryGetValue(Path.GetFileName(named), out var usrLib))
            return usrLib;
        // Sub-frameworks bind through their umbrella (vImage -> Accelerate), as -framework Accelerate does.
        var sub = Regex.Match(named, @"^(/System/Library/Frameworks/([^/]+)\.framework)/Frameworks/");
        if (sub.Success)
            named = $"{sub.Groups[1].Value}/{sub.Groups[2].Value}";
        var fw = Regex.Match(named, @"^/System/Library/Frameworks/([^/]+)\.framework/");
        bool known = context.Frameworks.Any(f => string.Equals(f, named, StringComparison.Ordinal));
        // A path derived from a namespace: the namespace's own library (AudioUnit -> AudioToolbox).
        if (fw.Success && !known && context.NamespaceLibraries.TryGetValue(fw.Groups[1].Value, out var nsLib))
            named = nsLib;
        // Microsoft's casing (CoreMidi -> CoreMIDI).
        return context.Frameworks.FirstOrDefault(f => string.Equals(f, named, StringComparison.OrdinalIgnoreCase)) ?? named;
    }

    /// <summary>The stub files for an install name: <c>X.framework/X.tbd</c>, or a dylib's linker names.</summary>
    public static IEnumerable<string> StubPaths(string installName)
    {
        if (installName.StartsWith("/System/Library/Frameworks/", StringComparison.Ordinal))
        {
            yield return Path.ChangeExtension(installName.TrimStart('/'), ".tbd");
            yield break;
        }
        // Install names are POSIX paths on every host, so split on '/' rather than with Path.
        int slash = installName.LastIndexOf('/');
        string dir = installName[..slash].TrimStart('/');
        string file = installName[(slash + 1)..];                              // libz.1.dylib
        yield return $"{dir}/{Path.ChangeExtension(file, ".tbd")}";            // libz.1.tbd
        string stem = Regex.Replace(file, @"(\.[A-Z0-9]+)*\.dylib$", "");      // libz
        if (stem + ".dylib" != file)
            yield return $"{dir}/{stem}.tbd";                                  // libz.tbd, for -lz
        if (installName == LibSystem)
            foreach (var alias in LibSystemAliases)
                yield return $"{dir}/{alias}.tbd";
    }

    static string FrameworkPath(string name) => $"/System/Library/Frameworks/{name}.framework/{name}";

    static bool IsObjCClass(string symbol) =>
        symbol.StartsWith("_OBJC_CLASS_$_", StringComparison.Ordinal) || symbol.StartsWith("_OBJC_METACLASS_$_", StringComparison.Ordinal);

    static string ListKey(string symbol) =>
        IsObjCClass(symbol) ? "objc-classes" : symbol.StartsWith("_OBJC_EHTYPE_$_", StringComparison.Ordinal) ? "objc-eh-types" : "symbols";

    static void Add(Dictionary<string, Dictionary<string, HashSet<string>>> assigned, string library, string key, string symbol)
    {
        if (!assigned.TryGetValue(library, out var kinds))
            assigned[library] = kinds = new(StringComparer.Ordinal);
        if (!kinds.TryGetValue(key, out var set))
            kinds[key] = set = new(StringComparer.Ordinal);
        set.Add(symbol);
    }

    // Undefined symbols of a set of objects that the set doesn't define itself.
    static HashSet<string> External(List<MachoAutolink.ObjectSymbols> objects)
    {
        var undefined = objects.SelectMany(o => o.Undefined).ToHashSet(StringComparer.Ordinal);
        undefined.ExceptWith(objects.SelectMany(o => o.Defined));
        return undefined;
    }

    // "-lswiftFoundation" -> "swiftFoundation"; "-framework StoreKit" -> "StoreKit".
    static HashSet<string> Autolinked(List<MachoAutolink.ObjectSymbols> objects, string flag, string prefix)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in objects.SelectMany(o => o.LinkerOptions))
        {
            if (flag == "-l" && option is [var l] && l.StartsWith("-l" + prefix, StringComparison.Ordinal) && !l.StartsWith("-lswiftCompatibility", StringComparison.Ordinal))
                result.Add(l[2..]);
            else if (flag == "-framework" && option is ["-framework" or "-weak_framework", var fw])
                result.Add(fw);
        }
        return result;
    }
}
