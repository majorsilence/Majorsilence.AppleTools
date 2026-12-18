# Getting started: iOS apps from Linux, Windows or macOS

This guide sets up a machine to build .NET iOS apps (`net10.0-ios` or `net11.0-ios`, Native AOT) without Xcode,
for the simulator and for your own devices. These are **local development builds**: App Store
and TestFlight builds still need a Mac with Xcode.

Two packages do the work: the `Majorsilence.AppleTools` MSBuild SDK, which a project references
to build, and the `apple-tools` command, which gets the machine ready and makes the signing files
a device build needs. The [reference](reference.md) has the details.

## 1. Install the .NET SDK and apple-tools

Install the .NET 10 or .NET 11 SDK from <https://dot.net>. The iOS workload installed in step 2
is the one for that SDK: with the .NET 11 SDK, target `net11.0-ios`. Its workload builds
`net10.0-ios` apps with iOS SDK 26.0 only, which off a Mac can't compile storyboards or asset
catalogs. To keep `net10.0-ios`, use the .NET 10 SDK (pin it in `global.json`). Then:

```sh
dotnet tool install -g Majorsilence.AppleTools.Cli
apple-tools help
```

## 2. Install the iOS workload

| Host | Command |
| --- | --- |
| Linux | `apple-tools install-workload` (`dotnet workload install ios` refuses Linux) |
| Windows, macOS | `dotnet workload install ios`, or `apple-tools install-workload` |

`apple-tools install-workload` takes a version (`apple-tools install-workload 26.5.10318`) and
writes into the .NET install that `dotnet` runs from, so that install must be writable: on Linux,
a distribution's `/usr/share/dotnet` needs `sudo`, or install .NET for your user with
[`dotnet-install.sh`](https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script) and
pass its `dotnet` with `--dotnet`. Later `dotnet workload` commands can remove the packs as
unused, because no workload is recorded as installed; run `install-workload` again if that
happens.

Off a Mac, apps with storyboards or asset catalogs need iOS workload **26.5 or later**.

For Mac Catalyst apps, install that workload too: `apple-tools install-workload --platforms
ios,maccatalyst` (or `dotnet workload install maccatalyst` on Windows and macOS). See
[Mac Catalyst](reference.md#mac-catalyst). For .NET MAUI apps add `maui`: `apple-tools
install-workload --platforms ios,maui` (on Linux `dotnet workload install maui-ios` refuses to
run too).

## 3. Check the machine

```sh
apple-tools doctor
```

```
[info] host: Ubuntu 24.04 LTS (linux-x64), running on .NET 10.0.14
[ ok ] .NET: SDK 10.0.404 at /home/me/.dotnet
[ ok ] iOS workload: iOS SDK 27.0.10722 (Microsoft.iOS.Sdk.net10.0_27.0)
[info] zig: not found yet. Builds restore their own (the Vezel.Zig.Toolsets package) on first restore; ...
[info] signing: no --p12 or --profile given: not checked. ...
[info] devices: no device tools on PATH ...
Ready.
```

Anything marked `[FAIL]` says what to install or change. Zig is restored by the first build, so a
missing zig is not a problem.

## 4. Build for the simulator

Add the SDK to the app's project file:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <Sdk Name="Majorsilence.AppleTools" Version="0.8.0" />
  <PropertyGroup>
    <TargetFramework>net10.0-ios</TargetFramework>
  </PropertyGroup>
</Project>
```

```sh
dotnet build -c Release -r iossimulator-arm64
```

The app is compiled with Native AOT (the only way off a Mac); the SDK turns it on.

The iOS simulator only runs on a Mac, so from Linux or Windows copy the `.app` to one to try it.
Device builds (below) run on your iPhone or iPad directly.

## 5. Signing for your devices

A device build needs an Apple Development certificate (as a `.p12`) and a development
provisioning profile.

**With a paid developer account, in one step:** make an App Store Connect API key (App Store
Connect > Users and Access > Integrations > App Store Connect API, role Developer or higher;
download `AuthKey_<id>.p8` and note the key ID and issuer ID), connect the device, then:

```sh
apple-tools provision --key-id <key id> --issuer-id <issuer id> --key AuthKey_<id>.p8 \
  --bundle-id com.example.myapp --out signing
```

It makes a new Apple Development certificate (or uses yours: `--p12 dev.p12 --password-file
dev.p12.password`), registers the app ID and the connected device (or `--udid <udid>`), and writes
`signing/dev.p12`, its password file and a development profile for every device on the account,
then prints the build command. Run it again after adding a device. The key can change your
account, so keep the `.p8` private.

**Without an API key** (or with a free account, whose profiles only Xcode can make), by hand,
still without a Mac's Keychain Access:

1. **Make a key and a certificate signing request.**

   ```sh
   printf '%s\n' 'a password for the key' > key.password
   apple-tools signing-request --name "Your Name" --email you@example.com \
     --key dev.key.pem --csr dev.certSigningRequest --key-password-file key.password
   ```

   `dev.key.pem` is your private key: it is written readable only by you, and encrypted when you
   pass `--key-password-file`. Keep it; the certificate is useless without it.

2. **Get the certificate.** At
   [developer.apple.com → Certificates → +](https://developer.apple.com/account/resources/certificates/add),
   choose **Apple Development**, upload `dev.certSigningRequest`, and download the certificate
   (`development.cer`).

3. **Make the `.p12`.**

   ```sh
   printf '%s\n' 'a password for the p12' > dev.p12.password
   apple-tools signing-import --key dev.key.pem --key-password-file key.password \
     --cert development.cer --out dev.p12 --password-file dev.p12.password
   ```

4. **Register your device and make a profile.** Add the device's UDID under
   [Devices](https://developer.apple.com/account/resources/devices/list), then under
   [Profiles → +](https://developer.apple.com/account/resources/profiles/add) choose
   **iOS App Development**, pick the app ID (or a wildcard one), the certificate from step 2 and
   the device, and download the `.mobileprovision`.

5. **Check that they belong together.**

   ```sh
   apple-tools profile-dump MyApp_Development.mobileprovision \
     --p12 dev.p12 --password-file dev.p12.password --bundle-id com.example.myapp
   ```

   It lists the profile's team, app ID, certificates, devices and entitlements, and says whether
   the certificate can sign the app with it. `apple-tools doctor` takes the same options.

6. **Build.**

   ```sh
   dotnet publish -c Release -r ios-arm64 \
     -p:AppleToolsSignP12File=dev.p12 \
     -p:AppleToolsSignP12PasswordFile=dev.p12.password \
     -p:AppleToolsProvisioningProfile=MyApp_Development.mobileprovision
   ```

   The `.ipa` is under `bin/Release/net10.0-ios/ios-arm64/publish/`.

## 6. Install and run

`dotnet run` builds the app, installs it and starts it, with its output in the terminal:

```sh
dotnet run -c Release -r ios-arm64 \
  -p:AppleToolsSignP12File=dev.p12 -p:AppleToolsSignP12PasswordFile=dev.p12.password \
  -p:AppleToolsProvisioningProfile=dev.mobileprovision
```

It installs on the connected iPhone or iPad (with several, pick one: `dotnet run --device <udid>`,
or `-p:AppleToolsDevice=<udid>`). A simulator build (`-r iossimulator-arm64`) runs in the iOS
simulator, which only exists on a Mac with Xcode.

Talking to the device needs a device tool, used if installed:
[pymobiledevice3](https://github.com/doronz88/pymobiledevice3) (`pipx install pymobiledevice3`;
the only one that can start apps on iOS 17 and later off a Mac, through a tunnel it opens with
`sudo pymobiledevice3 remote tunneld`), [libimobiledevice](https://libimobiledevice.org/)
(`ideviceinstaller`, packaged for most Linux distributions and Homebrew; installs on any iOS
version, starts apps only before iOS 17), or on a Mac Xcode's `devicectl`. On Windows,
pymobiledevice3 and libimobiledevice need Apple's device drivers, which iTunes or the Apple Devices
app installs. The same is available directly:

```sh
apple-tools device list                         # connected devices
apple-tools device run bin/.../MyApp.app        # install and start (.app or .ipa)
apple-tools device install MyApp.ipa
apple-tools device launch com.example.myapp --console
apple-tools device log                          # the device's log
```

## What isn't supported

Metal shaders, Core ML models, SceneKit assets and texture atlases need Apple's own compilers; a project that uses them stops with an error naming the item.

Code that only works on Mono doesn't run: the app is Native AOT, so `UseInterpreter` has no effect,
and code the build warns about with IL3050 (dynamic code, `Reflection.Emit`) or that calls
`Assembly.GetCallingAssembly()` throws `PlatformNotSupportedException` when it runs; see
[Native AOT](reference.md#native-aot). macOS apps (`net10.0-macos`) aren't supported. The [reference](reference.md#whats-covered) lists what the storyboard and
asset catalog compilers cover.
