using System.Text.Json;

namespace Majorsilence.AppleTools;

/// <summary>
/// Runs a simulator build in the iOS simulator, which only exists on a Mac with Xcode: picks the
/// booted simulator (or boots the newest available iPhone), installs the app and starts it, with
/// Xcode's simctl.
/// </summary>
public static class Simulator
{
    public sealed record Sim(string Udid, string Name, string Runtime, bool Booted);

    public static List<Sim> ParseList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sims = new List<Sim>();
        foreach (var runtime in doc.RootElement.GetProperty("devices").EnumerateObject())
        {
            if (!runtime.Name.Contains(".SimRuntime.iOS-", StringComparison.Ordinal))
                continue;
            foreach (var d in runtime.Value.EnumerateArray())
            {
                if (d.TryGetProperty("isAvailable", out var a) && a.ValueKind == JsonValueKind.False)
                    continue;
                sims.Add(new Sim(d.GetProperty("udid").GetString()!, d.GetProperty("name").GetString()!, runtime.Name, d.GetProperty("state").GetString() == "Booted"));
            }
        }
        return sims;
    }

    /// <summary>The simulator to use: the one asked for, else a booted one, else the newest iOS runtime's first iPhone.</summary>
    public static Sim Pick(List<Sim> sims, string? udid)
    {
        if (udid is not null)
            return sims.FirstOrDefault(s => s.Udid.Equals(udid, StringComparison.OrdinalIgnoreCase))
                ?? throw new AppleToolException($"apple-tools: no iOS simulator {udid}.");
        return sims.FirstOrDefault(s => s.Booted)
            ?? sims.Where(s => s.Name.StartsWith("iPhone", StringComparison.Ordinal))
                   .OrderByDescending(s => RuntimeVersion(s.Runtime))
                   .FirstOrDefault()
            ?? throw new AppleToolException("apple-tools: no iOS simulator is available. Add one in Xcode (Window > Devices and Simulators).");
    }

    // "com.apple.CoreSimulator.SimRuntime.iOS-26-0" -> 26.0
    static Version RuntimeVersion(string runtime) =>
        Version.TryParse(runtime[(runtime.LastIndexOf("iOS-", StringComparison.Ordinal) + 4)..].Replace('-', '.') + (runtime.Count(c => c == '-') == 1 ? ".0" : ""), out var v) ? v : new Version(0, 0);

    public static int Run(string app, string? udid, bool console, Device.Runner run, TextWriter o)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/xcrun"))
            throw new AppleToolException("apple-tools: the iOS simulator only runs on a Mac with Xcode. Copy the .app to a Mac, or build for a device (-r ios-arm64) and use `apple-tools device run`.");
        const string xcrun = "/usr/bin/xcrun";
        var sim = Pick(ParseList(Device.Check(run(xcrun, ["simctl", "list", "devices", "--json"], false), "simctl list devices")), udid);
        if (!sim.Booted)
        {
            o.WriteLine($"Booting {sim.Name} ({sim.Udid})...");
            Device.Check(run(xcrun, ["simctl", "boot", sim.Udid], false), "simctl boot");
            run("/usr/bin/open", ["-a", "Simulator"], false);
        }
        string id = Device.BundleId(app);
        o.WriteLine($"Installing {Path.GetFileName(app)} on {sim.Name}...");
        Device.Check(run(xcrun, ["simctl", "install", sim.Udid, Path.GetFullPath(app)], false), "simctl install");
        o.WriteLine($"Starting {id}...");
        var r = run(xcrun, ["simctl", "launch", .. (console ? new[] { "--console-pty" } : []), "--terminate-running-process", sim.Udid, id], true);
        return r.ExitCode == 0 ? 0 : throw new AppleToolException($"apple-tools: simctl launch failed ({r.ExitCode}).");
    }
}
