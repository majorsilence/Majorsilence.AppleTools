# Reference: building iOS apps with Majorsilence.AppleTools

`Majorsilence.AppleTools` builds `net*-ios` Native AOT apps on Windows, Linux and
macOS without Xcode, for running in the simulator or on your own devices. **It is
for local development only**: App Store and TestFlight builds are out of scope
and should be made with Apple's Xcode.

The stock iOS workload does all of the build logic. The package swaps the Xcode
tools it launches (`xcrun`, `clang`, `codesign`, `ibtool`, `actool`, `ditto`, ...)
for open-source C# implementations and zig, and points the workload at a
generated stand-in Xcode (version files only). No Apple SDK file is used: native
code compiles against declarations generated from the binding assemblies, and
links against linker stubs generated from the .NET packs (no Apple SDK file).

New to this? Start with [getting started](getting-started.md); this page is the reference.

## Using it

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <Sdk Name="Majorsilence.AppleTools" Version="..." />
  <PropertyGroup>
    <TargetFramework>net10.0-ios</TargetFramework>
  </PropertyGroup>
</Project>
```

It is active for iOS targets on non-Mac hosts. On a Mac with Xcode it stays out
of the way unless `AppleToolsForce=true` (useful to test the off-Mac path).

```sh
# Simulator
dotnet build -c Release -r iossimulator-arm64

# Device (signed; see below)
dotnet publish -c Release -r ios-arm64 \
  -p:AppleToolsSignP12File=dev.p12 \
  -p:AppleToolsSignP12PasswordFile=dev.p12.password \
  -p:AppleToolsProvisioningProfile=MyApp_Development.mobileprovision
```

Native AOT is required: the Mono runtime's iOS AOT compiler only exists for
macOS hosts. When the SDK is active it turns Native AOT on for the app (and app extension)
projects, `dotnet build` included, unless the project sets `PublishAot` itself; set
`AppleToolsDefaultNativeAot=false` to stop that. It is set in the app's project only: passing
`-p:PublishAot=true` on the command line also reaches the app's plain `net10.0` libraries, which
fail with NETSDK1203 when a RuntimeIdentifier is given.

### Native AOT

An app that has only been built with Mono on a Mac may need changes, or newer libraries, to run:

- `UseInterpreter` and `MtouchInterpreter` have no effect; nothing is interpreted.
- Code the build warns about with IL3050 (`RequiresDynamicCode`: `Reflection.Emit`, `MakeGenericType`
  over value types, some serializers) and `Assembly.GetCallingAssembly()` throw
  `PlatformNotSupportedException` when they run. If that happens during startup, the app stops
  with `Terminating app due to uncaught exception 'System.PlatformNotSupportedException'` and a
  stack ending at `UIApplication.Main`; break on `RhpThrowEx` in lldb to see where it came from.
  Telerik UI for MAUI 16.0's `UseTelerik()` is one such call.
- Trimming is on (IL2026 warnings mark reflection that may find nothing).

### Installing the iOS workload

On macOS and Windows: `dotnet workload install ios`. On Linux that command refuses
to run, because the workload pulls in Mono's iOS AOT compilers, which only exist
for macOS and Windows. Native AOT doesn't use them, so install the rest of the
workload with `apple-tools` instead (into a .NET install you can write to):

```sh
dotnet tool install -g Majorsilence.AppleTools.Cli
apple-tools install-workload            # the newest iOS workload
apple-tools install-workload 26.5.10318 # or a given version
apple-tools install-workload --platforms ios,maccatalyst  # Mac Catalyst too
apple-tools install-workload --platforms ios,maui         # .NET MAUI for iOS
```

It pins the iOS workload manifest and unpacks its SDK, reference and runtime packs
(and the Mono build tooling the SDK imports) from nuget.org. No workload is
recorded as installed, so a later `dotnet workload` command may remove the packs
as unused; run it again afterwards. `apple-tools doctor` shows what is installed.

Off a Mac, projects with storyboards or asset catalogs need iOS SDK 26.5 or later:
26.0 runs `actool` and `ibtool` through `/usr/bin/xcrun`, which only exists on
macOS, and the build stops with an error saying so. Update the workload
(`dotnet workload update`, or `apple-tools install-workload`), and use an unversioned
TargetFramework (`net10.0-ios`, `net11.0-ios`): a versioned one such as `net10.0-ios26.0` picks
the 26.0 SDK even from a newer workload. A newer .NET SDK does the same for an older .NET's
apps: the .NET 11 SDK's workload builds `net10.0-ios` with iOS SDK 26.0, so target
`net11.0-ios` with it, or build `net10.0-ios` with the .NET 10 SDK (pinned in `global.json`). Neither limits which iOS versions the app
runs on; that is `SupportedOSPlatformVersion`.

### On Linux

The workload's build tasks and trimmer steps call into macOS's C library
(`/usr/lib/libc.dylib`, `/usr/lib/libSystem.dylib`) for things like `stat`,
`realpath` and `copyfile`, assuming any non-Windows host is a Mac. The package
compiles a small stand-in with zig on first use (`src/launcher/darwin-shim.c`,
giving macOS's `struct stat` layout and a `copyfile`), and points those library
loads at it: in the build process directly, and in the processes the build starts
through a .NET startup hook (`DOTNET_STARTUP_HOOKS`). On Windows the same
redirect points them at the `libc.dll` shim below.

### On Windows

The workload's Windows layer normally sends the build to a paired Mac. The package
builds locally instead: it switches the remote build off, points the SDK paths the
layer translates for the Mac back at this machine, and replaces the few Windows
targets that only copy files to and from the Mac. No Mac, SSH connection or Visual
Studio pairing is involved. In addition:

- The tool wrappers are copies of a small launcher compiled with zig on first use
  (`src/launcher/appletools-tool.c`), since Windows only runs executables. A
  `libc.dll` shim (`libc-shim.c`) covers the `realpath` that older workload versions'
  trimmer steps call on every host.
- The `.ipa` is rewritten with Unix file modes, which the workload's Windows zip
  leaves out; without them the app's executable isn't executable on the device.

A simulator build can't be run on Windows (there is no iOS simulator there); copy
the `.app` to a Mac with a simulator, or install the `.ipa` on a device.

## Signing device builds

Simulator builds are signed ad hoc and need nothing, entitlements or not (as Xcode's "Sign to
Run Locally": a project's `CodesignKey`, such as `iPhone Developer`, is not looked for in a
Keychain for the simulator). A device build needs what
Xcode would otherwise find in your Keychain and `~/Library`:

| Property | What it is |
| --- | --- |
| `AppleToolsSignP12File` | Your Apple Development certificate and its private key as `.p12`: made without a Mac by `apple-tools signing-request` and `signing-import` (see [getting started](getting-started.md#5-signing-for-your-devices)), or exported from Keychain Access. |
| `AppleToolsSignP12PasswordFile` | A file holding the `.p12` password. It's a file rather than a property so the password stays out of build logs. Omit it for a `.p12` without a password. |
| `AppleToolsProvisioningProfile` | A `.mobileprovision` from the Apple Developer portal that covers the app's bundle ID (exactly or by wildcard), lists your certificate, and lists the devices you'll install on. |

The build checks that the three belong together (certificate in the profile,
bundle ID covered, neither expired) before anything is compiled, then signs the
app, its frameworks and the embedded profile with that identity. Entitlements
come from the profile, as with Xcode. To build an unsigned device app instead,
set `EnableCodeSigning=false`.

Workload 27.2 and later find a profile only in their profile folder, so the build installs it
there as `<UUID>.mobileprovision`, as Xcode does: `~/Library/Developer/Xcode/UserData/Provisioning
Profiles`, or on Windows `%LOCALAPPDATA%\Xamarin\iOS\Provisioning\Profiles`.

`dotnet run` installs and starts the app with `apple-tools device run`, on the connected device
(through pymobiledevice3, libimobiledevice or, on a Mac, Xcode's `devicectl`) or, for a simulator
build on a Mac, in the iOS simulator; see [getting started](getting-started.md#6-install-and-run).
`-p:AppleToolsDevice=<udid>` (or `dotnet run --device <udid>`) picks the device.

## What's covered

- **Storyboards and XIBs:**
  - views: view, image view, label, button (Default style, per-state titles,
    colours and images, or a Plain/Gray/Tinted/Filled button configuration),
    text field, text view, switch, slider, segmented control, activity
    indicator, scroll view, stack view, picker view, date picker, map view and
    web view (`WKWebView`, with its configuration);
  - table views (prototype cells in the four standard styles, with accessory
    and selection styles, or static cells in sections with header and footer
    titles; table header and footer views) and collection views (a flow layout
    or a layout of your own class, prototype cells, section header and footer
    views, a background view);
  - tap, pan, swipe, pinch, rotation, long press and screen edge gesture
    recognizers, with their settings and actions;
  - Dynamic Type text styles, and named colours from the app's asset catalog;
  - Auto Layout constraints, including the safe area layout guide;
  - outlets and actions (target/action with the control event) on view
    controllers, File's Owner and other objects;
  - view controllers, table view controllers, collection view controllers,
    navigation controllers and tab bar controllers, with navigation items, bar
    button items and tab bar items;
  - show, show detail, modal and unwind segues, triggered by controls, bar
    button items, cell selection or `PerformSegue`; storyboard references, and
    several storyboards in one app.

  As with Xcode, an app whose storyboards use a map or web view must link
  MapKit or WebKit: it does when its code uses a type from them (an outlet
  typed `MKMapView` or `WKWebView` is enough). A table's background view is
  dropped and a flow layout subclass keeps only its class, as Interface Builder
  does.

  Not supported: hover gesture recognizers, self-sizing collection cells,
  compositional collection view layouts, and other views (scene, AR and Metal
  views, ...). Any of these stops the build with an error naming it; set
  `APPLETOOLS_IBTOOL_TRACE=1` to see where in the compiler it was found.
- **Asset catalogs:** app icons (including Xcode 14's single 1024px icon, scaled
  to each size); image sets from PNG, PDF or SVG files (vectors are rendered to
  1x, 2x and 3x bitmaps, and kept when "Preserve Vector Data" is set); sRGB
  colour sets; data sets (`NSDataAsset`); and dark-mode variants of each.
  PDFs and SVGs may use filled and stroked paths and shapes with solid colours
  and transforms; text, gradients, images and clipping in them are errors, as
  are template rendering, references to system colours, other colour spaces,
  high-contrast variants and other asset types.
- **App extensions:** extension projects (`<IsAppExtension>true</IsAppExtension>`, referenced
  with `<ProjectReference ... IsAppExtension="true" />`) are built, embedded under `PlugIns/` and
  signed, each with its own provisioning profile and application identifier on device builds; the
  app seals them as codesign does. CI builds IBTest with a share extension (`test/ios/ShareExt`).
- **Universal simulator apps:** several RuntimeIdentifiers
  (`<RuntimeIdentifiers>iossimulator-arm64;iossimulator-x64</RuntimeIdentifiers>`) build each
  architecture and join them with the package's `lipo`, laid out as Apple's lipo does; each
  architecture is signed separately, as codesign does. The iOS workload (with Xcode as well)
  cannot build a universal simulator app that contains an app extension: it builds the extension
  per architecture, adds `UIRequiredDeviceCapabilities` = `arm64` to the arm64 one only, and then
  refuses to merge the two.
- **`.dSYM` bundles:** the package's `dsymutil` builds them from the debug map the linker leaves
  in the executable and the object files it names, moving each function's DWARF to where the
  linker put it. Checked against Apple's dsymutil on IBTest (Mac Catalyst, and a universal
  simulator app): `atos` gives the same function, file and line for every function, and lldb the
  same line entries, breakpoints and variables. It does not prune debug information for code the
  linker dropped or write the accelerator tables Apple's does (lldb indexes the DWARF itself), so
  it is larger. The object files must still be where the link found them (they are, during a
  build). An `.ipa` gets no `Symbols` folder (`IpaIncludeSymbols` is turned off): Xcode's
  `symbols` tool makes those files, for App Store crash reports, in a format only it writes.
- **Stripping:** after `dsymutil`, the workload's `strip -s <symbols to keep>` removes the debug
  map (and the build machine's paths in it), local symbols and exports nobody needs, as Apple's
  strip does: on IBTest (Mac Catalyst, with its extension), an iOS device app and a universal
  simulator app the result is byte for byte Apple's, and the executable less than half the size.
  Apple's own strip refuses zig-linked executables (zig records assembler constants in the debug
  map with no section).
- **Not available:** Metal shader compilation, Core ML models, SceneKit assets, and texture
  atlases.
- **Static frameworks from bindings:** a binding's static frameworks (the xcframeworks of
  Firebase, Google Maps, MAUI's own Swift interop) are linked as with Xcode: with `-ObjC`, which
  the bindings ask for, their Objective-C and Swift members are loaded whether or not managed
  code references them, and the SDK frameworks and Swift libraries those members name
  (`LC_LINKER_OPTION`) are added when the stubs have them. The stubs only list the symbols of the
  libraries they were generated from (the .NET 10 and .NET 11 iOS runtime packs, MAUI 10.0.130 and 11.0.20, Firebase
  Analytics 12.5.0.4, Google App Measurement 12.5.0, Google Maps 9.2.0): a library that imports other SDK symbols fails to link with
  `undefined symbol`; open an issue naming the package and version. Static libraries a binding
  force-loads (`NativeReference` with `ForceLoad`) are linked whole, as with Xcode. Objective-C
  classes the link can't find are left to dyld when they are Apple's; when they aren't, the build
  warns (`... Objective-C classes are not the SDK's and no linked library defines them`), because
  the app would stop at launch: a static library or framework is missing from the link.
- **Swift back-deployment:** Swift code in an app (from a binding's xcframework,
  say) links against the iOS Swift runtime, but Swift's back-deployment
  libraries (`swiftCompatibility56`, `swiftCompatibilityConcurrency`, ...) only
  ship with Xcode's toolchain and are left out, so their runtime fixes are
  missing on older iOS versions. The build warns when that matters for the app's
  deployment target: Swift code should target iOS 15.4 or later (iOS 15.0 or
  later for Swift concurrency alone).

## Mac Catalyst

`net*-maccatalyst` apps build with these tools on Linux, Windows and macOS, with no Xcode: a
stand-in Xcode with a macOS SDK, Objective-C declarations generated from
`Microsoft.MacCatalyst.dll`, and the package's Mac Catalyst link stubs, as for iOS. Install the
workload (on Linux: `apple-tools install-workload --platforms maccatalyst`; elsewhere `dotnet
workload install maccatalyst` also works), then:

```sh
dotnet build -c Release -r maccatalyst-arm64
```

(On a Mac add `-p:AppleToolsForce=true` to use the tools instead of Xcode, and
`-p:AppleToolsXcodeDir=/Applications/Xcode.app` to use Xcode's SDK with them.) The workload needs
`SupportedOSPlatformVersion` 17.0 or later for Catalyst.

zig compiles and links for Catalyst (`aarch64-maccatalyst`), the asset catalog compiler writes
1x/2x images and an `.icns` app icon, and the Mac bundle layout (`Contents/...`, nested code such as
`PlugIns/*.appex`, and versioned frameworks with their `Versions/Current` links under
`Frameworks/`, sealed by hash; other symbolic links sealed as links) is signed as Apple's codesign
does: ad hoc byte for byte, and with
a certificate each nested bundle is recorded by its designated requirement. `-p:UseHardenedRuntime=true`
signs with the hardened runtime (`codesign --options runtime`), byte for byte as Apple's codesign
does; the secure timestamp it also asks for is not added (that needs Apple's timestamp server), so
signatures can't be notarized yet. The app runs on a Mac
directly; copy it there (keeping file modes: a `.tar.gz` or `ditto`) and open it.
The stand-in macOS SDK's version map (Catalyst version to macOS version, for
`LSMinimumSystemVersion`) comes from the workload's own `Versions.plist`.

## Properties

| Property | Default | What it does |
| --- | --- | --- |
| `AppleToolsSignP12File`, `AppleToolsSignP12PasswordFile`, `AppleToolsProvisioningProfile` | | Device signing; see above |
| `AppleToolsDefaultNativeAot` | `true` | Turn on Native AOT (`PublishAot`, and `_IsPublishing` so `dotnet build` uses it) for app and app extension projects that don't set `PublishAot` |
| `AppleToolsForce` | `false` | Use these tools on a Mac with Xcode too (to test the off-Mac path) |
| `AppleToolsXcodeDir` | a generated stand-in | An installed `Xcode.app` to use instead (on a Mac) |
| `AppleToolsGeneratedHeaders`, `AppleToolsLinkStubs` | `true` without an Xcode (iOS and Mac Catalyst) | Compile against generated declarations and link against the package's stubs instead of an SDK |
| `AppleToolsDir`, `AppleToolsLauncherDir`, `AppleToolsSysroot`, `AppleToolsCatalystSysroot` | the package's own | A local build of the tool, its launcher sources and the iOS and Mac Catalyst link stubs |
| `AppleToolsZigVersion` | the package's pin | The `Vezel.Zig.Toolsets` version to restore |
| `UseExternalZig` | `false` | Use `zig` from `PATH` instead of the restored toolset |

Set `APPLETOOLS_DEBUG=1` to log every command the tools run and keep each link's temporary files.

## Using it with StuDev.AotAnywhere

[StuDev.AotAnywhere](https://github.com/StuDevLabs/AotAnywhere) cross-compiles Native AOT
command-line tools and libraries for Linux, macOS and Windows; this package builds iOS apps. A
solution can use both, one per project. They don't share properties, environment variables or
targets, and CI builds an iOS app and an `osx-arm64` tool in one MSBuild process
(`test/mixed`) to keep it that way. Each restores zig from NuGet at its own pinned version;
keep `AppleToolsZigVersion` and AotAnywhere's `ZigVersion` the same to download one.

## Validation

`.github/workflows/ios-validation.yml` builds `test/ios/IBTest` (storyboards
whose controllers drive their own outlets, actions, segues, cells and gesture
recognizers, and an asset catalog it checks at run time) on Linux, Windows and
macOS, with the .NET 10 iOS workloads 26.5 and 27.0 (and 26.0 on macOS) and the .NET 11
workload 27.2 (`net11.0-ios`), and runs every build on a Mac's simulator. Mac Catalyst
builds use workloads 27.0 (.NET 10) and 27.2 (.NET 11). Builds with the newest iOS workload available are
early warnings that don't fail the run.

Locally: build the tools (`dotnet build Majorsilence.AppleTools.slnx -c Release`), build the app
for the simulator (`dotnet build test/ios/IBTest -c Release -r iossimulator-arm64`, adding `-p:AppleToolsForce=true` on a Mac,
and `-p:IBTestNet=11.0` for `net11.0-ios`), and run
`test/ios/run-sim.py <simulator UDID> <IBTest.app>`.

These builds are for local development only; see the README.
