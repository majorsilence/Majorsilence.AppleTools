using System.Buffers.Binary;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// Mac Catalyst. Checked on a Mac against Xcode 27: IBTest built for Catalyst by these tools (with
// the macOS SDK's headers and libraries) runs and passes its storyboard and asset catalog
// self-tests, and the app and its share extension signed here are byte-identical to Apple's
// codesign output.
public class CatalystTests
{
    const string Sdk = "/X/Platforms/MacOSX.platform/Developer/SDKs/MacOSX27.0.sdk";

    [Test]
    [Arguments("arm64-apple-ios17.0-macabi", "arm64", "17.0", false, true)]
    [Arguments("x86_64-apple-ios17.2-macabi", "x86_64", "17.2", false, true)]
    [Arguments("arm64-apple-ios15.0-simulator", "arm64", "15.0", true, false)]
    [Arguments("arm64-apple-ios15.0", "arm64", "15.0", false, false)]
    public async Task TriplesParse(string triple, string arch, string min, bool simulator, bool catalyst)
    {
        await Assert.That(ClangToZig.ParseTriple(triple)).IsEqualTo((arch, min, simulator, catalyst));
    }

    [Test]
    public async Task OtherTriplesAreRejected()
    {
        await Assert.That(() => ClangToZig.ParseTriple("arm64-apple-macos14.0")).Throws<AppleToolException>();
    }

    [Test]
    public async Task CatalystCompilesSearchIosSupportFirst()
    {
        var inv = ClangToZig.Translate("clang++", [
            "-g", "-target", "arm64-apple-ios17.0-macabi",
            "-isystem", $"{Sdk}/System/iOSSupport/usr/include",
            "-iframework", $"{Sdk}/System/iOSSupport/System/Library/Frameworks",
            "-isysroot", Sdk, "-c", "registrar.mm", "-o", "registrar.o"]);

        await Assert.That(inv.Args[0]).IsEqualTo("--target=aarch64-maccatalyst.17.0");
        // iOSSupport ahead of the macOS frameworks, and never as -iframework: clang would keep it
        // only as a system directory, searched after every -F one.
        int iosSupport = inv.Args.ToList().IndexOf($"-F{Sdk}/System/iOSSupport/System/Library/Frameworks");
        int macos = inv.Args.ToList().IndexOf($"-F{Sdk}/System/Library/Frameworks");
        await Assert.That(iosSupport).IsGreaterThanOrEqualTo(0);
        await Assert.That(iosSupport).IsLessThan(macos);
        await Assert.That(inv.Args).DoesNotContain("-iframework");
    }

    static readonly IosStubs.Context CatalystContext = new(
        ZigLibSystem: new HashSet<string>(),
        SwiftOverlays: new HashSet<string> { "swiftUIKit", "swiftFoundation" },
        AutolinkFrameworks: new HashSet<string>(),
        Frameworks: new HashSet<string> { "/System/Library/Frameworks/UIKit.framework/UIKit" },
        NamespaceLibraries: new Dictionary<string, string>())
    { Platform = StubPlatform.MacCatalyst };

    [Test]
    public async Task CatalystSwiftOverlaysOfIosFrameworksAreInIosSupport()
    {
        await Assert.That(IosStubs.Attribute("_$s5UIKit17UIApplicationMainys5Int32VAD_SpySpys4Int8VGGSgSSSgAJtF", null, CatalystContext))
            .IsEqualTo("/System/iOSSupport/usr/lib/swift/libswiftUIKit.dylib");
        await Assert.That(IosStubs.Attribute("__swift_FORCE_LOAD_$_swiftUIKit", null, CatalystContext))
            .IsEqualTo("/System/iOSSupport/usr/lib/swift/libswiftUIKit.dylib");
        // macOS's own overlays, and frameworks by the bindings' (unversioned) install names.
        await Assert.That(IosStubs.Attribute("_$s10Foundation4DataVMn", null, CatalystContext)).IsEqualTo("/usr/lib/swift/libswiftFoundation.dylib");
        await Assert.That(IosStubs.Attribute("_UIApplicationMain", "/System/Library/Frameworks/UIKit.framework/UIKit", CatalystContext))
            .IsEqualTo("/System/Library/Frameworks/UIKit.framework/UIKit");
        await Assert.That(IosStubs.StubPaths("/System/iOSSupport/usr/lib/swift/libswiftUIKit.dylib"))
            .IsEquivalentTo(["System/iOSSupport/usr/lib/swift/libswiftUIKit.tbd"]);
    }

    [Test]
    public async Task CatalystStubsDeclareCatalystTargetsAndItsSwiftRange()
    {
        string root = Path.Combine(TestPaths.RepoRoot, "src", "sysroot-maccatalyst");
        string uikit = File.ReadAllText(Path.Combine(root, "System", "Library", "Frameworks", "UIKit.framework", "UIKit.tbd"));
        await Assert.That(uikit).Contains("targets:         [ arm64-maccatalyst, x86_64-maccatalyst ]");
        await Assert.That(Tbd.Parse(uikit)[0].InstallName).IsEqualTo("/System/Library/Frameworks/UIKit.framework/UIKit");
        await Assert.That(File.Exists(Path.Combine(root, "System", "iOSSupport", "usr", "lib", "swift", "libswiftUIKit.tbd"))).IsTrue();
        // As the SDK's libswift_Builtin_float: part of libswiftDarwin before Mac Catalyst 18.
        await Assert.That(File.ReadAllText(Path.Combine(root, "usr", "lib", "swift", "libswift_Builtin_float.tbd")))
            .Contains("$ld$previous$/usr/lib/swift/libswiftDarwin.dylib$$6$13.1$18.0$$");
    }

    [Test]
    public async Task CatalystStubLinksWriteCatalystTargetsAndApplyItsDirectives()
    {
        string root = Directory.CreateTempSubdirectory("appletools-catsysroot-").FullName;
        string linkRoot = Path.Combine(Path.GetTempPath(), "appletools-catlink-" + Guid.NewGuid().ToString("N"));
        try
        {
            string lib = Path.Combine(root, "usr", "lib", "swift");
            Directory.CreateDirectory(lib);
            File.WriteAllText(Path.Combine(lib, "libswift_Builtin_float.tbd"), Tbd.Write("/usr/lib/swift/libswift_Builtin_float.dylib", StubPlatform.MacCatalyst.Targets,
                new Dictionary<string, IReadOnlyCollection<string>> { ["symbols"] = ["_f", "$ld$previous$/usr/lib/swift/libswiftDarwin.dylib$$6$13.1$18.0$$"] },
                compatibilityVersion: "0.0.0"));
            var args = StubLink.Prepare(["--target=aarch64-maccatalyst.17.0", $"-L{lib}", "-lswift_Builtin_float", "main.o"], root, linkRoot);

            var stub = File.ReadAllText(Path.Combine(linkRoot, "usr", "lib", "swift", "libswift_Builtin_float.tbd"));
            await Assert.That(stub).Contains("arm64-maccatalyst");
            await Assert.That(stub).DoesNotContain("-ios");
            // Catalyst 17 is inside the moved range: the library binds as libswiftDarwin.
            await Assert.That(Tbd.Parse(stub)[0].InstallName).IsEqualTo("/usr/lib/swift/libswiftDarwin.dylib");
            // The search path as given, pointed at the per-link copy (host separators: Path.Combine above).
            await Assert.That(args).Contains("-L" + Path.Combine(linkRoot, "usr", "lib", "swift"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            if (Directory.Exists(linkRoot))
                Directory.Delete(linkRoot, recursive: true);
        }
    }

    [Test]
    public async Task CatalystStubLinksSearchIosSupportSwiftFirst()
    {
        var inv = ClangToZig.Translate("clang++", ["-target", "arm64-apple-ios17.0-macabi", "-isysroot", Sdk, "main.o", "-o", "IBTest"],
            stubs: new LinkStubs("/stubs", "/X"));
        var args = inv.Args.ToList();
        await Assert.That(args.IndexOf("-L/stubs/System/iOSSupport/usr/lib/swift")).IsGreaterThanOrEqualTo(0);
        await Assert.That(args.IndexOf("-L/stubs/System/iOSSupport/usr/lib/swift")).IsLessThan(args.IndexOf("-L/stubs/usr/lib/swift"));
        await Assert.That(ClangToZig.BackDeploymentWarnings(["swiftCompatibility56"], "--target=aarch64-maccatalyst.17.0")).IsEmpty();
        await Assert.That(ClangToZig.BackDeploymentWarnings(["swiftCompatibility56"], "--target=aarch64-maccatalyst.15.0").Single()).Contains("before 15.4");
    }

    [Test]
    public async Task CatalystLinksSearchIosSupportLibraries()
    {
        var inv = ClangToZig.Translate("clang++", [
            "-target", "arm64-apple-ios17.0-macabi", "-isysroot", Sdk,
            "-iframework", $"{Sdk}/System/iOSSupport/System/Library/Frameworks",
            "-L" + $"{Sdk}/System/iOSSupport/usr/lib", "-framework", "UIKit", "main.o", "-o", "IBTest"]);

        await Assert.That(inv.Args[0]).IsEqualTo("--target=aarch64-maccatalyst.17.0");
        await Assert.That(inv.Args).Contains($"-F{Sdk}/System/iOSSupport/System/Library/Frameworks");
        await Assert.That(inv.Args).Contains($"-L{Sdk}/System/iOSSupport/usr/lib");
    }

    [Test]
    public async Task IcnsHoldsEverySize()
    {
        var png = Png.FromRgba(4, 4, new byte[4 * 4 * 4]);
        var icns = Icns.Read(Icns.Create(png));
        await Assert.That(icns.Select(e => e.Type).ToArray()).IsEquivalentTo(new[] { "icp4", "ic11", "icp5", "ic12", "ic07", "ic13", "ic08", "ic14", "ic09", "ic10" });
        await Assert.That(icns.Single(e => e.Type == "ic10").Width).IsEqualTo(1024);
        await Assert.That(icns.Single(e => e.Type == "icp4").Width).IsEqualTo(16);
    }

    [Test]
    public async Task MacSdkIsFoundForCatalyst()
    {
        string dev = Directory.CreateTempSubdirectory("catalyst-sdk-").FullName;
        Directory.CreateDirectory(Path.Combine(dev, "Platforms", "MacOSX.platform", "Developer", "SDKs", "MacOSX27.0.sdk"));
        await Assert.That(AppleSdk.SdkPath(dev, "macosx")).EndsWith("MacOSX27.0.sdk");
        await Assert.That(AppleSdk.PlatformName("macosx")).IsEqualTo("MacOSX");
    }

    [Test]
    public async Task MacBundlesSealNestedCodeByHash()
    {
        // A Mac-layout app with a resource, a loose file and a signed nested extension.
        string app = Path.Combine(Directory.CreateTempSubdirectory("catalyst-bundle-").FullName, "App.app");
        string contents = Path.Combine(app, "Contents");
        Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
        Directory.CreateDirectory(Path.Combine(contents, "Resources"));
        Directory.CreateDirectory(Path.Combine(contents, "MonoBundle"));
        File.WriteAllText(Path.Combine(contents, "Resources", "data.txt"), "resource");
        File.WriteAllText(Path.Combine(contents, "MonoBundle", "runtimeconfig.bin"), "config");
        File.WriteAllText(Path.Combine(contents, "PkgInfo"), "APPL????");
        File.WriteAllBytes(Path.Combine(contents, "Info.plist"), Plist.WriteXml(new Dictionary<string, object> { ["CFBundleExecutable"] = "App", ["CFBundleIdentifier"] = "com.example.app" }));

        string appex = Path.Combine(contents, "PlugIns", "Ext.appex", "Contents");
        Directory.CreateDirectory(Path.Combine(appex, "MacOS"));
        File.WriteAllBytes(Path.Combine(appex, "Info.plist"), Plist.WriteXml(new Dictionary<string, object> { ["CFBundleExecutable"] = "Ext", ["CFBundleIdentifier"] = "com.example.app.ext" }));
        File.WriteAllBytes(Path.Combine(appex, "MacOS", "Ext"), MachoSigner.Sign(DeviceSigningTests.Executable(6, reserveSignature: true), new SignOptions("com.example.app.ext")));

        await Assert.That(BundleSigner.IsMacBundle(app)).IsTrue();
        var resources = Plist.ReadDictionary(BundleSigner.MacCodeResources(contents, "MacOS/App", null));
        var files = (Dictionary<string, object>)resources["files"];
        var files2 = (Dictionary<string, object>)resources["files2"];

        await Assert.That(files.Keys.ToArray()).IsEquivalentTo(new[] { "Resources/data.txt" });
        await Assert.That(files2.ContainsKey("MonoBundle/runtimeconfig.bin")).IsTrue();
        await Assert.That(files2.ContainsKey("PkgInfo")).IsFalse();
        var nested = (Dictionary<string, object>)files2["PlugIns/Ext.appex"];
        byte[] cdhash = (byte[])nested["cdhash"];
        await Assert.That(cdhash.Length).IsEqualTo(20);
        await Assert.That((string)nested["requirement"]).IsEqualTo($"cdhash H\"{Convert.ToHexString(cdhash).ToLowerInvariant()}\"");
        await Assert.That(files2.Keys.Any(k => k.StartsWith("PlugIns/Ext.appex/", StringComparison.Ordinal))).IsFalse();
    }
}
