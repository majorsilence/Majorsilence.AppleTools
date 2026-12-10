using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// The iOS stub sysroot is generated from open-source inputs only (IosStubs). Validated end to
// end on MAUI (device and simulator) and Avalonia (simulator): the same dylibs as Apple's own
// link, every binding either identical or through a library that re-exports the same symbol,
// and both apps run. These pin the attribution rules.
public class IosStubsTests
{
    static readonly IosStubs.Context Context = new(
        ZigLibSystem: new HashSet<string> { "_malloc", "__Block_copy", "_cos" },
        SwiftOverlays: new HashSet<string> { "swiftFoundation", "swiftDispatch" },
        AutolinkFrameworks: new HashSet<string> { "StoreKit", "UIKit" },
        Frameworks: new HashSet<string>
        {
            "/System/Library/Frameworks/UIKit.framework/UIKit",
            "/System/Library/Frameworks/CoreMIDI.framework/CoreMIDI",
            "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox",
            "/System/Library/Frameworks/Accelerate.framework/Accelerate",
        },
        NamespaceLibraries: new Dictionary<string, string> { ["AudioUnit"] = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox" });

    static string? Attribute(string symbol, string? named = null) => IosStubs.Attribute(symbol, named, Context);

    [Test]
    public async Task FunctionsGoToTheLibraryTheBindingNames()
    {
        await Assert.That(Attribute("_UIApplicationMain", "/System/Library/Frameworks/UIKit.framework/UIKit"))
            .IsEqualTo("/System/Library/Frameworks/UIKit.framework/UIKit");
    }

    [Test]
    public async Task ZigsLibSystemListBeatsABindingsApproximateLibrary()
    {
        // The bindings P/Invoke _Block_copy "from" libobjc; it is libSystem's.
        await Assert.That(Attribute("__Block_copy", "/usr/lib/libobjc.dylib")).IsEqualTo(IosStubs.LibSystem);
        await Assert.That(Attribute("_cos")).IsEqualTo(IosStubs.LibSystem);
    }

    [Test]
    public async Task BindingLibraryNamesAreNormalized()
    {
        // Install names, Microsoft's casing, umbrellas for sub-frameworks, a namespace's own library.
        await Assert.That(Attribute("_objc_foo", "/usr/lib/libobjc.dylib")).IsEqualTo(IosStubs.LibObjc);
        await Assert.That(Attribute("_MIDIThing", "/System/Library/Frameworks/CoreMidi.framework/CoreMidi"))
            .IsEqualTo("/System/Library/Frameworks/CoreMIDI.framework/CoreMIDI");
        await Assert.That(Attribute("_vImageBox", "/System/Library/Frameworks/Accelerate.framework/Frameworks/vImage.framework/vImage"))
            .IsEqualTo("/System/Library/Frameworks/Accelerate.framework/Accelerate");
        await Assert.That(Attribute("_OBJC_CLASS_$_AUAudioUnit", "/System/Library/Frameworks/AudioUnit.framework/AudioUnit"))
            .IsEqualTo("/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox");
    }

    [Test]
    public async Task OpenSourceRuntimeLibrariesByTheirApiNames()
    {
        await Assert.That(Attribute("__Znwm")).IsEqualTo(IosStubs.LibCxx);
        await Assert.That(Attribute("___cxa_throw")).IsEqualTo(IosStubs.LibCxx);
        await Assert.That(Attribute("___cxa_atexit")).IsEqualTo(IosStubs.LibSystem);
        await Assert.That(Attribute("__ZN9libunwind25findDynamicUnwindSections")).IsEqualTo(IosStubs.LibSystem);
        await Assert.That(Attribute("_objc_retain")).IsEqualTo(IosStubs.LibObjc);
        await Assert.That(Attribute("_OBJC_CLASS_$_NSObject", "/System/Library/Frameworks/Foundation.framework/Foundation")).IsEqualTo(IosStubs.LibObjc);
        await Assert.That(Attribute("_deflateInit2_")).IsEqualTo("/usr/lib/libz.1.dylib");
        await Assert.That(Attribute("_uidna_openUTS46")).IsEqualTo("/usr/lib/libicucore.A.dylib");
        await Assert.That(Attribute("_SecRandomCopyBytes")).IsEqualTo("/System/Library/Frameworks/Security.framework/Security");
        await Assert.That(Attribute("_CFHTTPMessageCreateRequest")).IsEqualTo("/System/Library/Frameworks/CFNetwork.framework/CFNetwork");
        await Assert.That(Attribute("_sqlite3_prepare_v2")).IsEqualTo("/usr/lib/libsqlite3.dylib");
        await Assert.That(Attribute("_CGAffineTransformConcat")).IsEqualTo("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics");
        await Assert.That(Attribute("_CGImageSourceCreateWithData")).IsEqualTo("/System/Library/Frameworks/ImageIO.framework/ImageIO");
        await Assert.That(Attribute("_NSOverwriteMergePolicy")).IsEqualTo("/System/Library/Frameworks/CoreData.framework/CoreData");
        await Assert.That(Attribute("_NSInvalidArgumentException")).IsEqualTo("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        await Assert.That(Attribute("_NSStringFromSelector")).IsEqualTo("/System/Library/Frameworks/Foundation.framework/Foundation");
        await Assert.That(Attribute("_glDrawElements")).IsEqualTo("/System/Library/Frameworks/OpenGLES.framework/OpenGLES");
        await Assert.That(Attribute("_glob")).IsNotEqualTo("/System/Library/Frameworks/OpenGLES.framework/OpenGLES");
        await Assert.That(Attribute("_OBJC_EHTYPE_id")).IsEqualTo(IosStubs.LibObjc);
        await Assert.That(Attribute("___dynamic_cast")).IsEqualTo(IosStubs.LibCxx);
        await Assert.That(Attribute("___NSDictionary0__")).IsEqualTo("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        await Assert.That(Attribute("__swiftEmptyArrayStorage")).IsEqualTo("/usr/lib/swift/libswiftCore.dylib");
        await Assert.That(Attribute("_CTRunGetPositionsPtr")).IsEqualTo("/System/Library/Frameworks/CoreText.framework/CoreText");
        await Assert.That(Attribute("_CATransform3DIdentity")).IsEqualTo("/System/Library/Frameworks/QuartzCore.framework/QuartzCore");
        await Assert.That(Attribute("_kCLLocationCoordinate2DInvalid")).IsEqualTo("/System/Library/Frameworks/CoreLocation.framework/CoreLocation");
        await Assert.That(Attribute("___kCFBooleanTrue")).IsEqualTo("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        await Assert.That(Attribute("___NSArray0__struct")).IsEqualTo("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
    }

    [Test]
    public async Task SwiftSymbolsGoByTheirModuleAndWhatTheInputsAutolink()
    {
        // An overlay library the inputs autolink...
        await Assert.That(Attribute("_$s10Foundation21NSKeyValueObservationCMn")).IsEqualTo("/usr/lib/swift/libswiftFoundation.dylib");
        // ...an extension of an imported Objective-C type, in the Foundation overlay...
        await Assert.That(Attribute("_$sSo8NSObjectC10Foundation27_KeyValueCodingAndObservingACWP")).IsEqualTo("/usr/lib/swift/libswiftFoundation.dylib");
        // ...Swift API that lives in the framework itself...
        await Assert.That(Attribute("_$s8StoreKit03AppA0O13requestReview")).IsEqualTo("/System/Library/Frameworks/StoreKit.framework/StoreKit");
        // ...a historical Darwin overlay, even when its code has since moved (CGFloat now lives in the
        // CoreFoundation overlay; libswiftCoreGraphics still provides it, as Apple's own links show)...
        await Assert.That(Attribute("_$s12CoreGraphics7CGFloatVMn")).IsEqualTo("/usr/lib/swift/libswiftCoreGraphics.dylib");
        // ...and the standard library.
        await Assert.That(Attribute("_$sSHMp")).IsEqualTo("/usr/lib/swift/libswiftCore.dylib");
        await Assert.That(Attribute("_$s8RawValueSYTl")).IsEqualTo("/usr/lib/swift/libswiftCore.dylib");
        // An associated type descriptor is its protocol's, not a module named after the type...
        await Assert.That(Attribute("_$s4Body8StoreKit12ViewModifierPTl")).IsEqualTo("/System/Library/Frameworks/StoreKit.framework/StoreKit");
        // ...and an extension of a standard-library type is the extending module's.
        await Assert.That(Attribute("_$sSD10FoundationE19_bridgeToObjectiveCSo12NSDictionaryCyF")).IsEqualTo("/usr/lib/swift/libswiftFoundation.dylib");
        await Assert.That(Attribute("_$sSH13_rawHashValue4seedS2i_tFTq")).IsEqualTo("/usr/lib/swift/libswiftCore.dylib");
        await Assert.That(Attribute("_swift_retain")).IsEqualTo("/usr/lib/swift/libswiftCore.dylib");
        await Assert.That(Attribute("__swift_FORCE_LOAD_$_swiftDispatch")).IsEqualTo("/usr/lib/swift/libswiftDispatch.dylib");
    }

    [Test]
    public async Task AppDefinedToolchainOnlyAndLinkerSynthesizedSymbolsAreNotStubbed()
    {
        await Assert.That(Attribute("__swift_FORCE_LOAD_$_swiftCompatibility56")).IsNull();
        await Assert.That(Attribute("_$s4main21XamarinSwiftFunctionsCMa")).IsNull();
        await Assert.That(Attribute("_objc_msgSend$copy")).IsNull();
        await Assert.That(Attribute("section$start$__DATA$__modules")).IsNull();
        await Assert.That(Attribute("_RhpNewFast")).IsNull();
    }

    [Test]
    public async Task SwiftsDarwinSplitLibrariesBindAsLibswiftDarwinBeforeIos18()
    {
        // As the SDK's stubs: Swift code autolinks -lswift_errno and the other modules split out
        // of Darwin in iOS 18, which an app targeting iOS 15 must load as libswiftDarwin.
        string swift = Path.Combine(TestPaths.RepoRoot, "src", "sysroot", "usr", "lib", "swift");
        foreach (var module in new[] { "_Builtin_float", "_errno", "_math", "_signal", "_stdio", "_time", "sys_time", "unistd" })
        {
            string stub = File.ReadAllText(Path.Combine(swift, $"libswift{module}.tbd"));
            await Assert.That(stub).Contains("$ld$previous$/usr/lib/swift/libswiftDarwin.dylib$$2$12.2$18.0$$");
            await Assert.That(stub).Contains("$ld$previous$/usr/lib/swift/libswiftDarwin.dylib$$7$12.2$18.0$$");
        }
    }

    [Test]
    public async Task StubFilesCoverEveryLinkerName()
    {
        await Assert.That(IosStubs.StubPaths("/usr/lib/libz.1.dylib")).IsEquivalentTo(new[] { "usr/lib/libz.1.tbd", "usr/lib/libz.tbd" });
        await Assert.That(IosStubs.StubPaths("/System/Library/Frameworks/UIKit.framework/UIKit"))
            .IsEquivalentTo(new[] { "System/Library/Frameworks/UIKit.framework/UIKit.tbd" });
        // -lm, -ldl ... are libSystem.
        var libSystem = IosStubs.StubPaths(IosStubs.LibSystem).ToList();
        await Assert.That(libSystem).Contains("usr/lib/libSystem.tbd");
        await Assert.That(libSystem).Contains("usr/lib/libm.tbd");
        await Assert.That(libSystem).Contains("usr/lib/libdl.tbd");
    }

    [Test]
    public async Task FlatLookupIsOnlyForUndefinedObjectiveCClasses()
    {
        const string classesOnly = """
            error: undefined symbol: _OBJC_CLASS_$_NSLayoutConstraint
                note: referenced by obj/registrar.o:_main
            error: undefined symbol: _OBJC_METACLASS_$_UIView
            """;
        const string realMissing = """
            error: undefined symbol: _OBJC_CLASS_$_UIView
            error: undefined symbol: _SomeFunction
            """;
        await Assert.That(ClangToZig.OnlyObjCClassesUndefined(classesOnly)).IsTrue();
        await Assert.That(ClangToZig.UndefinedObjCClasses(classesOnly + "\n" + classesOnly).Count).IsEqualTo(ClangToZig.UndefinedObjCClasses(classesOnly).Count);
        await Assert.That(ClangToZig.UndefinedObjCClasses(classesOnly).Count).IsGreaterThan(0);
        await Assert.That(ClangToZig.OnlyObjCClassesUndefined(realMissing)).IsFalse();
        await Assert.That(ClangToZig.OnlyObjCClassesUndefined("error: unable to find framework 'Foo'")).IsFalse();
        await Assert.That(ClangToZig.OnlyObjCClassesUndefined("")).IsFalse();
    }
}
