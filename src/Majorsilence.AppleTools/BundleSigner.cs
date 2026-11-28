using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Majorsilence.AppleTools;

/// <summary>
/// Signs an iOS bundle (.app / .appex) the way codesign does: seal every resource into
/// <c>_CodeSignature/CodeResources</c>, then sign the main executable with the bundle ID as its
/// identifier and the Info.plist and CodeResources hashes in its special slots. Nested code
/// (the loose dylibs and frameworks the workload bundles) is signed beforehand by the workload's own per-file
/// codesign calls and is sealed here as a plain resource, as codesign does for iOS bundles.
/// </summary>
public static class BundleSigner
{
    // codesign's default iOS resource rules (version 2), as written into CodeResources.
    static readonly (string Pattern, bool Omit, bool Optional, double Weight)[] Rules =
    [
        ("^.*", false, false, 0),
        ("^.*\\.lproj/", false, true, 1000),
        ("^.*\\.lproj/locversion.plist$", true, false, 1100),
        ("^Base\\.lproj/", false, false, 1010),
        ("^version.plist$", false, false, 0),
    ];

    static readonly (string Pattern, bool Omit, bool Optional, double Weight)[] Rules2 =
    [
        (".*\\.dSYM($|/)", false, false, 11),
        ("^(.*/)?\\.DS_Store$", true, false, 2000),
        ("^.*", false, false, 0),
        ("^.*\\.lproj/", false, true, 1000),
        ("^.*\\.lproj/locversion.plist$", true, false, 1100),
        ("^Base\\.lproj/", false, false, 1010),
        ("^Info\\.plist$", true, false, 20),
        ("^PkgInfo$", true, false, 20),
        ("^embedded\\.provisionprofile$", false, false, 20),
        ("^version\\.plist$", false, false, 20),
    ];

    // codesign's default macOS resource rules (Mac Catalyst apps and their extensions): paths are
    // relative to Contents/, and code under the nested-code folders is recorded as nested code
    // (its code directory hash and requirement), not sealed file by file.
    static readonly (string Pattern, bool Omit, bool Optional, double Weight)[] MacRules =
    [
        ("^Resources/", false, false, 0),
        ("^Resources/.*\\.lproj/", false, true, 1000),
        ("^Resources/.*\\.lproj/locversion.plist$", true, false, 1100),
        ("^Resources/Base\\.lproj/", false, false, 1010),
        ("^version.plist$", false, false, 0),
    ];

    static readonly (string Pattern, bool Omit, bool Optional, double Weight, bool Nested)[] MacRules2 =
    [
        (".*\\.dSYM($|/)", false, false, 11, false),
        ("^(.*/)?\\.DS_Store$", true, false, 2000, false),
        ("^(Frameworks|SharedFrameworks|PlugIns|Plug-ins|XPCServices|Helpers|MacOS|Library/(Automator|Spotlight|LoginItems))/", false, false, 10, true),
        ("^.*", false, false, 0, false),
        ("^Info\\.plist$", true, false, 20, false),
        ("^PkgInfo$", true, false, 20, false),
        ("^Resources/", false, false, 20, false),
        ("^Resources/.*\\.lproj/", false, true, 1000, false),
        ("^Resources/.*\\.lproj/locversion.plist$", true, false, 1100, false),
        ("^Resources/Base\\.lproj/", false, false, 1010, false),
        ("^[^/]+$", false, false, 10, true),
        ("^embedded\\.provisionprofile$", false, false, 20, false),
        ("^version\\.plist$", false, false, 20, false),
    ];

    /// <summary>Whether a bundle uses the macOS layout (Contents/Info.plist, Contents/MacOS/...): Mac Catalyst.</summary>
    public static bool IsMacBundle(string bundleDir) =>
        File.Exists(Path.Combine(bundleDir, "Contents", "Info.plist")) && !File.Exists(Path.Combine(bundleDir, "Info.plist"));

    public static void Sign(string bundleDir, SigningIdentity? identity, byte[]? entitlementsXml)
    {
        bool mac = IsMacBundle(bundleDir);
        string root = mac ? Path.Combine(bundleDir, "Contents") : bundleDir;
        string infoPath = Path.Combine(root, "Info.plist");
        if (!File.Exists(infoPath))
            throw new AppleToolException($"apple-tools: '{bundleDir}' has no Info.plist.");
        byte[] info = File.ReadAllBytes(infoPath);
        var infoDict = Plist.ReadDictionary(info);
        string executable = infoDict.TryGetValue("CFBundleExecutable", out var e) && e is string es ? es
            : throw new AppleToolException("apple-tools: Info.plist has no CFBundleExecutable.");
        string identifier = infoDict.TryGetValue("CFBundleIdentifier", out var id) && id is string ids ? ids
            : throw new AppleToolException("apple-tools: Info.plist has no CFBundleIdentifier.");

        string exeRel = mac ? "MacOS/" + executable : executable;
        string sigDir = Path.Combine(root, "_CodeSignature");
        Directory.CreateDirectory(sigDir);
        byte[] codeResources = mac ? MacCodeResources(root, exeRel, identity) : CodeResources(bundleDir, executable);
        File.WriteAllBytes(Path.Combine(sigDir, "CodeResources"), codeResources);

        string exePath = Path.Combine(root, exeRel);
        var signed = MachoSigner.Sign(File.ReadAllBytes(exePath), new SignOptions(identifier, identity, entitlementsXml, info, codeResources));
        File.WriteAllBytes(exePath, signed);
    }

    public static byte[] CodeResources(string bundleDir, string executable)
    {
        var files = new Dictionary<string, object>(StringComparer.Ordinal);
        var files2 = new Dictionary<string, object>(StringComparer.Ordinal);

        foreach (var full in Directory.EnumerateFiles(bundleDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(bundleDir, full).Replace('\\', '/');
            if (rel == executable || rel.StartsWith("_CodeSignature/", StringComparison.Ordinal))
                continue;
            if (new FileInfo(full).LinkTarget is not null)
                throw new AppleToolException($"apple-tools: symbolic links in bundles are not supported yet ('{rel}').");
            // Nested code - frameworks and app extensions (PlugIns/*.appex), each signed beforehand
            // by the workload's own codesign call for it - is sealed file by file as resources, as
            // codesign does for iOS bundles.

            byte[] content = File.ReadAllBytes(full);

            var rule = Match(Rules, rel);
            if (!rule.Omit)
            {
                byte[] sha1 = SHA1.HashData(content);
                files[rel] = rule.Optional
                    ? new Dictionary<string, object>(StringComparer.Ordinal) { ["hash"] = sha1, ["optional"] = true }
                    : sha1;
            }

            var rule2 = Match(Rules2, rel);
            if (!rule2.Omit)
            {
                var entry = new Dictionary<string, object>(StringComparer.Ordinal) { ["hash2"] = SHA256.HashData(content) };
                if (rule2.Optional)
                    entry["optional"] = true;
                files2[rel] = entry;
            }
        }

        var root = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["files"] = files,
            ["files2"] = files2,
            ["rules"] = RulesDict(Rules),
            ["rules2"] = RulesDict(Rules2),
        };
        return Plist.WriteXml(root);
    }

    /// <summary>
    /// CodeResources for a macOS-layout bundle (<paramref name="contents"/> is its Contents folder):
    /// resources under Resources/ in "files", everything but the main executable, Info.plist and
    /// PkgInfo in "files2", and each piece of nested code (a bundle under PlugIns/, Frameworks/,
    /// ..., or a loose Mach-O there) as one entry with its code directory hash and requirement.
    /// </summary>
    public static byte[] MacCodeResources(string contents, string executableRel, SigningIdentity? identity)
    {
        var files = new Dictionary<string, object>(StringComparer.Ordinal);
        var files2 = new Dictionary<string, object>(StringComparer.Ordinal);
        var nestedBundles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var full in Directory.EnumerateFiles(contents, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(contents, full).Replace('\\', '/');
            if (rel == executableRel || rel.StartsWith("_CodeSignature/", StringComparison.Ordinal))
                continue;
            if (new FileInfo(full).LinkTarget is not null)
                throw new AppleToolException($"apple-tools: symbolic links in bundles are not supported yet ('{rel}').");

            var rule2 = MatchMac(rel);
            if (rule2.Nested)
            {
                // Code inside a nested bundle (PlugIns/X.appex/...) is recorded once, for the bundle.
                string? bundle = NestedBundle(rel);
                if (bundle is not null)
                {
                    if (nestedBundles.Add(bundle))
                        files2[bundle] = NestedEntry(Path.Combine(contents, bundle), bundle, identity);
                    continue;
                }
                byte[] data = File.ReadAllBytes(full);
                if (IsMachO(data))
                {
                    files2[rel] = NestedEntry(data, rel, identity);
                    continue;
                }
            }

            byte[] content = File.ReadAllBytes(full);
            var rule = Match(MacRules, rel, matchAll: false);
            if (rule is { Omit: false } r)
            {
                byte[] sha1 = SHA1.HashData(content);
                files[rel] = r.Optional
                    ? new Dictionary<string, object>(StringComparer.Ordinal) { ["hash"] = sha1, ["optional"] = true }
                    : sha1;
            }
            if (!rule2.Omit)
            {
                var entry = new Dictionary<string, object>(StringComparer.Ordinal) { ["hash2"] = SHA256.HashData(content) };
                if (rule2.Optional)
                    entry["optional"] = true;
                files2[rel] = entry;
            }
        }

        var root = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["files"] = files,
            ["files2"] = files2,
            ["rules"] = RulesDict(MacRules),
            ["rules2"] = RulesDict2(MacRules2),
        };
        return Plist.WriteXml(root);
    }

    // "PlugIns/ShareExt.appex/Contents/MacOS/ShareExt" -> "PlugIns/ShareExt.appex": the first path
    // component that is a bundle (has an extension and a Contents/Info.plist or Info.plist).
    static string? NestedBundle(string rel)
    {
        var parts = rel.Split('/');
        for (int i = 1; i < parts.Length - 1; i++)
            if (Path.GetExtension(parts[i]) is { Length: > 1 } ext && ext is ".appex" or ".app" or ".framework" or ".xpc" or ".bundle" or ".plugin")
                return string.Join('/', parts.Take(i + 1));
        return null;
    }

    static bool IsMachO(byte[] data) =>
        data.Length >= 4 && (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data) is 0xfeedfacf or 0xfeedface || Lipo.IsFat(data));

    static Dictionary<string, object> NestedEntry(string bundleDir, string rel, SigningIdentity? identity)
    {
        bool mac = IsMacBundle(bundleDir);
        string root = mac ? Path.Combine(bundleDir, "Contents") : bundleDir;
        var info = Plist.ReadDictionary(File.ReadAllBytes(Path.Combine(root, "Info.plist")));
        string executable = info.TryGetValue("CFBundleExecutable", out var e) && e is string es ? es
            : throw new AppleToolException($"apple-tools: the nested bundle '{rel}' has no CFBundleExecutable.");
        return NestedEntry(File.ReadAllBytes(Path.Combine(root, mac ? "MacOS/" + executable : executable)), rel, identity);
    }

    static Dictionary<string, object> NestedEntry(byte[] macho, string rel, SigningIdentity? identity)
    {
        byte[] cdhash = MachoSigner.SignedCdHash(macho)
            ?? throw new AppleToolException($"apple-tools: the nested code '{rel}' is not signed; it must be signed before the bundle that contains it.");
        if (identity is not null)
            throw new AppleToolException($"apple-tools: signing a Mac Catalyst bundle that contains nested code ('{rel}') with a certificate is not supported yet; sign it ad hoc.");
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["cdhash"] = cdhash,
            ["requirement"] = $"cdhash H\"{Convert.ToHexString(cdhash).ToLowerInvariant()}\"",
        };
    }

    static (bool Omit, bool Optional, bool Nested) MatchMac(string path)
    {
        var best = MacRules2.Where(r => Regex.IsMatch(path, r.Pattern)).OrderByDescending(r => r.Weight).First();
        return (best.Omit, best.Optional, best.Nested);
    }

    static (bool Omit, bool Optional)? Match((string Pattern, bool Omit, bool Optional, double Weight)[] rules, string path, bool matchAll)
    {
        var best = rules.Where(r => Regex.IsMatch(path, r.Pattern)).OrderByDescending(r => r.Weight).FirstOrDefault();
        return best.Pattern is null ? null : (best.Omit, best.Optional);
    }

    static Dictionary<string, object> RulesDict2((string Pattern, bool Omit, bool Optional, double Weight, bool Nested)[] rules)
    {
        var d = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var r in rules)
        {
            if (!r.Omit && !r.Optional && !r.Nested && r.Weight == 0)
            {
                d[r.Pattern] = true;
                continue;
            }
            var v = new Dictionary<string, object>(StringComparer.Ordinal);
            if (r.Nested)
                v["nested"] = true;
            if (r.Omit)
                v["omit"] = true;
            if (r.Optional)
                v["optional"] = true;
            v["weight"] = r.Weight;
            d[r.Pattern] = v;
        }
        return d;
    }

    // The highest-weight matching rule wins (ties: first listed); "^.*" (weight 0) matches everything.
    static (bool Omit, bool Optional) Match((string Pattern, bool Omit, bool Optional, double Weight)[] rules, string path)
    {
        var best = rules
            .Where(r => Regex.IsMatch(path, r.Pattern))
            .OrderByDescending(r => r.Weight)
            .First();
        return (best.Omit, best.Optional);
    }

    static Dictionary<string, object> RulesDict((string Pattern, bool Omit, bool Optional, double Weight)[] rules)
    {
        var d = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var r in rules)
        {
            if (!r.Omit && !r.Optional && r.Weight == 0)
            {
                d[r.Pattern] = true;
                continue;
            }
            var v = new Dictionary<string, object>(StringComparer.Ordinal);
            if (r.Omit)
                v["omit"] = true;
            if (r.Optional)
                v["optional"] = true;
            v["weight"] = r.Weight;
            d[r.Pattern] = v;
        }
        return d;
    }
}
