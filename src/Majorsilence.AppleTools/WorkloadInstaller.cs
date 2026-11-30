using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Majorsilence.AppleTools;

/// <summary>
/// Installs the iOS workload's packs (and, when asked, Mac Catalyst's) into a .NET install, on any host. <c>dotnet workload install
/// ios</c> refuses Linux, because the workload extends Mono's iOS AOT compilers, which only exist
/// for macOS and Windows; Native AOT builds don't use them. This pins the iOS workload manifest
/// with a rollback file and unpacks the SDK, reference and runtime packs (and the Mono build
/// tooling the iOS SDK imports) from nuget.org, as <c>dotnet workload install</c> would. No
/// workload is recorded as installed, so a later <c>dotnet workload</c> command may remove the
/// packs again as unused; run this again afterwards.
/// </summary>
public static class WorkloadInstaller
{
    public const string Feed = "https://api.nuget.org/v3-flatcontainer";
    const string IosManifest = "microsoft.net.sdk.ios";

    /// <summary>The workloads <c>install-workload</c> can install; each has a manifest of the same version as iOS's.</summary>
    public static readonly string[] Platforms = ["ios", "maccatalyst"];

    static string Manifest(string platform) => "microsoft.net.sdk." + platform;

    /// <param name="platforms">Workloads to install: "ios" (the default) and/or "maccatalyst".</param>
    public static async Task<int> RunAsync(string? requested, string dotnet, TextWriter log, IReadOnlyList<string>? platforms = null)
    {
        platforms = platforms is { Count: > 0 } ? platforms : ["ios"];
        foreach (var p in platforms)
            if (!Platforms.Contains(p))
                throw new AppleToolException($"apple-tools: unknown platform '{p}' (supported: {string.Join(", ", Platforms)}).");
        var sdk = DotnetInstall.Find(dotnet)
            ?? throw new AppleToolException($"apple-tools: could not run '{dotnet} --list-sdks'. Install the .NET SDK, or pass --dotnet <path to dotnet>.");
        string band = FeatureBand(sdk.Version);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        if (requested is null or "latest")
            requested = await LatestAsync(http, band);
        log.WriteLine($"{string.Join(" + ", platforms)} workload {requested} (.NET SDK {sdk.Version}, band {band}, at {sdk.Root})");
        if (!IsWritable(sdk.Root))
            throw new AppleToolException($"apple-tools: the .NET install at '{sdk.Root}' is not writable. Run this with the rights to write there, or install .NET where you can (https://dot.net/v1/dotnet-install.sh, `--install-dir`) and pass its dotnet with --dotnet.");

        // The manifest, pinned the way `dotnet workload install --from-rollback-file` does it. With
        // no workloads installed, `workload update` only installs manifests.
        RunDotnet(dotnet, ["workload", "config", "--update-mode", "manifests"]);
        string rollback = Path.Combine(Path.GetTempPath(), $"apple-tools-rollback-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(rollback, "{ " + string.Join(", ", platforms.Select(p => $"\"{Manifest(p)}\": \"{requested}/{band}\"")) + " }");
            RunDotnet(dotnet, ["workload", "update", "--from-rollback-file", rollback]);
        }
        finally
        {
            File.Delete(rollback);
        }
        string manifests = Path.Combine(sdk.Root, "sdk-manifests", band);
        foreach (var p in platforms)
            if (!File.Exists(Path.Combine(manifests, Manifest(p), requested, "WorkloadManifest.json")))
                throw new AppleToolException($"apple-tools: the {p} workload manifest {requested} was not installed under '{manifests}'.");

        foreach (var (id, version) in ResolvePacks(manifests, requested, HostRid(), platforms))
        {
            string dest = Path.Combine(sdk.Root, "packs", id, version);
            if (Directory.Exists(dest))
            {
                log.WriteLine($"  {id} {version}: installed");
                continue;
            }
            log.WriteLine($"  {id} {version}");
            string lower = id.ToLowerInvariant();
            byte[] nupkg = await GetAsync(http, $"{Feed}/{lower}/{version}/{lower}.{version}.nupkg");
            string part = dest + ".part";
            if (Directory.Exists(part))
                Directory.Delete(part, recursive: true);
            using (var zip = new ZipArchive(new MemoryStream(nupkg)))
                zip.ExtractToDirectory(part);
            foreach (var packaging in new[] { "_rels", "package" })
                if (Directory.Exists(Path.Combine(part, packaging)))
                    Directory.Delete(Path.Combine(part, packaging), recursive: true);
            foreach (var file in Directory.EnumerateFiles(part).Where(f => Path.GetFileName(f) == "[Content_Types].xml" || f.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)))
                File.Delete(file);
            Directory.Move(part, dest);
        }
        log.WriteLine("done");
        return 0;
    }

    /// <summary>"10.0.404" -> "10.0.100": workload manifests are published for the .100 band of each .NET version, which serves all its SDKs.</summary>
    public static string FeatureBand(string sdkVersion)
    {
        var parts = sdkVersion.Split('.', '-');
        return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}.100" : throw new AppleToolException($"apple-tools: unexpected .NET SDK version '{sdkVersion}'.");
    }

    /// <summary>
    /// The packs (NuGet ID, version) of the <c>ios</c> workload and the workloads it extends, across
    /// the manifests installed under <paramref name="manifestsDir"/> (one folder per manifest, one
    /// subfolder per version): the iOS manifest at <paramref name="iosVersion"/>, the others at
    /// their newest installed version. Packs of a workload limited to other platforms than
    /// <paramref name="rid"/> are left out (on Linux: Mono's iOS AOT compilers and runtime packs);
    /// templates too. Aliased packs resolve to the host's package. <paramref name="platforms"/>
    /// names the workloads (default: ios); their manifests are all pinned to <paramref name="iosVersion"/>.
    /// </summary>
    public static List<(string Id, string Version)> ResolvePacks(string manifestsDir, string iosVersion, string rid, IReadOnlyList<string>? platforms = null)
    {
        platforms = platforms is { Count: > 0 } ? platforms : ["ios"];
        var pinned = platforms.Select(Manifest).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var workloads = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var packs = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        foreach (var manifest in Directory.EnumerateDirectories(manifestsDir).Order(StringComparer.Ordinal))
        {
            var versions = Directory.EnumerateDirectories(manifest)
                .Where(v => File.Exists(Path.Combine(v, "WorkloadManifest.json")))
                .Select(Path.GetFileName).OfType<string>().ToList();
            if (versions.Count == 0)
                continue;
            string version = pinned.Contains(Path.GetFileName(manifest))
                ? iosVersion
                : versions.OrderBy(v => v, VersionOrder.Instance).Last();
            string path = Path.Combine(manifest, version, "WorkloadManifest.json");
            if (!File.Exists(path))
                continue;
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: options)?.AsObject();
            foreach (var (name, w) in root?["workloads"]?.AsObject() ?? [])
                if (w is JsonObject o)
                    workloads[name] = o;
            foreach (var (name, p) in root?["packs"]?.AsObject() ?? [])
                if (p is JsonObject o)
                    packs[name] = o;
        }
        foreach (var p in platforms)
            if (!workloads.ContainsKey(p))
                throw new AppleToolException($"apple-tools: no '{p}' workload in the manifests under '{manifestsDir}'.");

        var wanted = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string name)
        {
            if (!seen.Add(name) || !workloads.TryGetValue(name, out var w))
                return;
            var platforms = w["platforms"]?.AsArray().Select(p => p?.GetValue<string>()).ToList();
            if (platforms is null || platforms.Contains(rid))
                foreach (var p in w["packs"]?.AsArray() ?? [])
                    if (p?.GetValue<string>() is string pack && packs.TryGetValue(pack, out var info))
                        wanted[pack] = info;
            foreach (var e in w["extends"]?.AsArray() ?? [])
                if (e?.GetValue<string>() is string extended)
                    Visit(extended);
        }
        foreach (var p in platforms)
            Visit(p);

        var result = new List<(string, string)>();
        foreach (var (pack, info) in wanted)
        {
            if (info["kind"]?.GetValue<string>() == "template")
                continue;
            string? id = pack;
            if (info["alias-to"] is JsonObject alias)
                id = alias[rid]?.GetValue<string>() ?? alias["any"]?.GetValue<string>();
            if (id is not null && info["version"]?.GetValue<string>() is string version)
                result.Add((id, version));
        }
        return result;
    }

    public static string HostRid()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            var a => a.ToString().ToLowerInvariant(),
        };
        return $"{os}-{arch}";
    }

    static async Task<string> LatestAsync(HttpClient http, string band)
    {
        byte[] index = await GetAsync(http, $"{Feed}/{IosManifest}.manifest-{band}/index.json");
        var versions = JsonNode.Parse(index)?["versions"]?.AsArray().Select(v => v?.GetValue<string>()).OfType<string>().Where(v => !v.Contains('-')).ToList();
        return versions is { Count: > 0 } ? versions.OrderBy(v => v, VersionOrder.Instance).Last()
            : throw new AppleToolException($"apple-tools: nuget.org lists no iOS workload manifest for .NET band {band}.");
    }

    static async Task<byte[]> GetAsync(HttpClient http, string url)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await http.GetByteArrayAsync(url);
            }
            catch (Exception e) when (attempt < 3 && e is HttpRequestException or TaskCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                throw new AppleToolException($"apple-tools: could not download {url}: {e.Message}");
            }
        }
    }

    static void RunDotnet(string dotnet, string[] arguments)
    {
        var psi = new ProcessStartInfo(dotnet) { UseShellExecute = false };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new AppleToolException($"apple-tools: could not start '{dotnet}'.");
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new AppleToolException($"apple-tools: `dotnet {string.Join(' ', arguments)}` failed (exit code {p.ExitCode}).");
    }

    static bool IsWritable(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".apple-tools-write-test-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Numeric-aware version order: "26.10" after "26.9".</summary>
    public sealed class VersionOrder : IComparer<string>
    {
        public static readonly VersionOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            var a = (x ?? "").Split('.', '-');
            var b = (y ?? "").Split('.', '-');
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                if (i >= a.Length) return -1;
                if (i >= b.Length) return 1;
                int c = long.TryParse(a[i], out long na) && long.TryParse(b[i], out long nb) ? na.CompareTo(nb) : string.CompareOrdinal(a[i], b[i]);
                if (c != 0) return c;
            }
            return 0;
        }
    }
}

/// <summary>A .NET SDK install: its root folder and the SDK version `dotnet` selects.</summary>
public sealed record DotnetInstall(string Root, string Version)
{
    /// <summary>
    /// Asks <paramref name="dotnet"/> (`--version` and `--list-sdks`, which prints
    /// "10.0.404 [/usr/share/dotnet/sdk]") where it is installed. Null when it can't be run.
    /// </summary>
    public static DotnetInstall? Find(string dotnet)
    {
        string? version = Capture(dotnet, "--version")?.Trim();
        string? sdks = Capture(dotnet, "--list-sdks");
        if (string.IsNullOrEmpty(version) || sdks is null)
            return null;
        var line = sdks.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith(version + " ", StringComparison.Ordinal))
            ?? sdks.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        int open = line?.IndexOf('[') ?? -1;
        if (line is null || open < 0 || !line.EndsWith(']'))
            return null;
        string sdkDir = line[(open + 1)..^1];
        return new DotnetInstall(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sdkDir))!, version);
    }

    /// <summary>The dotnet to run: the one running this tool's host when that is an SDK's, else `dotnet` on PATH.</summary>
    public static string DefaultHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h ? h : "dotnet";

    internal static string? Capture(string fileName, params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in arguments)
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null)
                return null;
            string output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
