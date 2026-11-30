# Getting started: iOS apps from Linux, Windows or macOS

This guide sets up a machine to build .NET iOS apps (`net10.0-ios`, Native AOT) without Xcode,
for the simulator and for your own devices. These are **local development builds**: App Store
and TestFlight builds still need a Mac with Xcode.

Two packages do the work: the `Majorsilence.AppleTools` MSBuild SDK, which a project references
to build, and the `apple-tools` command, which gets the machine ready and makes the signing files
a device build needs. The [reference](reference.md) has the details.

## 1. Install the .NET 10 SDK and apple-tools

Install the .NET 10 SDK from <https://dot.net>, then:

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
[Mac Catalyst](reference.md#mac-catalyst).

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
  <Sdk Name="Majorsilence.AppleTools" Version="0.3.0" />
  <PropertyGroup>
    <TargetFramework>net10.0-ios</TargetFramework>
    <PublishAot>true</PublishAot>
  </PropertyGroup>
</Project>
```

```sh
dotnet build -c Release -r iossimulator-arm64 -p:PublishAot=true -p:_IsPublishing=true
```

The iOS simulator only runs on a Mac, so from Linux or Windows copy the `.app` to one to try it.
Device builds (below) run on your iPhone or iPad directly.

## 5. Signing for your devices

A device build needs an Apple Development certificate (as a `.p12`) and a development
provisioning profile. Without a Mac's Keychain Access:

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

## 6. Install on a device

Until `apple-tools` installs apps itself, use
[libimobiledevice](https://libimobiledevice.org/) (`ideviceinstaller -i MyApp.ipa`, packaged for
most Linux distributions and Homebrew) or [pymobiledevice3](https://github.com/doronz88/pymobiledevice3)
(`pymobiledevice3 apps install MyApp.ipa`). On Windows, both need Apple's device drivers, which
iTunes or the Apple Devices app installs.

## What isn't supported

Metal shaders, Core ML models, SceneKit assets, texture atlases and `.dSYM` bundles need Apple's
own compilers; a project that uses them stops with an error naming the item. The [reference](reference.md#whats-covered) lists what the storyboard and
asset catalog compilers cover.
