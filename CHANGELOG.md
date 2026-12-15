# Changelog

Both packages, `Majorsilence.AppleTools` (the MSBuild SDK) and `Majorsilence.AppleTools.Cli` (the
`apple-tools` .NET tool), share a version number.

## Unreleased

- **.NET 11 (`net11.0-ios`, `net11.0-maccatalyst`).** The link stubs now also cover the .NET 11
  iOS and Mac Catalyst workload 27.2.11078 (its runtime packs and platform assembly), the .NET 11
  Native AOT runtime (11.0.1) and MAUI 11.0.20's interop library, which adds stubs for
  ActivityKit, AppIntents, AppIntentsTypeSupport, CoreAudioTypes, LocalAuthenticationEmbeddedUI,
  RelevanceKit, WidgetKit and `_AppIntents_SwiftUI` (and `libswiftSynchronization` for Mac
  Catalyst). The stubs record iOS SDK 27.2. `apple-tools install-workload` and `doctor` already
  handle the 11.0.100 band; `doctor` reports the .NET 11 SDK pack ahead of the .NET 10 one the
  .NET 11 workload also installs. .NET 10 stays supported.
- **Mac Catalyst on .NET 11 off a Mac.** Workload 27.2's `PrepareAssemblies` task sets the Xcode
  developer directory only on macOS and then requires it, so builds failed with
  "DeveloperDirectory is not set". The build copies the workload's task folder to
  `obj/appletools-workload`, patches `assembly-preparer.dll` there (with Mono.Cecil) to fall back
  to `DEVELOPER_DIR`, and runs that one task from the copy. The installed workload is unchanged.
- **Source lines in .NET 11 `.dSYM` files.** The workload hands the Native AOT compiler the app's
  assemblies without their `.pdb` files, so crash reports had method names but no lines for the
  app's own code. The build copies the `.pdb` files next to them.
- **`<Foundation/Foundation.h>` declares only Foundation's classes**, as the SDK's header does.
  The .NET 11 workload compiles a generated `inlined-class-gethandle.m` that imports only
  Foundation and declares every other class it names itself, which failed with `duplicate
  interface definition for class 'UIApplication'` when Foundation.h declared every framework's
  classes. The generated declarations are now `AppleToolsObjC-Foundation.h` (C types, protocols,
  Foundation's classes) and `AppleToolsObjC.h` (that, then every other class); other framework
  headers still import everything.
- **Clearer error for `net10.0-ios` on the .NET 11 SDK** off a Mac: its workload builds .NET 10
  apps with iOS SDK 26.0 only, which can't compile storyboards or asset catalogs without
  `/usr/bin/xcrun`. The error now says to target `net11.0-ios` or pin the .NET 10 SDK, rather
  than to update the workload.
- **Device signing with workload 27.2.** It finds a provisioning profile only in its profile
  folders, no longer by path, so signed builds failed with "Could not locate the provisioning
  profile". With 27.2 and later the build installs `AppleToolsProvisioningProfile` there as
  `<UUID>.mobileprovision`, as Xcode does: `~/Library/Developer/Xcode/UserData/Provisioning
  Profiles`, or on Windows `%LOCALAPPDATA%\Xamarin\iOS\Provisioning\Profiles`.
- CI builds IBTest as `net11.0-ios` with workload 27.2.11078 on Linux, Windows and macOS, and
  as `net11.0-maccatalyst` (`-p:IBTestNet=11.0` selects the .NET version of the test apps).

## 0.7.0

- **Native AOT apps linked by zig no longer crash at their first garbage collection.** zig 0.17's
  linker differs from Apple's in two ways that broke every Native AOT app built off a Mac:
  - it folds every code section into `__TEXT,__text`, so the `__managedcode` and `__unbox` ranges
    the runtime registers its managed code with were empty (`RhFailFast` from the stack walk).
    After the link the stand-in finds where zig put the ILCompiler object's sections, points the
    bootstrapper's references (its GOT loads, relaxed to `adrp`+`add` / `leaq` as ld64 does) and
    the `section$start`/`section$end` symbols at them, and fails the link if it can't;
  - it drops every section flagged as debug information, not only `__DWARF`'s, and ILCompiler
    flags `.dotnet_eh_table` (exception handling and GC info) so (`SIGBUS` in the GC). The link
    takes a copy of such an object with the flag cleared on its `__TEXT`/`__DATA` sections
    (`<name>.apple-tools.o`, next to it).
  The IBTest app now forces a compacting collection and unwinds an exception through managed
  frames on launch.
- **Native AOT is on by default** for app and app extension projects when the SDK is active,
  `dotnet build` included, so `-p:PublishAot=true -p:_IsPublishing=true` is no longer needed. A
  global `-p:PublishAot=true` reached the app's plain `net10.0` libraries too, which fail with
  NETSDK1203 when a RuntimeIdentifier is given. Set `AppleToolsDefaultNativeAot=false` to opt out.
- **Simulator builds with entitlements** are signed ad hoc, as Xcode's "Sign to Run Locally":
  a project's `CodesignKey` (`iPhone Developer`) made the workload look for a signing identity
  in a Keychain and fail.
- **`apple-tools install-workload --platforms maui`** installs .NET MAUI's workload (maui-ios,
  and maui-maccatalyst with `maccatalyst`) from the newest MAUI manifest for the SDK band;
  `dotnet workload install maui-ios` refuses Linux too.
- **Google Maps** (`AdamE.Google.iOS.Maps` 9.2.0, used by Onion.Maui.GoogleMaps) links: the stubs
  are generated from it as well, and the stub generator places C APIs it couldn't before
  (and always stubs CoreGraphics' geometry and affine transform functions, which Objective-C
  libraries outside the inputs call, Telerik's among them):
  CoreGraphics (`CG*`, with ImageIO's `CGImageSource`/`Destination`/`Metadata`), QuartzCore's
  `CATransform3D*`, CoreText's `CTRun`/`CTLine`/`CTFont`/..., CoreLocation's
  `CLLocationCoordinate2D*`, OpenGL ES (`gl*`), `___dynamic_cast`, `_OBJC_EHTYPE_id`
  (`@catch (id)`), CoreFoundation's `___NSArray0__`/`___NSDictionary0__` and Swift's
  `__swiftEmptyArrayStorage`; CoreData's `NS*MergePolicy` constants are no longer put in
  Foundation (an app importing one stopped at launch: `Symbol not found`), nor NSException's
  names, which are CoreFoundation's.
- **Static libraries the workload force-loads are linked** (`-force_load <path>`, as for Telerik
  UI for MAUI's `libTelerikUI.a`): zig cc dropped the argument as unused, so the library was left
  out and its Objective-C classes, which links leave to dyld's flat lookup, were missing at launch.
- A link warns when Objective-C classes it leaves to dyld are not the SDK's (no linked library
  defines them): such an app used to link and then stop at launch with `symbol not found in flat
  namespace`.
- `codesign` leaves a file that isn't Mach-O (the workload signs Google Maps' `.metallib` Metal
  libraries one by one) to its bundle's resource seal, as it would be in an `.ipa`, instead of
  failing.
- The stub generator reads Google's archives' long paths (kept in the tar header's prefix
  field, which .NET's TarReader leaves out of the name), and allows 20 minutes a download.
- **`.dSYM` bundles built on Windows have debug information:** zig's linker writes the debug map's
  object paths with POSIX rules on every host, so on Windows an absolute input came out appended
  to the working directory (`C:\work\app/D:\...\x.o`) and dsymutil could open none of them. The
  stand-in now finds the intended path.
- dsymutil's warnings (object files it can't open) are build warnings: the workload logs the
  tool's output only when it fails, so a `.dSYM` without debug information went unnoticed.
- **Static frameworks with Swift and Objective-C code** (Firebase in a MAUI app, issue #1):
  - a link with `-ObjC` now collects the libraries and frameworks asked for by the archive
    members that flag loads (those with Objective-C classes, categories or Swift metadata), so
    Firebase Analytics' `-framework SwiftUI` is linked without the app naming it;
  - a static framework on the link's own `-F` paths is found before a stub of the same name
    (the stubs are searched last, as the SDK is);
  - the stubs are generated from MAUI 10.0.130, Firebase Analytics 12.5.0.4 and Google App
    Measurement 12.5.0 as well (only the names of the Apple symbols they import are read), with
    no stub for a framework that is one of those libraries;
  - stub placement: a Swift associated type descriptor goes with its protocol's module, an
    extension of a standard-library type with the extending module, SQLite's C API in
    `libsqlite3`, and what Objective-C literals compile to in CoreFoundation;
  - Swift's libraries split out of `libswiftDarwin` in iOS 18 (`_errno`, `_math`, `_signal`,
    `_stdio`, `_time`, `sys_time`, `unistd`) bind as `libswiftDarwin` for older deployment
    targets, as `_Builtin_float` already did: apps whose Swift code autolinks them launch on
    iOS 15 to 17.

- **Install and run:** `apple-tools device list | install | launch | run | log` drives the device
  tool that is installed (pymobiledevice3, libimobiledevice, or Xcode's devicectl on a Mac), and
  `dotnet run` builds, installs and starts the app on a connected device, or a simulator build in
  the iOS simulator on a Mac.
- **`apple-tools provision`:** sets up development signing through the App Store Connect API
  (an API key, no developer portal): the certificate, app ID, device and development profile.
- **Hardened runtime:** `codesign --options runtime` (`-p:UseHardenedRuntime=true`), byte for byte
  as Apple's codesign. Secure timestamps are not added; `--timestamp` with a certificate warns.
- **Versioned frameworks and symbolic links in bundles:** a Mac Catalyst app can embed a dynamic
  framework with the Mac layout (`Versions/A`, `Versions/Current`, top-level links); links are
  sealed as codesign does (byte for byte). Links need a Linux or macOS build host.

- **Mac Catalyst without a Mac:** `net*-maccatalyst` apps build on Linux and Windows with no
  Xcode: Mac Catalyst link stubs (`sysroot-maccatalyst`), a stand-in macOS SDK whose Catalyst
  version map comes from the workload's `Versions.plist`, and `apple-tools install-workload
  --platforms maccatalyst`. CI builds IBTest for Catalyst on all three hosts and runs it on a Mac.
- **Signing Mac Catalyst apps with nested code** (app extensions, frameworks) with a certificate:
  CodeResources records each nested bundle's designated requirement, as codesign does.
- **`.dSYM` bundles:** the `dsymutil` stand-in builds them from the linker's debug map and the
  object files' DWARF. `atos` and lldb give the same results as with Apple's dsymutil.
- **`strip`:** removes the debug map (and the build machine's paths in it), local symbols and
  unneeded exports, byte for byte as Apple's strip does; apps are less than half the size.
- `.ipa` files get no `Symbols` folder (`IpaIncludeSymbols` is turned off): Xcode's `symbols`
  tool makes it.
- `apple-tools doctor` reports the Mac Catalyst workload.

## 0.6.0

- Mac Catalyst, stage 1: build, package and sign `net*-maccatalyst` apps with these tools on a Mac.

## 0.5.0

- App extensions: `.appex` bundles are built, embedded, signed and sealed in the app as codesign
  does.

## 0.4.1

- Ad hoc signatures byte-identical to Apple's codesign.

## 0.4.0

- Universal simulator apps: `lipo`, and signing every architecture of a universal binary.

## 0.3.0

- `Majorsilence.AppleTools` becomes the iOS MSBuild SDK (`<Sdk Name="Majorsilence.AppleTools" />`),
  with the targets moved in from AotAnywhere and `AppleTools*` property names.

## 0.2.0

- The `apple-tools` .NET tool: `doctor`, `install-workload`, `signing-request`, `signing-import`,
  `profile-dump`.

## 0.1.0

- The Xcode-tool replacements, packaged for NuGet, with CI on Linux, Windows and macOS.
