#!/usr/bin/env dotnet
#:project ../src/Majorsilence.AppleTools/Majorsilence.AppleTools.csproj
// Generate the linker stub sysroots: iOS in src/sysroot, Mac Catalyst in src/sysroot-maccatalyst.
//
// No Apple SDK file is read: every symbol, and the library it is stubbed in, comes from
// open-source inputs - the MIT-licensed .NET and Microsoft.iOS packs, MAUI's interop library,
// zig's libSystem list, and the naming rules of open-source projects (see IosStubs in
// Majorsilence.AppleTools for the rules). Runs on any host with zig:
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
    // .github/workflows/ios-validation.yml). Each brings its own runtime packs (whose native code
    // imports different symbols) and platform assembly; the stubs carry the union. The SDK version
    // zig records is the newest's. Microsoft.iOS and Microsoft.MacCatalyst ship with the same versions.
    static readonly (string SdkVersion, string PackVersion)[] Workloads =
    [
        ("27.0", "27.0.10722"),
        ("26.5", "26.5.10318"),
        ("26.0", "26.0.11017"),
    ];
    const string NativeAotVersion = "10.0.13";

    // One sysroot per platform. Packs: {rid} and {sdk} are filled in; ThirdParty lists static
    // libraries apps commonly link: (package, version, zip inside the package, member of that zip).
    sealed record Platform(StubPlatform Stubs, string OutputDir, string[] Rids, string RuntimePack, string PlatformPack, string PlatformAssembly,
        (string Id, string Version, string ZipEntry, string Member)[] ThirdParty);

    static readonly Platform[] Platforms =
    [
        new(StubPlatform.Ios, Path.Combine(RepoRoot, "src", "sysroot"),
            ["ios-arm64", "iossimulator-arm64", "iossimulator-x64"],
            "microsoft.ios.runtime.{rid}.net10.0_{sdk}", "microsoft.ios.runtime.ios.net10.0_{sdk}", "Microsoft.iOS.dll",
            [
                ("microsoft.maui.core", "10.0.110", "lib/net10.0-ios26.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropiOS.xcframework/ios-arm64/MauiPlatformInterop.framework/MauiPlatformInterop"),
                ("microsoft.maui.core", "10.0.110", "lib/net10.0-ios26.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropiOS.xcframework/ios-arm64_x86_64-simulator/MauiPlatformInterop.framework/MauiPlatformInterop"),
            ]),
        new(StubPlatform.MacCatalyst, Path.Combine(RepoRoot, "src", "sysroot-maccatalyst"),
            ["maccatalyst-arm64", "maccatalyst-x64"],
            "microsoft.maccatalyst.runtime.{rid}.net10.0_{sdk}", "microsoft.maccatalyst.runtime.maccatalyst.net10.0_{sdk}", "Microsoft.MacCatalyst.dll",
            [
                ("microsoft.maui.core", "10.0.110", "lib/net10.0-maccatalyst26.0/Microsoft.Maui.resources.zip",
                 "MauiPlatformInteropMacCatalyst.xcframework/ios-arm64_x86_64-maccatalyst/MauiPlatformInterop.framework/Versions/A/MauiPlatformInterop"),
            ]),
    ];

    static readonly HttpClient Http = new();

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
            var packs = Workloads.Select(w => (platform.RuntimePack.Replace("{rid}", rid).Replace("{sdk}", w.SdkVersion), w.PackVersion))
                .Prepend(($"microsoft.netcore.app.runtime.nativeaot.{rid}", NativeAotVersion));
            foreach (var (id, version) in packs)
            {
                string dir = await FetchAsync(id, version, e => Regex.IsMatch(e, @"/native/[^/]+\.(a|o)$"));
                native.AddRange(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => Regex.IsMatch(f, @"\.(a|o)$")));
            }
        }
        foreach (var (id, version, zipEntry, member) in platform.ThirdParty)
            native.Add(await FetchZipMemberAsync(id, version, zipEntry, member));

        var platformAssemblies = new List<string>();
        foreach (var (sdk, version) in Workloads)
        {
            string platformDir = await FetchAsync(platform.PlatformPack.Replace("{sdk}", sdk), version, e => e.EndsWith("/" + platform.PlatformAssembly, StringComparison.Ordinal));
            platformAssemblies.Add(Directory.EnumerateFiles(platformDir, platform.PlatformAssembly, SearchOption.AllDirectories).First());
        }

        var result = IosStubs.Generate(new IosStubs.Inputs(native, platformAssemblies, zigLibSystem, Workloads[0].SdkVersion, platform.Stubs), platform.OutputDir);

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
