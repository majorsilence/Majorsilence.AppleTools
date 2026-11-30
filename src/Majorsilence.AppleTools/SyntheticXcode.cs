namespace Majorsilence.AppleTools;

/// <summary>
/// Writes a stand-in Xcode folder for builds without Xcode: the handful of plists the workload
/// reads to locate an Xcode and its iOS SDKs and to fill the app's <c>DT*</c> Info.plist keys,
/// containing only version numbers - those the workload itself asks for
/// (<c>RecommendedXcodeVersion</c>, and the iOS SDK version its packs target). No Apple file is
/// used or copied: headers come from <see cref="ObjCShims"/> and linker stubs from the package's
/// sysroot (<see cref="IosStubs"/>), so nothing reads the SDK folders' contents.
/// </summary>
public static class SyntheticXcode
{
    /// <summary>Marks a folder as generated here (and so safe to rewrite).</summary>
    public const string Marker = "AppleTools.synthetic";

    static readonly string[] Platforms = ["iPhoneOS", "iPhoneSimulator"];

    /// <param name="catalystToMac">
    /// Mac Catalyst version -> macOS version, for the macOS SDK's <c>SDKSettings.json</c>, from which
    /// the workload maps an app's Catalyst deployment target to LSMinimumSystemVersion. Without
    /// it, Catalyst builds fail; iOS builds don't need it.
    /// </param>
    public static void Write(string xcodeApp, string xcodeVersion, string sdkVersion, IReadOnlyDictionary<string, string>? catalystToMac = null)
    {
        string contents = Path.Combine(xcodeApp, "Contents");
        string developer = Path.Combine(contents, "Developer");
        string build = "AppleTools";

        WritePlist(Path.Combine(contents, "Info.plist"), new()
        {
            ["CFBundleIdentifier"] = "com.apple.dt.Xcode",
            ["CFBundleShortVersionString"] = xcodeVersion,
            ["CFBundleVersion"] = xcodeVersion,
            ["DTXcode"] = XcodeVersionCode(xcodeVersion),
            ["DTXcodeBuild"] = build,
        });
        WritePlist(Path.Combine(contents, "version.plist"), new()
        {
            ["CFBundleShortVersionString"] = xcodeVersion,
            ["CFBundleVersion"] = xcodeVersion,
            ["ProductBuildVersion"] = build,
        });
        // The workload's Xcode locator requires an Xcode executable and a developer usr/bin.
        Directory.CreateDirectory(Path.Combine(contents, "MacOS"));
        File.WriteAllBytes(Path.Combine(contents, "MacOS", "Xcode"), []);
        Directory.CreateDirectory(Path.Combine(developer, "usr", "bin"));

        foreach (var platform in Platforms)
        {
            string platformDir = Path.Combine(developer, "Platforms", platform + ".platform");
            string lower = platform.ToLowerInvariant();
            // The workload copies AdditionalInfo's DT* values into the app's Info.plist.
            var dt = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["DTCompiler"] = "com.apple.compilers.llvm.clang.1_0",
                ["DTPlatformBuild"] = build,
                ["DTPlatformName"] = lower,
                ["DTPlatformVersion"] = sdkVersion,
                ["DTSDKBuild"] = build,
                ["DTXcode"] = XcodeVersionCode(xcodeVersion),
                ["DTXcodeBuild"] = build,
            };
            WritePlist(Path.Combine(platformDir, "Info.plist"), new()
            {
                ["CFBundleIdentifier"] = "com.apple.platform." + lower,
                ["CFBundleName"] = platform,
                ["CFBundleShortVersionString"] = sdkVersion,
                ["AdditionalInfo"] = dt,
            });
            string sdk = Path.Combine(platformDir, "Developer", "SDKs", platform + sdkVersion + ".sdk");
            WritePlist(Path.Combine(sdk, "SDKSettings.plist"), new()
            {
                ["CanonicalName"] = lower + sdkVersion,
                ["DisplayName"] = $"{(platform == "iPhoneOS" ? "iOS" : "Simulator - iOS")} {sdkVersion}",
                ["Version"] = sdkVersion,
                ["MaximumDeploymentTarget"] = sdkVersion + ".99",
                ["MinimalDisplayName"] = sdkVersion,
                ["DefaultDeploymentTarget"] = sdkVersion,
                ["IsBaseSDK"] = "YES",
                ["DefaultProperties"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["PLATFORM_NAME"] = lower },
            });
            WritePlist(Path.Combine(sdk, "System", "Library", "CoreServices", "SystemVersion.plist"), new()
            {
                ["ProductName"] = "iPhone OS",
                ["ProductVersion"] = sdkVersion,
                ["ProductBuildVersion"] = build,
            });
            // The template the workload starts an app's entitlements from (variables it substitutes):
            // the application identifier and its own keychain group, both documented defaults.
            WritePlist(Path.Combine(sdk, "Entitlements.plist"), new()
            {
                ["application-identifier"] = "$(AppIdentifierPrefix)$(CFBundleIdentifier)",
                ["keychain-access-groups"] = new List<object> { "$(AppIdentifierPrefix)$(CFBundleIdentifier)" },
            });
            Directory.CreateDirectory(Path.Combine(sdk, "usr", "include"));
            Directory.CreateDirectory(Path.Combine(sdk, "System", "Library", "Frameworks"));
        }
        WriteMacPlatform(developer, build, xcodeVersion, sdkVersion, catalystToMac);
        File.WriteAllText(Path.Combine(xcodeApp, Marker), $"Generated by Majorsilence.AppleTools for Xcode {xcodeVersion} / iOS SDK {sdkVersion}. Contains no Apple files.\n");
    }

    /// <summary>
    /// The macOS platform, for Mac Catalyst: its SDK has the same version as the workload's
    /// Catalyst SDK (macOS and Mac Catalyst share version numbers from 26), and empty iOSSupport
    /// folders where Catalyst's UIKit and the iOS flavours of other frameworks would be.
    /// </summary>
    static void WriteMacPlatform(string developer, string build, string xcodeVersion, string sdkVersion, IReadOnlyDictionary<string, string>? catalystToMac)
    {
        string platformDir = Path.Combine(developer, "Platforms", "MacOSX.platform");
        WritePlist(Path.Combine(platformDir, "Info.plist"), new()
        {
            ["CFBundleIdentifier"] = "com.apple.platform.macosx",
            ["CFBundleName"] = "macOS Platform",
            ["CFBundleShortVersionString"] = sdkVersion,
            ["AdditionalInfo"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["DTCompiler"] = "com.apple.compilers.llvm.clang.1_0",
                ["DTPlatformBuild"] = build,
                ["DTPlatformName"] = "macosx",
                ["DTPlatformVersion"] = sdkVersion,
                ["DTSDKBuild"] = build,
                ["DTXcode"] = XcodeVersionCode(xcodeVersion),
                ["DTXcodeBuild"] = build,
            },
        });
        // Xcode's MacOSX.sdk is a symbolic link to the versioned SDK, and the workload reads both
        // names; two copies avoid symbolic links, which Windows restricts.
        foreach (var name in new[] { "MacOSX" + sdkVersion, "MacOSX" })
            WriteMacSdk(Path.Combine(platformDir, "Developer", "SDKs", name + ".sdk"), build, sdkVersion, catalystToMac);
    }

    static void WriteMacSdk(string sdk, string build, string sdkVersion, IReadOnlyDictionary<string, string>? catalystToMac)
    {
        var settings = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["CanonicalName"] = "macosx" + sdkVersion,
            ["DisplayName"] = "macOS " + sdkVersion,
            ["Version"] = sdkVersion,
            ["MaximumDeploymentTarget"] = sdkVersion + ".99",
            ["MinimalDisplayName"] = sdkVersion,
            ["DefaultDeploymentTarget"] = sdkVersion,
            ["IsBaseSDK"] = "YES",
            ["DefaultProperties"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["PLATFORM_NAME"] = "macosx" },
        };
        if (catalystToMac is { Count: > 0 })
        {
            // The workload reads the map from SDKSettings.plist; clang (and zig) read the JSON copy.
            // Both directions; where several Catalyst versions share a macOS version (14.3 and
            // 14.4 -> 11.1), the reverse map keeps the lowest.
            var toMac = new Dictionary<string, object>(StringComparer.Ordinal);
            var toCatalyst = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (catalyst, mac) in catalystToMac.OrderBy(p => VersionOf(p.Key)))
            {
                toMac[catalyst] = mac;
                toCatalyst.TryAdd(mac, catalyst);
            }
            settings["VersionMap"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["iOSMac_macOS"] = toMac,
                ["macOS_iOSMac"] = toCatalyst.OrderBy(p => VersionOf(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            };
        }
        WritePlist(Path.Combine(sdk, "SDKSettings.plist"), settings);
        File.WriteAllText(Path.Combine(sdk, "SDKSettings.json"),
            System.Text.Json.JsonSerializer.Serialize<object>(settings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
        WritePlist(Path.Combine(sdk, "System", "Library", "CoreServices", "SystemVersion.plist"), new()
        {
            ["ProductName"] = "macOS",
            ["ProductVersion"] = sdkVersion,
            ["ProductBuildVersion"] = build,
            ["iOSSupportVersion"] = sdkVersion,
        });
        // As for iOS, the application identifier the workload starts an app's entitlements from.
        WritePlist(Path.Combine(sdk, "Entitlements.plist"), new()
        {
            ["com.apple.application-identifier"] = "$(AppIdentifierPrefix)$(CFBundleIdentifier)",
        });
        foreach (var dir in new[] { "usr/include", "usr/lib", "System/Library/Frameworks",
                     "System/iOSSupport/usr/include", "System/iOSSupport/usr/lib", "System/iOSSupport/System/Library/Frameworks" })
            Directory.CreateDirectory(Path.Combine(sdk, dir));
    }

    /// <summary>The <c>MacCatalystVersionMap</c> (Catalyst version -> macOS version) of a workload's Versions.plist.</summary>
    public static Dictionary<string, string> CatalystVersionMap(byte[] versionsPlist)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Plist.ReadDictionary(versionsPlist).TryGetValue("MacCatalystVersionMap", out var map) && map is Dictionary<string, object> entries)
            foreach (var (catalyst, mac) in entries)
                if (mac is string m)
                    result[catalyst] = m;
        return result;
    }

    static Version VersionOf(string v) => Version.TryParse(v.Contains('.') ? v : v + ".0", out var parsed) ? parsed : new Version(0, 0);

    // "27.0" -> "2700", "16.4" -> "1640" (the DTXcode form).
    static string XcodeVersionCode(string version)
    {
        var v = Version.Parse(version.Contains('.') ? version : version + ".0");
        return $"{v.Major}{Math.Max(v.Minor, 0)}{Math.Max(v.Build, 0)}".PadLeft(4, '0');
    }

    static void WritePlist(string path, Dictionary<string, object> value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Plist.WriteXml(value));
    }
}
