# Changelog

Both packages, `Majorsilence.AppleTools` (the MSBuild SDK) and `Majorsilence.AppleTools.Cli` (the
`apple-tools` .NET tool), share a version number.

## Unreleased

- **`.dSYM` bundles built on Windows have debug information:** zig's linker writes the debug map's
  object paths with POSIX rules on every host, so on Windows an absolute input came out appended
  to the working directory (`C:\work\app/D:\...\x.o`) and dsymutil could open none of them. The
  stand-in now finds the intended path.
- dsymutil's warnings (object files it can't open) are build warnings: the workload logs the
  tool's output only when it fails, so a `.dSYM` without debug information went unnoticed.

## 0.7.0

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
