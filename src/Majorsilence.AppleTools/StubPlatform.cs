namespace Majorsilence.AppleTools;

/// <summary>
/// A platform the linker stubs serve: the .tbd targets they declare, the LC_BUILD_VERSION platform
/// numbers links for it use, and where its Swift libraries are.
/// </summary>
/// <param name="Name">The sysroot's name: <c>ios</c> or <c>maccatalyst</c>.</param>
/// <param name="Targets">The .tbd targets every stub declares.</param>
/// <param name="PlatformIds">LC_BUILD_VERSION platforms (<c>$ld$previous$</c> directives name these).</param>
/// <param name="SwiftInOS">The first OS version that ships Swift's libraries.</param>
/// <param name="IosSupportOverlays">Swift overlays installed in <c>/System/iOSSupport/usr/lib/swift</c> instead of <c>/usr/lib/swift</c>.</param>
public sealed record StubPlatform(string Name, string[] Targets, int[] PlatformIds, string SwiftInOS, IReadOnlySet<string> IosSupportOverlays)
{
    public const int PlatformIos = 2, PlatformMacCatalyst = 6, PlatformIosSimulator = 7;

    /// <summary>iOS devices (arm64, arm64e) and the simulator.</summary>
    public static readonly StubPlatform Ios = new("ios",
        ["arm64-ios", "arm64e-ios", "arm64-ios-simulator", "x86_64-ios-simulator"],
        [PlatformIos, PlatformIosSimulator], "12.2", new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// Mac Catalyst (13.1 and later, Swift included from the start). The overlays of frameworks
    /// whose Catalyst flavour is iOS's rather than macOS's (UIKit, and the iOS versions of MapKit,
    /// SceneKit and others) are built by Swift's "ios-like" Mac Catalyst flavour and installed under
    /// iOSSupport; the others are the macOS ones in /usr/lib/swift.
    /// </summary>
    public static readonly StubPlatform MacCatalyst = new("maccatalyst",
        ["arm64-maccatalyst", "x86_64-maccatalyst"],
        [PlatformMacCatalyst], "13.1", new HashSet<string>(StringComparer.Ordinal)
        {
            "ARKit", "AssetsLibrary", "CarPlay", "CoreNFC", "ExtensionKit", "GameplayKit", "HomeKit", "MapKit", "MediaPlayer",
            "MetalKit", "PassKit", "PencilKit", "PhotosUI", "QuickLook", "SafariServices", "SceneKit", "SpriteKit", "UIKit",
        });

    /// <summary>The platform of an LC_BUILD_VERSION platform number.</summary>
    public static StubPlatform ForPlatformId(int id) => id == PlatformMacCatalyst ? MacCatalyst : Ios;
}
