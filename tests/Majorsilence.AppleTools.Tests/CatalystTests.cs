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
