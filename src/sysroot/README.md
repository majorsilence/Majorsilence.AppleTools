# iOS linker stub sysroot

Mach-O linker stubs (`.tbd` files) for the iOS system libraries and frameworks, so that the
Majorsilence.AppleTools build targets can link `net*-ios` apps without Xcode's SDK
(`AppleToolsLinkStubs=true`, the default without an Xcode). Stubs only matter at link time; at run
time the real libraries on the device or simulator are loaded.

`src/sysroot-maccatalyst` holds the Mac Catalyst stubs, made the same way from the
Microsoft.MacCatalyst packs and MAUI's Catalyst interop library; the differences are listed at the
end.

**No Apple SDK file is used to make them.** `eng/generate-apple-ios-sysroot.cs` builds them from
the .NET packs and open-source rules, the way Microsoft.iOS's own bindings describe Apple's
libraries. The rules are in `IosStubs` (Majorsilence.AppleTools).

**Which symbols:** those an app can import:
- the undefined symbols of the iOS NativeAOT and Microsoft.iOS runtime packs' native libraries;
- the undefined symbols of well-known third-party static libraries: MAUI's Swift interop (MIT), and
  Firebase Analytics and Google App Measurement (Google's binaries, under the Firebase terms of
  service), and on iOS the Google Maps SDK (Google's binary, under the Google Maps Platform terms
  of service); only the names of the Apple symbols they import are read, and nothing of theirs is
  in the stubs. Their own frameworks get no stub, so an app links the real ones;
- Microsoft.iOS.dll's P/Invoke entry points, `[Field]` globals and wrapper classes;
- zig's libSystem list, and the C++ ABI's runtime entry points.

**Which library:**

| Symbols | Source |
| --- | --- |
| Functions and globals | The library the bindings name. Mono resolves each of those with `dlopen(path)` + `dlsym`, so the paths are exercised. |
| libSystem | zig's list (MIT) |
| libobjc, libc++, zlib, ICU, SQLite | Their open-source projects' API names and install names |
| Swift | The module the mangled name encodes. Swift 5.1's open-source Darwin overlays (the libraries iOS has shipped since 12.2) bind to `libswift<Module>`; other modules bind to whatever the inputs' own objects autolink (`-lswiftX` or `-framework X`). The one library split Swift's open source records (`_Builtin_float` out of `libswiftDarwin` in iOS 18, `magic-symbols-for-install-name.c`) is a `$ld$previous$` directive. |
| Objective-C classes | Listed under the framework their binding namespace names, as a hint only. See below. |

**Objective-C classes resolve at run time.** Microsoft.iOS never names a class's library: it
finds classes with `objc_getClass`. Classes also move between frameworks; `NSLayoutConstraint`
is in the UIKit namespace but implemented in Foundation. So at link time `StubLink` leaves class
references to dyld's flat lookup, which finds each class wherever it lives on the running iOS
version. The hint only keeps the class's framework linked. Every other undefined symbol is still
a link error.

**Versions:**
- Compatibility versions are 0.0.0. dyld only requires an installed library's to be at least the
  recorded one, so 0.0.0 always passes.
- Current versions are left out.
- `SDKSettings.json` carries only the SDK version the workload targets, which zig records in
  `LC_BUILD_VERSION`.

To regenerate (any host with zig on PATH, or pass `--zig`):

```sh
dotnet run eng/generate-apple-ios-sysroot.cs
```

Update the pinned pack versions in that script when new workload or runtime packs ship.

## Mac Catalyst

- Targets `arm64-maccatalyst` and `x86_64-maccatalyst`.
- Frameworks keep the install names the bindings use (`/System/Library/Frameworks/UIKit.framework/UIKit`).
  dyld loads the iOSSupport copy (`/System/iOSSupport/System/Library/Frameworks/...`) for a
  Catalyst process.
- The Swift overlays of iOS-flavoured frameworks (UIKit, and the iOS versions of MapKit, SceneKit
  and others: `StubPlatform.MacCatalyst`) are under `System/iOSSupport/usr/lib/swift`, where Mac
  Catalyst installs them; the link searches that folder first.
- `_Builtin_float` moved out of `libswiftDarwin` in Mac Catalyst 18, and Swift ships in Catalyst
  from 13.1.

Checked against Xcode 27's macOS SDK: 99.5% of the stubbed symbols are in the same library there,
and the rest are reached through a library that re-exports them (Foundation re-exports
CoreFoundation, AVFoundation re-exports AVFAudio). IBTest linked against these stubs loads the same
libraries as when linked against the SDK, and passes its self-tests.

These builds are for local development only; see the repository README.
