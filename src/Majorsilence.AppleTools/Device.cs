using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace Majorsilence.AppleTools;

/// <summary>
/// Installs and starts apps on a connected iPhone or iPad from any host, through a device tool
/// that is already installed: Xcode's devicectl (on a Mac with Xcode), pymobiledevice3, or
/// libimobiledevice. They talk to the device; this picks one, gives it the right arguments and
/// reads its answers, so `apple-tools device ...` and the AppleToolsRun target work the same way
/// everywhere.
/// </summary>
public static class Device
{
    public enum Backend { Devicectl, Pymobiledevice3, Libimobiledevice }

    public sealed record Info(string Udid, string Name, string OsVersion, Backend Backend);

    /// <summary>Runs a program and returns its exit code, standard output and standard error.</summary>
    public delegate (int ExitCode, string Stdout, string Stderr) Runner(string fileName, IReadOnlyList<string> arguments, bool interactive);

    public static (int, string, string) RunProcess(string fileName, IReadOnlyList<string> arguments, bool interactive)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = !interactive, RedirectStandardError = !interactive };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new AppleToolException($"apple-tools: could not start '{fileName}'.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (-1, "", $"'{fileName}' could not be started.");
        }
        using (p)
        {
            if (interactive)
            {
                p.WaitForExit();
                return (p.ExitCode, "", "");
            }
            var stderr = p.StandardError.ReadToEndAsync();
            string stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, stdout, stderr.Result);
        }
    }

    /// <summary>Where the device tools are: a program name on PATH, or null when not installed.</summary>
    public sealed class Tools
    {
        public string? Xcrun { get; init; }
        public string? Pymobiledevice3 { get; init; }
        public string? IdeviceId { get; init; }
        public string? IdeviceInfo { get; init; }
        public string? IdeviceInstaller { get; init; }
        public string? IdeviceDebug { get; init; }
        public string? IdeviceSyslog { get; init; }

        public static Tools Find()
        {
            static string? Which(string name) => Doctor.FindOnPath(OperatingSystem.IsWindows() ? name + ".exe" : name);
            return new Tools
            {
                // Apple's xcrun, not the build's stand-in: devicectl comes with Xcode.
                Xcrun = OperatingSystem.IsMacOS() && File.Exists("/usr/bin/xcrun") ? "/usr/bin/xcrun" : null,
                Pymobiledevice3 = Which("pymobiledevice3"),
                IdeviceId = Which("idevice_id"),
                IdeviceInfo = Which("ideviceinfo"),
                IdeviceInstaller = Which("ideviceinstaller"),
                IdeviceDebug = Which("idevicedebug"),
                IdeviceSyslog = Which("idevicesyslog"),
            };
        }

        public bool Has(Backend b) => b switch
        {
            Backend.Devicectl => Xcrun is not null,
            Backend.Pymobiledevice3 => Pymobiledevice3 is not null,
            _ => IdeviceId is not null && IdeviceInstaller is not null,
        };
    }

    public const string InstallHelp =
        "No device tool found. Install one: pymobiledevice3 (`pipx install pymobiledevice3`; it can also start apps on iOS 17 and later), " +
        "or libimobiledevice (`apt install libimobiledevice-utils ideviceinstaller`, `brew install libimobiledevice ideviceinstaller`). " +
        "On Windows both need Apple's device drivers (from iTunes or the Apple Devices app). On a Mac, Xcode's devicectl is used when Xcode is installed.";

    /// <summary>The backends to try, in order: the one asked for, else every installed one.</summary>
    public static List<Backend> Backends(Tools tools, Backend? requested)
    {
        if (requested is Backend r)
            return tools.Has(r) ? [r] : throw new AppleToolException($"apple-tools: the {Name(r)} device tool is not installed. {InstallHelp}");
        var found = new[] { Backend.Devicectl, Backend.Pymobiledevice3, Backend.Libimobiledevice }.Where(tools.Has).ToList();
        return found.Count > 0 ? found : throw new AppleToolException("apple-tools: " + InstallHelp);
    }

    public static string Name(Backend b) => b switch
    {
        Backend.Devicectl => "devicectl",
        Backend.Pymobiledevice3 => "pymobiledevice3",
        _ => "libimobiledevice",
    };

    /// <summary>Connected physical devices (simulators are not listed).</summary>
    public static List<Info> List(Tools tools, Backend backend, Runner run)
    {
        switch (backend)
        {
            case Backend.Devicectl:
            {
                string json = Path.Combine(Path.GetTempPath(), "apple-tools-devices-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    Check(run(tools.Xcrun!, ["devicectl", "list", "devices", "--json-output", json, "--quiet"], false), "devicectl list devices");
                    return ParseDevicectl(File.ReadAllText(json));
                }
                finally
                {
                    File.Delete(json);
                }
            }
            case Backend.Pymobiledevice3:
                return ParsePymobiledevice3(Check(run(tools.Pymobiledevice3!, ["usbmux", "list"], false), "pymobiledevice3 usbmux list"));
            default:
            {
                var devices = new List<Info>();
                foreach (string udid in Check(run(tools.IdeviceId!, ["-l"], false), "idevice_id -l").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct())
                {
                    string Key(string key) => tools.IdeviceInfo is null ? "" : run(tools.IdeviceInfo, ["-u", udid, "-k", key], false).Stdout.Trim();
                    devices.Add(new Info(udid, Key("DeviceName"), Key("ProductVersion"), Backend.Libimobiledevice));
                }
                return devices;
            }
        }
    }

    public static List<Info> ParseDevicectl(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var devices = new List<Info>();
        if (!doc.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("devices", out var list))
            return devices;
        foreach (var d in list.EnumerateArray())
        {
            var hw = d.GetProperty("hardwareProperties");
            if (hw.TryGetProperty("reality", out var reality) && reality.GetString() != "physical")
                continue;
            string udid = hw.TryGetProperty("udid", out var u) ? u.GetString() ?? "" : "";
            var props = d.GetProperty("deviceProperties");
            devices.Add(new Info(udid,
                props.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                props.TryGetProperty("osVersionNumber", out var v) ? v.GetString() ?? "" : "",
                Backend.Devicectl));
        }
        return devices;
    }

    public static List<Info> ParsePymobiledevice3(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var devices = new List<Info>();
        foreach (var d in doc.RootElement.EnumerateArray())
        {
            string Get(string k) => d.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
            string udid = Get("UniqueDeviceID");
            if (udid.Length == 0 || devices.Any(x => x.Udid == udid)) // listed once per connection (USB, network)
                continue;
            devices.Add(new Info(udid, Get("DeviceName"), Get("ProductVersion"), Backend.Pymobiledevice3));
        }
        return devices;
    }

    /// <summary>The device to use: the one asked for, or the only one connected.</summary>
    public static Info Pick(List<Info> devices, string? udid)
    {
        if (udid is not null)
            return devices.FirstOrDefault(d => d.Udid.Equals(udid, StringComparison.OrdinalIgnoreCase))
                ?? throw new AppleToolException($"apple-tools: no connected device {udid}. Connected: {Describe(devices)}");
        return devices.Count switch
        {
            0 => throw new AppleToolException("apple-tools: no device connected. Connect an iPhone or iPad by USB, unlock it and trust this computer."),
            1 => devices[0],
            _ => throw new AppleToolException($"apple-tools: several devices are connected; pick one with --udid: {Describe(devices)}"),
        };
    }

    static string Describe(List<Info> devices) => devices.Count == 0 ? "none" : string.Join(", ", devices.Select(d => $"{d.Udid} ({d.Name}, iOS {d.OsVersion})"));

    /// <summary>The arguments that install <paramref name="app"/> (a .app folder or an .ipa).</summary>
    public static (string Tool, List<string> Args) InstallCommand(Tools tools, Info device, string app) => device.Backend switch
    {
        Backend.Devicectl => (tools.Xcrun!, ["devicectl", "device", "install", "app", "--device", device.Udid, app]),
        Backend.Pymobiledevice3 => (tools.Pymobiledevice3!, ["apps", "install", "--udid", device.Udid, app]),
        _ => (tools.IdeviceInstaller!, ["-u", device.Udid, "-i", app]),
    };

    /// <summary>The arguments that start an installed app. pymobiledevice3 reaches iOS 17's developer services through a tunnel.</summary>
    public static (string Tool, List<string> Args) LaunchCommand(Tools tools, Info device, string bundleId, bool console) => device.Backend switch
    {
        Backend.Devicectl => (tools.Xcrun!, ["devicectl", "device", "process", "launch", "--device", device.Udid, .. (console ? new[] { "--console" } : []), "--terminate-existing", bundleId]),
        Backend.Pymobiledevice3 => (tools.Pymobiledevice3!, ["developer", "dvt", "launch", .. (MajorVersion(device.OsVersion) >= 17 ? new[] { "--tunnel", device.Udid } : ["--udid", device.Udid]), bundleId]),
        _ => MajorVersion(device.OsVersion) >= 17
            ? throw new AppleToolException($"apple-tools: libimobiledevice cannot start apps on iOS {device.OsVersion} (iOS 17 moved the developer services behind a tunnel). Install pymobiledevice3, run `sudo pymobiledevice3 remote tunneld` once, and try again; the app is installed, so it can also be opened on the device.")
            : (tools.IdeviceDebug ?? throw new AppleToolException("apple-tools: idevicedebug (libimobiledevice) is not installed."), ["-u", device.Udid, "run", bundleId]),
    };

    public static (string Tool, List<string> Args) LogCommand(Tools tools, Info device) => device.Backend switch
    {
        Backend.Devicectl => throw new AppleToolException("apple-tools: devicectl has no system log; use `apple-tools device launch --console`, or install pymobiledevice3 or libimobiledevice."),
        Backend.Pymobiledevice3 => (tools.Pymobiledevice3!, ["syslog", "live", "--udid", device.Udid]),
        _ => (tools.IdeviceSyslog ?? throw new AppleToolException("apple-tools: idevicesyslog (libimobiledevice) is not installed."), ["-u", device.Udid]),
    };

    static int MajorVersion(string version) => int.TryParse(version.Split('.')[0], out int v) ? v : 0;

    /// <summary>
    /// The thing to install: libimobiledevice's ideviceinstaller takes an .ipa, so a .app folder is
    /// packed into one (Payload/X.app, executables 0755) in a temporary folder.
    /// </summary>
    public static string Installable(string app, Backend backend)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(app));
        if (!Directory.Exists(full) && !File.Exists(full))
            throw new AppleToolException($"apple-tools: '{app}' does not exist.");
        if (backend != Backend.Libimobiledevice || File.Exists(full))
            return full;
        string ipa = Path.Combine(Path.GetTempPath(), "apple-tools-" + Guid.NewGuid().ToString("N"), Path.GetFileNameWithoutExtension(full) + ".ipa");
        Directory.CreateDirectory(Path.GetDirectoryName(ipa)!);
        using (var zip = ZipFile.Open(ipa, ZipArchiveMode.Create))
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(Path.GetDirectoryName(full)!, file).Replace('\\', '/');
                zip.CreateEntryFromFile(file, "Payload/" + rel, CompressionLevel.Optimal);
            }
        }
        ZipTool.FixModes(ipa);
        return ipa;
    }

    /// <summary>The bundle identifier of a .app folder or an .ipa.</summary>
    public static string BundleId(string app)
    {
        byte[] info;
        if (Directory.Exists(app))
        {
            string plist = File.Exists(Path.Combine(app, "Info.plist")) ? Path.Combine(app, "Info.plist") : Path.Combine(app, "Contents", "Info.plist");
            info = File.ReadAllBytes(plist);
        }
        else
        {
            using var zip = ZipFile.OpenRead(app);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Count(c => c == '/') == 2 && e.FullName.StartsWith("Payload/", StringComparison.Ordinal) && e.FullName.EndsWith(".app/Info.plist", StringComparison.Ordinal))
                ?? throw new AppleToolException($"apple-tools: '{app}' has no Payload/*.app/Info.plist.");
            using var s = entry.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            info = m.ToArray();
        }
        return Plist.ReadDictionary(info).GetValueOrDefault("CFBundleIdentifier") as string
            ?? throw new AppleToolException($"apple-tools: '{app}' has no CFBundleIdentifier.");
    }

    // A Mac Catalyst app runs here, on a Mac; it has to be copied to one otherwise.
    static int RunMacApp(string app, Runner run)
    {
        if (!OperatingSystem.IsMacOS())
            throw new AppleToolException("apple-tools: Mac Catalyst apps run on a Mac. Copy the .app there (keeping file modes: a .tar.gz or ditto) and open it.");
        var info = Plist.ReadDictionary(File.ReadAllBytes(Path.Combine(app, "Contents", "Info.plist")));
        string exe = Path.Combine(app, "Contents", "MacOS", info.GetValueOrDefault("CFBundleExecutable") as string
            ?? throw new AppleToolException($"apple-tools: '{app}' has no CFBundleExecutable."));
        return run(exe, [], true).ExitCode;
    }

    /// <summary>Whether a .app folder was built for the iOS simulator (its DTPlatformName).</summary>
    public static bool IsSimulatorApp(string app) =>
        Directory.Exists(app) && File.Exists(Path.Combine(app, "Info.plist"))
        && Plist.ReadDictionary(File.ReadAllBytes(Path.Combine(app, "Info.plist"))).GetValueOrDefault("DTPlatformName") as string == "iphonesimulator";

    internal static string Check((int ExitCode, string Stdout, string Stderr) r, string what) =>
        r.ExitCode == 0 ? r.Stdout : throw new AppleToolException($"apple-tools: {what} failed ({r.ExitCode}): {(r.Stderr.Length > 0 ? r.Stderr : r.Stdout).Trim()}");

    // ------------------------------------------------------------------ the command

    /// <summary>
    /// device list | install &lt;app&gt; | launch &lt;bundle id&gt; [--console] | run &lt;app&gt; [--console] | log
    ///        [--udid &lt;udid&gt;] [--backend devicectl|pymobiledevice3|libimobiledevice]
    /// </summary>
    public static int Command(List<string> args, Tools? found = null, Runner? runner = null, TextWriter? output = null)
    {
        var tools = found ?? Tools.Find();
        var run = runner ?? RunProcess;
        var o = output ?? Console.Out;
        if (args.Count == 0)
            throw new AppleToolException("usage: apple-tools device list | install <app> | launch <bundle id> | run <app> | log [--udid <udid>] [--backend <name>] [--console]");
        string verb = args[0];
        string? udid = null, target = null;
        Backend? backend = null;
        bool console = false, tsv = false, simulators = false;
        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--udid": udid = ++i < args.Count ? args[i] : throw new AppleToolException("apple-tools: --udid needs a value."); break;
                case "--backend":
                    string b = ++i < args.Count ? args[i] : throw new AppleToolException("apple-tools: --backend needs a value.");
                    backend = b switch
                    {
                        "devicectl" => Backend.Devicectl,
                        "pymobiledevice3" => Backend.Pymobiledevice3,
                        "libimobiledevice" => Backend.Libimobiledevice,
                        _ => throw new AppleToolException($"apple-tools: unknown device backend '{b}' (devicectl, pymobiledevice3, libimobiledevice)."),
                    };
                    break;
                case "--console": console = true; break;
                case "--tsv": tsv = true; break;
                case "--simulators": simulators = true; break;
                default:
                    if (args[i].StartsWith('-') || target is not null)
                        throw new AppleToolException($"apple-tools: unexpected argument '{args[i]}'.");
                    target = args[i];
                    break;
            }
        }

        // The device: from the first tool that sees it (or, without --udid, sees any). A tool that
        // fails to list is skipped, and its error reported if no other finds a device.
        Info Device()
        {
            var seen = new List<Info>();
            var errors = new List<string>();
            foreach (var b in Backends(tools, backend))
            {
                List<Info> devices;
                try
                {
                    devices = List(tools, b, run);
                }
                catch (Exception e) when (e is AppleToolException or JsonException or IOException)
                {
                    errors.Add(e.Message);
                    continue;
                }
                if (udid is null ? devices.Count > 0 : devices.Any(d => d.Udid.Equals(udid, StringComparison.OrdinalIgnoreCase)))
                    return Pick(devices, udid);
                seen.AddRange(devices);
            }
            if (seen.Count == 0 && errors.Count > 0)
                throw new AppleToolException(string.Join(Environment.NewLine, errors));
            return Pick(seen, udid);
        }

        int Exec((string Tool, List<string> Args) cmd, bool interactive = true)
        {
            var r = run(cmd.Tool, cmd.Args, interactive);
            if (r.ExitCode != 0)
                throw new AppleToolException($"apple-tools: {Path.GetFileName(cmd.Tool)} {string.Join(' ', cmd.Args.Take(3))} failed ({r.ExitCode}).{(r.Stderr.Length > 0 ? " " + r.Stderr.Trim() : "")}");
            return 0;
        }

        switch (verb)
        {
            case "list":
            {
                // --tsv: udid, name, OS version, Device|Simulator - for dotnet run's device choice.
                if (simulators)
                {
                    if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/xcrun"))
                        return 0;
                    var sims = Simulator.ParseList(Check(run("/usr/bin/xcrun", ["simctl", "list", "devices", "--json"], false), "simctl list devices"));
                    foreach (var sim in sims.OrderByDescending(x => x.Booted))
                        o.WriteLine(tsv ? $"{sim.Udid}\t{sim.Name}\t{sim.Runtime[(sim.Runtime.LastIndexOf("iOS-", StringComparison.Ordinal) + 4)..].Replace('-', '.')}\tSimulator"
                                        : $"{sim.Udid}  {sim.Name}{(sim.Booted ? " (booted)" : "")}");
                    return 0;
                }
                IEnumerable<Backend> backends;
                try
                {
                    backends = Backends(tools, backend);
                }
                catch (AppleToolException) when (tsv)
                {
                    return 0;
                }
                foreach (var b in backends)
                {
                    List<Info> devices;
                    try
                    {
                        devices = List(tools, b, run);
                    }
                    catch (Exception e) when (tsv && e is AppleToolException or JsonException or IOException)
                    {
                        continue;
                    }
                    foreach (var d in devices)
                        o.WriteLine(tsv ? $"{d.Udid}\t{d.Name}\t{d.OsVersion}\tDevice" : $"{d.Udid}  {d.Name}  iOS {d.OsVersion}  ({Name(d.Backend)})");
                    if (devices.Count > 0)
                        return 0;
                }
                if (!tsv)
                    o.WriteLine("No device connected.");
                return 0;
            }
            case "install":
            {
                string app = target ?? throw new AppleToolException("usage: apple-tools device install <App.app | App.ipa>");
                var d = Device();
                o.WriteLine($"Installing {Path.GetFileName(app)} on {d.Name} ({d.Udid}) with {Name(d.Backend)}...");
                return Exec(InstallCommand(tools, d, Installable(app, d.Backend)));
            }
            case "launch":
            {
                string id = target ?? throw new AppleToolException("usage: apple-tools device launch <bundle id>");
                var d = Device();
                return Exec(LaunchCommand(tools, d, id, console));
            }
            case "run":
            {
                string app = target ?? throw new AppleToolException("usage: apple-tools device run <App.app | App.ipa>");
                if (IsSimulatorApp(app))
                    return Simulator.Run(app, udid, console, run, o);
                if (BundleSigner.IsMacBundle(app))
                    return RunMacApp(app, run);
                var d = Device();
                string id = BundleId(app);
                o.WriteLine($"Installing {Path.GetFileName(app)} on {d.Name} ({d.Udid}) with {Name(d.Backend)}...");
                Exec(InstallCommand(tools, d, Installable(app, d.Backend)));
                o.WriteLine($"Starting {id}...");
                return Exec(LaunchCommand(tools, d, id, console));
            }
            case "log":
                return Exec(LogCommand(tools, Device()));
            default:
                throw new AppleToolException($"apple-tools: unknown device command '{verb}' (list, install, launch, run, log).");
        }
    }
}
