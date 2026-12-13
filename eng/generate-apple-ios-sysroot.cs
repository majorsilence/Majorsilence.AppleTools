#!/usr/bin/env dotnet
#:project ../src/Majorsilence.AppleTools/Majorsilence.AppleTools.csproj
// Generate the linker stub sysroots: iOS in src/sysroot, Mac Catalyst in src/sysroot-maccatalyst.
//
// No Apple SDK file is read: every symbol, and the library it is stubbed in, comes from the
// MIT-licensed .NET and Microsoft.iOS packs, the symbols that static libraries apps commonly link
// import (MAUI's interop library; Firebase Analytics, Google App Measurement and Google Maps, whose binaries
// are Google's: only the names of the Apple symbols they import are read), zig's libSystem list,
// and the naming rules of open-source projects (see IosStubs in Majorsilence.AppleTools for the
// rules). Runs on any host with zig:
//
//   dotnet run eng/generate-apple-ios-sysroot.cs [-- --zig /path/to/zig]
//
// Update the pinned versions below when new packs ship, re-run, and commit the result.

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Majorsilence.AppleTools;

await Generator.RunAsync(args);

static class Generator
{
    static string ScriptPath([CallerFilePath] string path = "") => path;
    static readonly string RepoRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(ScriptPath())))!;
    static readonly string CacheDir = Path.Combine(RepoRoot, "eng", ".cache", "apple-ios-sysroot-packs");
    // The workload versions the stubs serve, newest first (CI builds with each:
    // .github/workflows/ios-validation.yml): the .NET version its packs are for (net11.0_27.2),
    // the iOS SDK version and the pack version. Each brings its own runtime packs (whose native
    // code imports different symbols) and platform assembly; the stubs carry the union. The SDK
    // version zig records is the newest's. Microsoft.iOS and Microsoft.MacCatalyst ship with the
    // same versions.
    static readonly (string Net, string SdkVersion, string PackVersion)[] Workloads =
    [
        ("11.0", "27.2", "27.2.11078"),
        ("10.0", "27.0", "27.0.10722"),
        ("10.0", "26.5", "26.5.10318"),
        ("10.0", "26.0", "26.0.11017"),
    ];
    // The Native AOT runtime pack of each .NET version above, whose libraries every app links.
    static readonly Dictionary<string, string> NativeAotVersions = new() { ["11.0"] = "11.0.1", ["10.0"] = "10.0.13" };

    // One sysroot per platform. Packs: {rid} and {sdk} are filled in; ThirdParty lists static
    // libraries apps commonly link: (package, version, archive, member of that archive). The
    // archive is a zip inside the package, or Downloaded: the .tar.gz the package's
    // Xamarin.Build.Download item fetches at build time (Google's binary pods), from the URL the
    // package's targets give. The frameworks these are (X.framework/X) get no stub of their own.
    sealed record Platform(StubPlatform Stubs, string OutputDir, string[] Rids, string RuntimePack, string PlatformPack, string PlatformAssembly,
        (string Id, string Version, string Archive, string Member)[] ThirdParty);

    const string Downloaded = "Xamarin.Build.Download";

    static readonly Platform[] Platforms =
    [
        new(StubPlatform.Ios, Path.Combine(RepoRoot, "src", "sysroot"),
            ["ios-arm64", "iossimulator-arm64", "iossimulator-x64"],
            "microsoft.ios.runtime.{rid}.net{net}_{sdk}", "microsoft.ios.runtime.ios.net{net}_{sdk}", "Microsoft.iOS.dll",
            [
                // MAUI's interop library, from the MAUI release for each .NET version.
                ("microsoft.maui.core", "11.0.20", "lib/net11.0-ios27.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropiOS.xcframework/ios-arm64/MauiPlatformInterop.framework/MauiPlatformInterop"),
                ("microsoft.maui.core", "11.0.20", "lib/net11.0-ios27.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropiOS.xcframework/ios-arm64_x86_64-simulator/MauiPlatformInterop.framework/MauiPlatformInterop"),
                ("microsoft.maui.core", "10.0.130", "lib/net10.0-ios26.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropiOS.xcframework/ios-arm64/MauiPlatformInterop.framework/MauiPlatformInterop"),
                ("microsoft.maui.core", "10.0.130", "lib/net10.0-ios26.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropiOS.xcframework/ios-arm64_x86_64-simulator/MauiPlatformInterop.framework/MauiPlatformInterop"),
                ("adame.firebase.ios.analytics", "12.5.0.4", "lib/net10.0-ios26.0/Firebase.Analytics.resources.zip",
                 "FirebaseAnalytics.xcframework/ios-arm64/FirebaseAnalytics.framework/FirebaseAnalytics"),
                ("adame.firebase.ios.analytics", "12.5.0.4", "lib/net10.0-ios26.0/Firebase.Analytics.resources.zip",
                 "FirebaseAnalytics.xcframework/ios-arm64_x86_64-simulator/FirebaseAnalytics.framework/FirebaseAnalytics"),
                ("adame.google.ios.googleappmeasurement", "12.5.0.1", Downloaded,
                 "GoogleAppMeasurement-12.5.0/Frameworks/GoogleAppMeasurement.xcframework/ios-arm64/GoogleAppMeasurement.framework/GoogleAppMeasurement"),
                ("adame.google.ios.googleappmeasurement", "12.5.0.1", Downloaded,
                 "GoogleAppMeasurement-12.5.0/Frameworks/GoogleAppMeasurement.xcframework/ios-arm64_x86_64-simulator/GoogleAppMeasurement.framework/GoogleAppMeasurement"),
                ("adame.google.ios.googleappmeasurement", "12.5.0.1", Downloaded,
                 "GoogleAppMeasurement-12.5.0/Frameworks/GoogleAppMeasurementIdentitySupport.xcframework/ios-arm64/GoogleAppMeasurementIdentitySupport.framework/GoogleAppMeasurementIdentitySupport"),
                ("adame.google.ios.googleappmeasurement", "12.5.0.1", Downloaded,
                 "GoogleAppMeasurement-12.5.0/Frameworks/GoogleAppMeasurementIdentitySupport.xcframework/ios-arm64_x86_64-simulator/GoogleAppMeasurementIdentitySupport.framework/GoogleAppMeasurementIdentitySupport"),
                // Google Maps (Onion.Maui.GoogleMaps and other MAUI map controls); iOS only.
                ("adame.google.ios.maps", "9.2.0.8", Downloaded,
                 "Maps/Frameworks/GoogleMaps.xcframework/ios-arm64/GoogleMaps.framework/GoogleMaps"),
                ("adame.google.ios.maps", "9.2.0.8", Downloaded,
                 "Maps/Frameworks/GoogleMaps.xcframework/ios-arm64_x86_64-simulator/GoogleMaps.framework/GoogleMaps"),
            ]),
        new(StubPlatform.MacCatalyst, Path.Combine(RepoRoot, "src", "sysroot-maccatalyst"),
            ["maccatalyst-arm64", "maccatalyst-x64"],
            "microsoft.maccatalyst.runtime.{rid}.net{net}_{sdk}", "microsoft.maccatalyst.runtime.maccatalyst.net{net}_{sdk}", "Microsoft.MacCatalyst.dll",
            [
                ("microsoft.maui.core", "11.0.20", "lib/net11.0-maccatalyst27.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropMacCatalyst.xcframework/ios-arm64_x86_64-maccatalyst/MauiPlatformInterop.framework/Versions/A/MauiPlatformInterop"),
                ("microsoft.maui.core", "10.0.130", "lib/net10.0-maccatalyst26.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropMacCatalyst.xcframework/ios-arm64_x86_64-maccatalyst/MauiPlatformInterop.framework/Versions/A/MauiPlatformInterop"),
                ("adame.firebase.ios.analytics", "12.5.0.4", "lib/net10.0-maccatalyst26.0/Firebase.Analytics.resources.zip",
                 "FirebaseAnalytics.xcframework/ios-arm64_x86_64-maccatalyst/FirebaseAnalytics.framework/FirebaseAnalytics"),
                ("adame.google.ios.googleappmeasurement", "12.5.0.1", Downloaded,
                 "GoogleAppMeasurement-12.5.0/Frameworks/GoogleAppMeasurement.xcframework/ios-arm64_x86_64-maccatalyst/GoogleAppMeasurement.framework/Versions/A/GoogleAppMeasurement"),
                ("adame.google.ios.googleappmeasurement", "12.5.0.1", Downloaded,
                 "GoogleAppMeasurement-12.5.0/Frameworks/GoogleAppMeasurementIdentitySupport.xcframework/ios-arm64_x86_64-maccatalyst/GoogleAppMeasurementIdentitySupport.framework/Versions/A/GoogleAppMeasurementIdentitySupport"),
            ]),
    ];

    // Runtime packs and Google's archives are tens of MB: more than the default 100 s allows on a slow link.
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };

    public static async Task RunAsync(string[] args)
    {
        string zig = ArgValue(args, "--zig") ?? "zig";
        string zigLibSystem = Path.Combine(ZigLibDir(zig), "libc", "darwin", "libSystem.tbd");
        foreach (var platform in Platforms)
            await GenerateAsync(platform, zigLibSystem);
    }

    static async Task GenerateAsync(Platform platform, string zigLibSystem)
    {
        var native = new List<string>();
        foreach (var rid in platform.Rids)
        {
            var packs = Workloads.Select(w => (platform.RuntimePack.Replace("{rid}", rid).Replace("{net}", w.Net).Replace("{sdk}", w.SdkVersion), w.PackVersion))
                .Concat(Workloads.Select(w => w.Net).Distinct().Select(net => ($"microsoft.netcore.app.runtime.nativeaot.{rid}", NativeAotVersions[net])));
            foreach (var (id, version) in packs)
            {
                string dir = await FetchAsync(id, version, e => Regex.IsMatch(e, @"/native/[^/]+\.(a|o)$"));
                native.AddRange(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => Regex.IsMatch(f, @"\.(a|o)$")));
            }
        }
        foreach (var (id, version, archive, member) in platform.ThirdParty)
            native.Add(archive == Downloaded ? await FetchDownloadedMemberAsync(id, version, member) : await FetchZipMemberAsync(id, version, archive, member));
        // The frameworks the third-party libraries are: one of them autolinking another (Firebase
        // Analytics names GoogleAppMeasurement) must not get a stub, which the link would take in
        // place of the app's own framework.
        var appFrameworks = platform.ThirdParty.Select(t => Regex.Match(t.Member, @"([^/]+)\.framework/(?:Versions/[^/]+/)?\1$"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        var platformAssemblies = new List<string>();
        foreach (var (net, sdk, version) in Workloads)
        {
            string platformDir = await FetchAsync(platform.PlatformPack.Replace("{net}", net).Replace("{sdk}", sdk), version, e => e.EndsWith("/" + platform.PlatformAssembly, StringComparison.Ordinal));
            platformAssemblies.Add(Directory.EnumerateFiles(platformDir, platform.PlatformAssembly, SearchOption.AllDirectories).First());
        }

        var result = IosStubs.Generate(new IosStubs.Inputs(native, platformAssemblies, zigLibSystem, Workloads[0].SdkVersion, platform.Stubs, appFrameworks), platform.OutputDir);

        Console.WriteLine($"{platform.Stubs.Name}: {result.Wanted} symbols, {result.Attributed} stubbed in {result.Libraries} libraries ({result.Files} stub files) -> {Path.GetRelativePath(RepoRoot, platform.OutputDir)}");
        Console.WriteLine($"{result.Unattributed.Count} not stubbed (expected: the app's own objects define them, the linker synthesizes them, or they are toolchain-only):");
        foreach (var s in result.Unattributed)
            Console.WriteLine($"  {s}");
    }

    static async Task<string> FetchAsync(string pack, string version, Func<string, bool> wantEntry)
    {
        // Only the entries wanted are extracted, so a package used for different entries (MAUI's
        // per-platform zips) is fetched again when none of these is in the cache yet.
        string dest = Path.Combine(CacheDir, $"{pack}.{version}");
        if (Directory.Exists(dest) && Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories)
                .Any(f => wantEntry("/" + Path.GetRelativePath(dest, f).Replace(Path.DirectorySeparatorChar, '/'))))
            return dest;
        Console.WriteLine($"  downloading {pack} {version} ...");
        byte[] data = await Http.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{pack}/{version}/{pack}.{version}.nupkg");
        Directory.CreateDirectory(dest);
        using var zip = new ZipArchive(new MemoryStream(data));
        foreach (var entry in zip.Entries.Where(e => wantEntry("/" + e.FullName)))
        {
            string target = Path.Combine(dest, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
        return dest;
    }

    static async Task<string> FetchZipMemberAsync(string pack, string version, string zipEntry, string member)
    {
        string dir = await FetchAsync(pack, version, e => e == "/" + zipEntry);
        string target = Path.Combine(dir, "members", member.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(target))
        {
            using var inner = ZipFile.OpenRead(Path.Combine(dir, zipEntry.Replace('/', Path.DirectorySeparatorChar)));
            var entry = inner.GetEntry(member) ?? throw new Exception($"{member} not found in {pack} {zipEntry}");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target);
        }
        return target;
    }

    // A member of the .tar.gz a package's Xamarin.Build.Download item fetches (Kind Tgz): the URL
    // is read from the package's build targets, so the package version pins it.
    static async Task<string> FetchDownloadedMemberAsync(string pack, string version, string member)
    {
        string dir = await FetchAsync(pack, version, e => Regex.IsMatch(e, @"^/build/[^/]+\.targets$"));
        string target = Path.Combine(dir, "members", member.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(target))
            return target;
        string tgz = Path.Combine(dir, "download.tar.gz");
        if (!File.Exists(tgz))
        {
            string targets = string.Concat(Directory.EnumerateFiles(Path.Combine(dir, "build"), "*.targets").Select(File.ReadAllText));
            var urls = Regex.Matches(targets, "<Url>([^<]+)</Url>").Select(m => m.Groups[1].Value.Trim()).Distinct().ToList();
            if (urls.Count != 1 || !Regex.IsMatch(targets, "<Kind>Tgz</Kind>"))
                throw new Exception($"{pack} {version}: expected one Xamarin.Build.Download .tar.gz, found {string.Join(", ", urls)}");
            Console.WriteLine($"  downloading {urls[0]} ...");
            await File.WriteAllBytesAsync(tgz + ".part", await Http.GetByteArrayAsync(urls[0]));
            File.Move(tgz + ".part", tgz, overwrite: true);
        }
        using (var file = File.OpenRead(tgz))
        using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var tar = new System.Formats.Tar.TarReader(gzip))
        {
            while (tar.GetNextEntry() is { } entry)
            {
                string name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
                // Google's archives keep long paths in the ustar prefix field, which TarReader leaves
                // out of the name of an entry in a GNU-flagged header: the name is then the path's
                // tail after a '/'.
                if (!(name == member || member.EndsWith("/" + name, StringComparison.Ordinal)) ||entry.EntryType is not (System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.V7RegularFile))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                return target;
            }
        }
        throw new Exception($"{member} not found in {pack} {version}'s download");
    }

    static string ZigLibDir(string zig)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(zig, "env") { RedirectStandardOutput = true, UseShellExecute = false };
        using var p = System.Diagnostics.Process.Start(psi)!;
        string env = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        var m = Regex.Match(env, "\\.lib_dir = \"([^\"]+)\"");
        if (!m.Success)
            m = Regex.Match(env, "\"lib_dir\":\\s*\"([^\"]+)\"");
        return m.Success ? m.Groups[1].Value : throw new Exception("could not find zig's lib_dir in `zig env`");
    }

    static string? ArgValue(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
