using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// The stand-in Xcode the Apple package generates when no Xcode is configured. Validated end to
// end: hello-world, MAUI and Avalonia build against it with nothing of Xcode read, and run in the
// simulator. These pin what the workload reads from it.
public class SyntheticXcodeTests
{
    static string Generate()
    {
        var app = Path.Combine(Path.GetTempPath(), "appletools-synthetic-" + Guid.NewGuid().ToString("N"), "Xcode.app");
        SyntheticXcode.Write(app, "27.0", "27.0");
        return app;
    }

    static Dictionary<string, object> Read(string path) => Plist.ReadDictionary(File.ReadAllBytes(path));

    // Mac Catalyst: the workload maps the app's Catalyst deployment target to LSMinimumSystemVersion
    // through the macOS SDK's VersionMap (read from SDKSettings.plist, under both SDK names). The
    // map comes from the workload's own Versions.plist.
    [Test]
    public async Task MacSdkCarriesTheWorkloadsCatalystVersionMap()
    {
        var app = Path.Combine(Path.GetTempPath(), "appletools-synthetic-" + Guid.NewGuid().ToString("N"), "Xcode.app");
        var versions = Plist.WriteXml(new Dictionary<string, object>
        {
            ["MacCatalystVersionMap"] = new Dictionary<string, object> { ["14.3"] = "11.1", ["14.4"] = "11.1", ["17.0"] = "14.0", ["27.0"] = "27.0" },
        });
        SyntheticXcode.Write(app, "27.0", "27.0", SyntheticXcode.CatalystVersionMap(versions));
        string developer = Path.Combine(app, "Contents", "Developer");

        foreach (var name in new[] { "MacOSX27.0.sdk", "MacOSX.sdk" })
        {
            var settings = Read(Path.Combine(developer, "Platforms", "MacOSX.platform", "Developer", "SDKs", name, "SDKSettings.plist"));
            var map = (Dictionary<string, object>)settings["VersionMap"];
            await Assert.That(((Dictionary<string, object>)map["iOSMac_macOS"])["17.0"]).IsEqualTo("14.0");
            // Two Catalyst versions on one macOS version: the reverse map keeps the lowest.
            await Assert.That(((Dictionary<string, object>)map["macOS_iOSMac"])["11.1"]).IsEqualTo("14.3");
            await Assert.That(settings["CanonicalName"]).IsEqualTo("macosx27.0");
        }
        await Assert.That(AppleSdk.SdkPath(developer, "macosx")).EndsWith("MacOSX27.0.sdk");
        string json = File.ReadAllText(Path.Combine(developer, "Platforms", "MacOSX.platform", "Developer", "SDKs", "MacOSX.sdk", "SDKSettings.json"));
        await Assert.That(json).Contains("\"iOSMac_macOS\"");
        await Assert.That(Directory.Exists(Path.Combine(developer, "Platforms", "MacOSX.platform", "Developer", "SDKs", "MacOSX.sdk", "System", "iOSSupport", "System", "Library", "Frameworks"))).IsTrue();
    }

    [Test]
    public async Task XcodeVersionPlistsCarryTheRequestedVersion()
    {
        var app = Generate();
        await Assert.That(Read(Path.Combine(app, "Contents", "version.plist"))["CFBundleShortVersionString"]).IsEqualTo("27.0");
        var info = Read(Path.Combine(app, "Contents", "Info.plist"));
        await Assert.That(info["CFBundleShortVersionString"]).IsEqualTo("27.0");
        await Assert.That(info["DTXcode"]).IsEqualTo("2700");
        // The workload's Xcode locator requires these to exist.
        await Assert.That(File.Exists(Path.Combine(app, "Contents", "MacOS", "Xcode"))).IsTrue();
        await Assert.That(Directory.Exists(Path.Combine(app, "Contents", "Developer", "usr", "bin"))).IsTrue();
    }

    [Test]
    [Arguments("iphoneos", "iPhoneOS")]
    [Arguments("iphonesimulator", "iPhoneSimulator")]
    public async Task EachPlatformHasAnSdkXcrunFinds(string sdkName, string platform)
    {
        var app = Generate();
        string developer = Path.Combine(app, "Contents", "Developer");

        string sdk = AppleSdk.SdkPath(developer, sdkName);

        await Assert.That(Path.GetFileName(sdk)).IsEqualTo(platform + "27.0.sdk");
        var settings = Read(Path.Combine(sdk, "SDKSettings.plist"));
        await Assert.That(settings["Version"]).IsEqualTo("27.0");
        await Assert.That(settings["CanonicalName"]).IsEqualTo(sdkName + "27.0");
        // The app's DT* keys come from the platform's AdditionalInfo.
        var additional = (Dictionary<string, object>)Read(Path.Combine(AppleSdk.PlatformPath(developer, sdkName), "Info.plist"))["AdditionalInfo"];
        await Assert.That(additional["DTPlatformVersion"]).IsEqualTo("27.0");
        await Assert.That(additional["DTPlatformName"]).IsEqualTo(sdkName);
    }

    [Test]
    public async Task EntitlementsTemplateIsTheApplicationIdentifierAndItsKeychainGroup()
    {
        var app = Generate();
        var template = Read(Path.Combine(AppleSdk.SdkPath(Path.Combine(app, "Contents", "Developer"), "iphoneos"), "Entitlements.plist"));

        await Assert.That(template["application-identifier"]).IsEqualTo("$(AppIdentifierPrefix)$(CFBundleIdentifier)");
        await Assert.That((List<object>)template["keychain-access-groups"]).IsEquivalentTo(new object[] { "$(AppIdentifierPrefix)$(CFBundleIdentifier)" });
    }

    [Test]
    public async Task ItIsMarkedAsGenerated()
    {
        var app = Generate();
        await Assert.That(File.Exists(Path.Combine(app, SyntheticXcode.Marker))).IsTrue();
    }
}
