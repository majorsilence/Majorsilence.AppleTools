using System.Runtime.InteropServices;

namespace Majorsilence.AppleTools;

/// <summary>
/// Checks a machine before an iOS or Mac Catalyst build is tried there, and says what to fix: the
/// .NET SDK, the iOS and Mac Catalyst workload packs, zig, and (when given) the signing certificate and provisioning profile.
/// </summary>
public static class Doctor
{
    public enum Status { Ok, Info, Warn, Fail }

    public sealed record Finding(Status Status, string Area, string Message);

    public sealed record Options
    {
        public string Dotnet { get; init; } = DotnetInstall.DefaultHost();
        public string? Zig { get; init; }
        public string? P12 { get; init; }
        public string? P12PasswordFile { get; init; }
        public string? Profile { get; init; }
        public string? BundleId { get; init; }
    }

    /// <summary>Off a Mac, storyboards and asset catalogs need iOS SDK packs of this version or later.</summary>
    public static readonly Version MinimumOffMacSdk = new(26, 5);

    /// <summary>Certificates and profiles expiring within this many days get a warning.</summary>
    public const int ExpiryWarningDays = 30;

    public static List<Finding> Run(Options options)
    {
        var findings = new List<Finding>
        {
            new(Status.Info, "host", $"{RuntimeInformation.OSDescription} ({WorkloadInstaller.HostRid()}), running on .NET {Environment.Version}"),
        };

        var sdk = DotnetInstall.Find(options.Dotnet);
        if (sdk is null)
        {
            findings.Add(new(Status.Fail, ".NET", $"could not run '{options.Dotnet} --list-sdks'. Install the .NET 10 SDK (https://dot.net), or pass --dotnet <path to dotnet>."));
        }
        else
        {
            bool newEnough = Version.TryParse(sdk.Version.Split('-')[0], out var v) && v.Major >= 10;
            findings.Add(new(newEnough ? Status.Ok : Status.Fail, ".NET", newEnough
                ? $"SDK {sdk.Version} at {sdk.Root}"
                : $"SDK {sdk.Version} at {sdk.Root}: iOS Native AOT builds need the .NET 10 SDK or later."));
            findings.AddRange(CheckPacks(sdk.Root, OperatingSystem.IsMacOS()));
        }

        findings.Add(CheckZig(options.Zig));
        findings.AddRange(CheckSigning(options, DateTime.UtcNow));
        findings.Add(CheckDeviceTools());
        return findings;
    }

    /// <summary>The iOS SDK packs installed under <paramref name="dotnetRoot"/>/packs, newest last.</summary>
    public static List<(string Pack, string Version)> IosSdkPacks(string dotnetRoot) => SdkPacks(dotnetRoot, "Microsoft.iOS.Sdk");

    /// <summary>The SDK packs of one platform ("Microsoft.iOS.Sdk", "Microsoft.MacCatalyst.Sdk") under <paramref name="dotnetRoot"/>/packs, newest last.</summary>
    public static List<(string Pack, string Version)> SdkPacks(string dotnetRoot, string sdk)
    {
        string packs = Path.Combine(dotnetRoot, "packs");
        if (!Directory.Exists(packs))
            return [];
        return Directory.EnumerateDirectories(packs, sdk + "*")
            .Where(p => Path.GetFileName(p) == sdk || Path.GetFileName(p).StartsWith(sdk + ".net", StringComparison.Ordinal))
            .SelectMany(p => Directory.EnumerateDirectories(p).Select(v => (Pack: Path.GetFileName(p), Version: Path.GetFileName(v))))
            .Where(p => File.Exists(Path.Combine(packs, p.Pack, p.Version, "targets", sdk + ".targets"))
                        || Directory.Exists(Path.Combine(packs, p.Pack, p.Version, "tools")))
            .OrderBy(p => p.Version, WorkloadInstaller.VersionOrder.Instance)
            .ToList();
    }

    /// <summary>
    /// The iOS and Mac Catalyst workloads. A build needs one of them: with neither installed the iOS
    /// check fails; when only one is, the missing one is reported as information.
    /// </summary>
    public static IEnumerable<Finding> CheckPacks(string dotnetRoot, bool onMac)
    {
        bool ios = IosSdkPacks(dotnetRoot).Count > 0, catalyst = SdkPacks(dotnetRoot, "Microsoft.MacCatalyst.Sdk").Count > 0;
        foreach (var f in CheckIosPacks(dotnetRoot, onMac))
            yield return !ios && catalyst ? f with { Status = Status.Info } : f;
        yield return CheckCatalystPacks(dotnetRoot);
    }

    public static IEnumerable<Finding> CheckIosPacks(string dotnetRoot, bool onMac)
    {
        var packs = IosSdkPacks(dotnetRoot);
        string install = OperatingSystem.IsLinux()
            ? "Install it with `apple-tools install-workload` (`dotnet workload install ios` refuses Linux)."
            : "Install it with `dotnet workload install ios` or `apple-tools install-workload`.";
        if (packs.Count == 0)
        {
            yield return new(Status.Fail, "iOS workload", $"no iOS SDK pack under {Path.Combine(dotnetRoot, "packs")}. {install}");
            yield break;
        }
        var (pack, version, all) = Newest(packs);
        bool recent = Version.TryParse(string.Join('.', version.Split('.').Take(2)), out var v) && v >= MinimumOffMacSdk;
        if (!recent && !onMac)
            yield return new(Status.Warn, "iOS workload", $"newest iOS SDK pack is {version}{all}. Off a Mac, storyboards and asset catalogs need {MinimumOffMacSdk} or later; apps without them build. {install}");
        else
            yield return new(Status.Ok, "iOS workload", $"iOS SDK {version} ({pack}){all}");
    }

    /// <summary>The Mac Catalyst workload, which only Catalyst apps (net*-maccatalyst) need.</summary>
    public static Finding CheckCatalystPacks(string dotnetRoot)
    {
        var packs = SdkPacks(dotnetRoot, "Microsoft.MacCatalyst.Sdk");
        if (packs.Count == 0)
        {
            string install = OperatingSystem.IsLinux()
                ? "`apple-tools install-workload --platforms maccatalyst`"
                : "`dotnet workload install maccatalyst` or `apple-tools install-workload --platforms maccatalyst`";
            return new(Status.Info, "Mac Catalyst workload", $"not installed; only Mac Catalyst apps (net*-maccatalyst) need it. Install it with {install}.");
        }
        var (pack, version, all) = Newest(packs);
        return new(Status.Ok, "Mac Catalyst workload", $"Mac Catalyst SDK {version} ({pack}){all}");
    }

    // Newest by .NET version first ("Microsoft.iOS.Sdk.net10.0_27.0"), then by pack version; the
    // other versions installed for that .NET version.
    static (string Pack, string Version, string Others) Newest(List<(string Pack, string Version)> packs)
    {
        var newest = packs.OrderBy(p => Framework(p.Pack), WorkloadInstaller.VersionOrder.Instance).ThenBy(p => p.Version, WorkloadInstaller.VersionOrder.Instance).Last();
        var others = packs.Where(p => p != newest && Framework(p.Pack) == Framework(newest.Pack)).Select(p => p.Version).ToList();
        return (newest.Pack, newest.Version, others.Count > 0 ? $" (also installed: {string.Join(", ", others)})" : "");
    }

    // "Microsoft.iOS.Sdk.net10.0_27.0" -> "10.0"; "Microsoft.iOS.Sdk" (older layout) -> "0".
    static string Framework(string pack)
    {
        int net = pack.IndexOf(".net", StringComparison.Ordinal), underscore = pack.IndexOf('_');
        return net >= 0 && underscore > net ? pack[(net + 4)..underscore] : "0";
    }

    /// <summary>
    /// zig, from --zig, APPLETOOLS_ZIG, PATH, or the toolset package NuGet restores for builds
    /// (Vezel.Zig.Toolsets.&lt;rid&gt;). A missing zig is only a warning: builds restore their own.
    /// </summary>
    public static Finding CheckZig(string? explicitZig)
    {
        string exe = OperatingSystem.IsWindows() ? "zig.exe" : "zig";
        var candidates = new List<(string Path, string Source)>();
        if (explicitZig is { Length: > 0 })
            candidates.Add((explicitZig, "--zig"));
        if (Environment.GetEnvironmentVariable("APPLETOOLS_ZIG") is { Length: > 0 } env)
            candidates.Add((env, "APPLETOOLS_ZIG"));
        if (FindOnPath(exe) is string onPath)
            candidates.Add((onPath, "PATH"));
        string nuget = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } n ? n
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        string toolset = Path.Combine(nuget, "vezel.zig.toolsets." + WorkloadInstaller.HostRid());
        if (Directory.Exists(toolset))
            foreach (var version in Directory.EnumerateDirectories(toolset).Select(Path.GetFileName).OfType<string>().OrderByDescending(v => v, WorkloadInstaller.VersionOrder.Instance))
                candidates.Add((Path.Combine(toolset, version, "tools", exe), $"NuGet package Vezel.Zig.Toolsets.{WorkloadInstaller.HostRid()} {version}"));

        foreach (var (path, source) in candidates)
            if (DotnetInstall.Capture(path, "version")?.Trim() is { Length: > 0 } version)
                return new(Status.Ok, "zig", $"{version} at {path} ({source})");
        if (explicitZig is { Length: > 0 })
            return new(Status.Fail, "zig", $"'{explicitZig}' could not be run.");
        return new(Status.Info, "zig", "not found yet. Builds restore their own (the Vezel.Zig.Toolsets package) on first restore; set UseExternalZig=true to use one from PATH instead.");
    }

    public static IEnumerable<Finding> CheckSigning(Options options, DateTime utcNow)
    {
        if (options.P12 is null && options.Profile is null)
        {
            yield return new(Status.Info, "signing", "no --p12 or --profile given: not checked. Simulator builds don't need them; device builds do (see `apple-tools signing-request`).");
            yield break;
        }

        SigningIdentity? identity = null;
        if (options.P12 is not null)
        {
            Finding? failure = null;
            try
            {
                identity = SigningIdentities.LoadP12(options.P12, options.P12PasswordFile);
            }
            catch (Exception e) when (e is AppleToolException or System.Security.Cryptography.CryptographicException or IOException)
            {
                failure = new(Status.Fail, "certificate", $"{options.P12}: {Clean(e.Message)}{(options.P12PasswordFile is null ? " (if it has a password, pass --password-file)" : "")}");
            }
            if (failure is not null)
                yield return failure;
            else
                yield return Expiry("certificate", $"'{identity!.CommonName}' (team {identity.TeamId})", identity.Certificate.NotAfter.ToUniversalTime(), utcNow);
        }

        Provisioning? profile = null;
        if (options.Profile is not null)
        {
            Finding? failure = null;
            try
            {
                profile = Provisioning.Load(File.ReadAllBytes(options.Profile));
            }
            catch (Exception e) when (e is AppleToolException or IOException)
            {
                failure = new(Status.Fail, "profile", $"{options.Profile}: {Clean(e.Message)}");
            }
            if (failure is not null)
                yield return failure;
            else
            {
                yield return Expiry("profile", $"'{profile!.Name}' ({profile.DistributionType}, app ID {profile.ApplicationIdentifier}, {profile.Devices.Count} device(s))", profile.Expiration, utcNow);
                if (profile.DistributionType is "AppStore" or "InHouse")
                    yield return new(Status.Warn, "profile", $"'{profile.Name}' is a {profile.DistributionType} profile: apps signed with it don't install on your devices. Use a Development (or Ad Hoc) profile.");
            }
        }

        if (identity is not null && profile is not null)
        {
            Finding result;
            try
            {
                string? appId = profile.CheckSigning(identity, options.P12!, options.BundleId, utcNow);
                result = new(Status.Ok, "signing", appId is null
                    ? $"the profile lists the certificate (pass --bundle-id to check an app's bundle identifier)"
                    : $"the profile lists the certificate and covers {options.BundleId} as {appId}");
            }
            catch (AppleToolException e)
            {
                result = new(Status.Fail, "signing", Clean(e.Message));
            }
            yield return result;
        }
        else if (options.BundleId is not null)
        {
            yield return new(Status.Info, "signing", "--bundle-id is checked together with --p12 and --profile.");
        }
    }

    static Finding Expiry(string area, string what, DateTime expires, DateTime utcNow)
    {
        double days = (expires - utcNow).TotalDays;
        if (days < 0)
            return new(Status.Fail, area, $"{what} expired on {expires:yyyy-MM-dd}.");
        if (days < ExpiryWarningDays)
            return new(Status.Warn, area, $"{what} expires on {expires:yyyy-MM-dd}, in {(int)days} day(s).");
        return new(Status.Ok, area, $"{what}, valid until {expires:yyyy-MM-dd}");
    }

    /// <summary>The device tools the install and run steps will use (information only).</summary>
    public static Finding CheckDeviceTools()
    {
        var found = new[] { "idevice_id", "ideviceinstaller", "pymobiledevice3" }
            .Where(t => FindOnPath(OperatingSystem.IsWindows() ? t + ".exe" : t) is not null).ToList();
        return found.Count > 0
            ? new(Status.Info, "devices", $"found {string.Join(", ", found)} for installing on devices")
            : new(Status.Info, "devices", "no device tools on PATH (libimobiledevice's ideviceinstaller, or pymobiledevice3); needed only to install on a device from this machine.");
    }

    public static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir.Trim('"'), name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    static string Clean(string message) => message.StartsWith("apple-tools: ", StringComparison.Ordinal) ? message["apple-tools: ".Length..] : message;

    public static string Format(IEnumerable<Finding> findings) =>
        string.Join(Environment.NewLine, findings.Select(f => $"{Tag(f.Status)} {f.Area}: {f.Message}"));

    static string Tag(Status s) => s switch
    {
        Status.Ok => "[ ok ]",
        Status.Info => "[info]",
        Status.Warn => "[warn]",
        _ => "[FAIL]",
    };
}
