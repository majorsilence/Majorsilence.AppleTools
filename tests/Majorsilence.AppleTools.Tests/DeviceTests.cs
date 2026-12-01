using System.IO.Compression;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// apple-tools device: the arguments given to each device tool and how their answers are read.
// The tools themselves (devicectl, pymobiledevice3, libimobiledevice) are not run here.
public class DeviceTests
{
    static readonly Device.Tools AllTools = new()
    {
        Xcrun = "/usr/bin/xcrun",
        Pymobiledevice3 = "pymobiledevice3",
        IdeviceId = "idevice_id",
        IdeviceInfo = "ideviceinfo",
        IdeviceInstaller = "ideviceinstaller",
        IdeviceDebug = "idevicedebug",
        IdeviceSyslog = "idevicesyslog",
    };

    [Test]
    public async Task DevicectlListKeepsPhysicalDevices()
    {
        const string json = """
            {"result":{"devices":[
              {"hardwareProperties":{"reality":"physical","udid":"00008140-0011"},"deviceProperties":{"name":"Phone","osVersionNumber":"18.2"}},
              {"hardwareProperties":{"reality":"simulated","udid":"SIM"},"deviceProperties":{"name":"Sim","osVersionNumber":"26.0"}}
            ]}}
            """;
        var devices = Device.ParseDevicectl(json);
        await Assert.That(devices.Single()).IsEqualTo(new Device.Info("00008140-0011", "Phone", "18.2", Device.Backend.Devicectl));
    }

    [Test]
    public async Task Pymobiledevice3ListsEachDeviceOnce()
    {
        const string json = """
            [{"UniqueDeviceID":"U1","DeviceName":"Phone","ProductVersion":"17.4","ConnectionType":"USB"},
             {"UniqueDeviceID":"U1","DeviceName":"Phone","ProductVersion":"17.4","ConnectionType":"Network"}]
            """;
        await Assert.That(Device.ParsePymobiledevice3(json).Single().Udid).IsEqualTo("U1");
    }

    [Test]
    public async Task PicksTheOnlyDeviceOrTheOneAskedFor()
    {
        var a = new Device.Info("A", "a", "17.0", Device.Backend.Pymobiledevice3);
        var b = new Device.Info("B", "b", "16.0", Device.Backend.Pymobiledevice3);
        await Assert.That(Device.Pick([a], null)).IsEqualTo(a);
        await Assert.That(Device.Pick([a, b], "b")).IsEqualTo(b);
        await Assert.That(() => Device.Pick([a, b], null)).Throws<AppleToolException>();
        await Assert.That(() => Device.Pick([], null)).Throws<AppleToolException>();
    }

    [Test]
    public async Task EachBackendGetsItsOwnArguments()
    {
        var ios18 = new Device.Info("U", "Phone", "18.1", Device.Backend.Pymobiledevice3);
        var ios16 = ios18 with { OsVersion = "16.7" };

        await Assert.That(Device.InstallCommand(AllTools, ios18 with { Backend = Device.Backend.Devicectl }, "/a/App.app").Args)
            .IsEquivalentTo(new[] { "devicectl", "device", "install", "app", "--device", "U", "/a/App.app" });
        await Assert.That(Device.InstallCommand(AllTools, ios18, "/a/App.ipa").Args)
            .IsEquivalentTo(new[] { "apps", "install", "--udid", "U", "/a/App.ipa" });
        await Assert.That(Device.InstallCommand(AllTools, ios18 with { Backend = Device.Backend.Libimobiledevice }, "/a/App.ipa").Args)
            .IsEquivalentTo(new[] { "-u", "U", "-i", "/a/App.ipa" });

        // iOS 17 put the developer services behind a tunnel: pymobiledevice3 goes through it,
        // libimobiledevice can't, and says what to do instead.
        await Assert.That(Device.LaunchCommand(AllTools, ios18, "com.x", false).Args)
            .IsEquivalentTo(new[] { "developer", "dvt", "launch", "--tunnel", "U", "com.x" });
        await Assert.That(Device.LaunchCommand(AllTools, ios16, "com.x", false).Args)
            .IsEquivalentTo(new[] { "developer", "dvt", "launch", "--udid", "U", "com.x" });
        await Assert.That(Device.LaunchCommand(AllTools, ios16 with { Backend = Device.Backend.Libimobiledevice }, "com.x", false).Args)
            .IsEquivalentTo(new[] { "-u", "U", "run", "com.x" });
        await Assert.That(() => Device.LaunchCommand(AllTools, ios18 with { Backend = Device.Backend.Libimobiledevice }, "com.x", false))
            .Throws<AppleToolException>();
        await Assert.That(Device.LaunchCommand(AllTools, ios18 with { Backend = Device.Backend.Devicectl }, "com.x", true).Args)
            .Contains("--console");
    }

    [Test]
    public async Task NoDeviceToolNamesWhatToInstall()
    {
        var ex = Assert.Throws<AppleToolException>(() => Device.Backends(new Device.Tools(), null));
        await Assert.That(ex.Message).Contains("pymobiledevice3");
        await Assert.That(ex.Message).Contains("libimobiledevice");
    }

    static string App(string platform)
    {
        string app = Path.Combine(Directory.CreateTempSubdirectory("device-app-").FullName, "Demo.app");
        Directory.CreateDirectory(app);
        File.WriteAllBytes(Path.Combine(app, "Info.plist"), Plist.WriteXml(new Dictionary<string, object>
        {
            ["CFBundleIdentifier"] = "com.example.demo",
            ["CFBundleExecutable"] = "Demo",
            ["DTPlatformName"] = platform,
        }));
        File.WriteAllBytes(Path.Combine(app, "Demo"), DeviceSigningTests.Executable(2, reserveSignature: true));
        return app;
    }

    [Test]
    public async Task RunInstallsThenStartsWithTheBundleId()
    {
        string app = App("iphoneos");
        var calls = new List<string>();
        Device.Runner fake = (tool, args, _) =>
        {
            calls.Add(tool + " " + string.Join(' ', args));
            return args is ["usbmux", "list"]
                ? (0, """[{"UniqueDeviceID":"U1","DeviceName":"Phone","ProductVersion":"18.0"}]""", "")
                : (0, "", "");
        };
        var tools = new Device.Tools { Pymobiledevice3 = "pymobiledevice3" };

        int exit = Device.Command(["run", app], tools, fake, TextWriter.Null);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(calls).IsEquivalentTo(new[]
        {
            "pymobiledevice3 usbmux list",
            $"pymobiledevice3 apps install --udid U1 {Path.GetFullPath(app)}",
            "pymobiledevice3 developer dvt launch --tunnel U1 com.example.demo",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task LibimobiledeviceGetsAnIpaWithExecutableModes()
    {
        string app = App("iphoneos");
        string ipa = Device.Installable(app, Device.Backend.Libimobiledevice);

        using var zip = ZipFile.OpenRead(ipa);
        var exe = zip.GetEntry("Payload/Demo.app/Demo")!;
        await Assert.That((exe.ExternalAttributes >> 16) & 0x1ff).IsEqualTo(0x1ed); // 0755
        await Assert.That(Device.BundleId(ipa)).IsEqualTo("com.example.demo");
        // The other tools take the .app folder itself.
        await Assert.That(Device.Installable(app, Device.Backend.Pymobiledevice3)).IsEqualTo(Path.GetFullPath(app));
    }

    [Test]
    public async Task SimulatorBuildsAreRecognised()
    {
        await Assert.That(Device.IsSimulatorApp(App("iphonesimulator"))).IsTrue();
        await Assert.That(Device.IsSimulatorApp(App("iphoneos"))).IsFalse();
    }

    [Test]
    public async Task SimulatorPickPrefersBootedThenNewestIphone()
    {
        const string json = """
            {"devices":{
              "com.apple.CoreSimulator.SimRuntime.iOS-26-0":[{"udid":"A","name":"iPhone 17","state":"Shutdown","isAvailable":true}],
              "com.apple.CoreSimulator.SimRuntime.iOS-27-0":[{"udid":"B","name":"iPhone 18","state":"Shutdown","isAvailable":true},
                                                            {"udid":"C","name":"iPad Air","state":"Shutdown","isAvailable":true}],
              "com.apple.CoreSimulator.SimRuntime.watchOS-12-0":[{"udid":"W","name":"Watch","state":"Booted","isAvailable":true}]
            }}
            """;
        var sims = Simulator.ParseList(json);
        await Assert.That(sims.Select(s => s.Udid)).DoesNotContain("W");
        await Assert.That(Simulator.Pick(sims, null).Udid).IsEqualTo("B");
        var booted = sims.Select(s => s.Udid == "A" ? s with { Booted = true } : s).ToList();
        await Assert.That(Simulator.Pick(booted, null).Udid).IsEqualTo("A");
    }
}
