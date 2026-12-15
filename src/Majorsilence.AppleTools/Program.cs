using System.Diagnostics;
using Majorsilence.AppleTools;

// Usage: Majorsilence.AppleTools <tool> [args...]
// The generated PATH wrappers (xcrun, clang, clang++, codesign, ...) pass their own name as <tool>.
try
{
    if (args.Length == 0)
    {
        Console.Error.WriteLine(Tools.Help);
        return 1;
    }
    return Tools.Run(args[0], args.Skip(1).ToList());
}
catch (AppleToolException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static class Tools
{
    public const string Help = """
        usage: apple-tools <command> [options]

        Setting up a machine:
          doctor [--p12 <file> [--password-file <file>]] [--profile <file.mobileprovision>] [--bundle-id <id>]
                 [--zig <path>] [--dotnet <path>]
              Check this machine for iOS builds: the .NET SDK, the iOS workload, zig, and the
              signing certificate and provisioning profile if given. Exits 1 if anything fails.
          install-workload [<iOS workload version> | latest] [--platforms ios,maccatalyst,maui] [--dotnet <path>]
              Install the iOS workload's packs into the .NET install (on Linux, where
              `dotnet workload install ios` refuses to run; works on any host). --platforms
              maccatalyst (or ios,maccatalyst) installs the Mac Catalyst workload's too; maui
              adds .NET MAUI's (maui-ios, and maui-maccatalyst with maccatalyst).

        Signing for devices:
          signing-request --name <your name> --email <Apple ID e-mail> --key <out.key.pem> --csr <out.certSigningRequest>
                          [--country <XX>] [--key-password-file <file>]
              Make a private key and a certificate signing request to upload at
              developer.apple.com (Certificates > + > Apple Development).
          signing-import --key <key.pem> --cert <development.cer> --out <dev.p12> [--password-file <file>]
                         [--key-password-file <file>] [--chain <AppleWWDRCA.cer>]...
              Combine the certificate the portal issued with its key into the .p12 builds sign with.
          provision --key-id <id> --issuer-id <id> --key <AuthKey_ID.p8> --bundle-id <id> --out <dir>
                    [--p12 <file> [--password-file <file>]] [--udid <udid> [--device-name <name>]]
                    [--name <your name>] [--email <e-mail>]
              Set up development signing through the App Store Connect API (paid accounts): a new
              certificate (or the one in --p12), the app ID, the device (--udid, or the one
              connected) and a development profile, written to <dir>.
          profile-dump <file.mobileprovision> [--p12 <file> [--password-file <file>]] [--bundle-id <id>]
              Show what a provisioning profile covers, and check a certificate and bundle ID against it.

        Running on a device:
          device list | install <App.app|.ipa> | launch <bundle id> | run <App.app|.ipa> | log
                 [--udid <udid>] [--backend devicectl|pymobiledevice3|libimobiledevice] [--console]
              Install and start apps on a connected iPhone or iPad with the device tool that is
              installed (Xcode's devicectl on a Mac, else pymobiledevice3, else libimobiledevice).
              `run` with a simulator build starts it in the iOS simulator (Mac only).

        Builds run the Xcode stand-ins (xcrun, clang, codesign, ibtool, actool, ...) through wrappers
        named after them; see https://github.com/majorsilence/Majorsilence.AppleTools.
        """;

    public static int Run(string tool, List<string> args) => tool switch
    {
        "help" or "--help" or "-h" or "-?" => Print(Help),
        "doctor" => DoctorTool(args),
        "install-workload" => InstallWorkload(args),
        "signing-request" => SigningRequestTool(args),
        "signing-import" => SigningImportTool(args),
        "profile-dump" => ProfileDump(args),
        "device" => Device.Command(args),
        "provision" => ProvisionTool(args),
        "xcrun" => Xcrun(args),
        "clang" or "clang++" => Clang(tool, args),
        "install_name_tool" => InstallNameTool(args),
        "codesign" => Codesign(args),
        "signing-identity" => SigningIdentityTool(args),
        "patch-workload" => PatchWorkload(args),
        "strip" => Strip(args),
        "dsymutil" => DSymUtil(args),
        "objc-shims" => ObjCShimsTool(args),
        "synthetic-xcode" => SyntheticXcodeTool(args),
        "ditto" => RunDitto(args),
        // Universal binaries for builds with several RuntimeIdentifiers (arm64 + x86_64 simulator).
        "lipo" => Lipo.Run(args, Console.Out),
        "derq" => Derq(args),
        "ibtool" => IbTool(args),
        "actool" => AcTool(args),
        "car-dump" => Print(CarWriter.Dump(File.ReadAllBytes(args[0]))),
        // vector-render <in.pdf|in.svg> <scale> <out.png>: how actool rasterizes a vector image.
        "vector-render" => Done(() => File.WriteAllBytes(args[2], VectorImage.Render(VectorImage.Load(File.ReadAllBytes(args[0]), Path.GetExtension(args[0])), double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)).Encode())),
        "nib-dump" => Print(NibArchive.Read(File.ReadAllBytes(args[0])).Dump()),
        // Spotlight indexing of the build output; meaningless off-Mac.
        "mdimport" => 0,
        // On Windows, MSBuild's Exec runs cmd.exe, which has no `command`; the ILCompiler
        // targets probe for xcrun with `command -v xcrun`, so the wrapper dir provides one.
        "command" => CommandV(args),
        // The .ipa: `zip -r -y` (macOS/Linux), or a mode fix-up of the Windows-made archive.
        "zip" => Done(() => ZipTool.Run(args)),
        "ipa-modes" => Done(() => ZipTool.FixModes(args.Single())),
        // On a Mac with Xcode (AppleToolsForce), defer anything not reimplemented here.
        _ when OperatingSystem.IsMacOS() && File.Exists(AppleXcrun) => Exec(AppleXcrun, [tool, .. args], AppleToolEnvironment()),
        _ => throw new AppleToolException($"apple-tools: the Xcode tool '{tool}' is not available off-Mac. If the project uses a feature that needs it (Metal shaders, Core ML models, SceneKit assets, ...), it can only be built on a Mac with Xcode."),
    };

    // derq query -f xml -i <entitlements.plist> -o <out.der> --raw: the DER form of a simulator
    // app's entitlements, which the workload links into its __TEXT,__ents_der section.
    static int Derq(List<string> args)
    {
        string? input = null, output = null, format = null;
        bool raw = false;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "query": break;
                case "-f": format = args[++i]; break;
                case "-i": input = args[++i]; break;
                case "-o": output = args[++i]; break;
                case "--raw": raw = true; break;
                default: throw new AppleToolException($"apple-tools: derq: unsupported argument '{args[i]}'.");
            }
        }
        if (format is not ("xml" or null) || !raw || input is null || output is null)
            throw new AppleToolException("apple-tools: derq: only 'derq query -f xml -i <plist> -o <der> --raw' is supported.");
        File.WriteAllBytes(output, EntitlementsDer.Encode(Plist.ReadDictionary(File.ReadAllBytes(input))));
        return 0;
    }

    const string AppleXcrun = "/usr/bin/xcrun";

    // Apple's tools need the real Xcode: when DEVELOPER_DIR points at a synthetic one, unset it
    // so xcrun falls back to xcode-select's choice.
    static Dictionary<string, string?>? AppleToolEnvironment()
    {
        string? dev = Environment.GetEnvironmentVariable("DEVELOPER_DIR");
        if (dev is null || !File.Exists(Path.Combine(dev, "..", "..", SyntheticXcode.Marker)))
            return null;
        return new() { ["DEVELOPER_DIR"] = null };
    }

    // xcrun [-sdk|--sdk <sdk>] (--show-sdk-path | --show-sdk-version | --show-sdk-platform-path | -f <tool> | <tool> args...)
    static int Xcrun(List<string> args)
    {
        string sdk = "iphoneos";
        int i = 0;
        for (; i < args.Count; i++)
        {
            string a = args[i];
            if (a is "-sdk" or "--sdk")
            {
                sdk = NextArg(args, ref i, a);
                continue;
            }
            if (a is "-v" or "--verbose" or "-l" or "--log" or "-n" or "--no-cache" or "-k" or "--kill-cache")
                continue;
            if (a == "--show-sdk-path")
                return Print(AppleSdk.SdkPath(DeveloperDir(), sdk));
            if (a == "--show-sdk-platform-path")
                return Print(AppleSdk.PlatformPath(DeveloperDir(), sdk));
            if (a == "--show-sdk-version")
                return Print(SdkVersion(AppleSdk.SdkPath(DeveloperDir(), sdk), AppleSdk.PlatformName(sdk)));
            if (a is "-f" or "--find")
                return Print(Path.Combine(ToolsBin(), NextArg(args, ref i, a)));
            break;
        }
        if (i >= args.Count)
            throw new AppleToolException("apple-tools: xcrun was called without a tool.");
        return Run(args[i], args.Skip(i + 1).ToList());
    }

    static int Clang(string tool, List<string> args)
    {
        // The ILCompiler targets probe `clang --version` to pick linker workarounds for specific
        // Xcode releases; report a version none of them apply to.
        if (args is ["--version"] or ["-v"])
            return Print($"Apple clang version 17.0.0 (apple-tools: zig cc)\nTarget: arm64-apple-darwin\nThread model: posix");

        // Set by the Apple package's targets when compiling against generated declarations
        // (AppleToolsGeneratedHeaders) instead of the SDK's headers.
        HeaderShims? shims = null;
        if (Environment.GetEnvironmentVariable("APPLETOOLS_OBJC_SHIMS") is { Length: > 0 } shimDir)
        {
            shims = new HeaderShims(shimDir, Path.Combine(ZigLibDir(), "libc", "include", "any-darwin-any"));
            // Non-umbrella framework headers (<CoreImage/CIFilterBuiltins.h>) are only known
            // once the generated sources exist.
            foreach (var source in args.Where(a => !a.StartsWith('-') && File.Exists(a) && Path.GetExtension(a) is ".m" or ".mm" or ".c" or ".cpp"))
                foreach (var header in ObjCShims.FrameworkImports(source))
                    ObjCShims.EnsureHeader(shimDir, header);
        }

        // Set when linking against the package's stubs (AppleToolsLinkStubs) instead of the SDK.
        LinkStubs? stubs = Environment.GetEnvironmentVariable("APPLETOOLS_SYSROOT") is { Length: > 0 } sysroot
            ? new LinkStubs(sysroot, Environment.GetEnvironmentVariable("DEVELOPER_DIR"), Path.Combine(ZigLibDir(), "libc", "include", "any-darwin-any"))
            : null;

        var inv = ClangToZig.Translate(tool, args, shims, stubs);
        int autolinkStart = inv.Args.Count;
        IReadOnlySet<string>? referenced = null, weakOnly = null;
        if (!args.Contains("-c"))
        {
            // Stub links decide which autolinked libraries are used in StubLink, after applying
            // the stubs' back-deployment directives; SDK links decide here.
            var added = Autolink(args, inv.Args, stubs is null, out var missing, out referenced, out weakOnly);
            var compatibility = missing.Where(l => l.StartsWith("swiftCompatibility", StringComparison.Ordinal)).ToList();
            inv = inv with
            {
                Args = [.. inv.Args, .. added],
                ExtraAssembly = compatibility.Select(ClangToZig.ForceLoadAssembly).ToList(),
            };
            foreach (var warning in ClangToZig.BackDeploymentWarnings(compatibility, ClangToZig.TargetOf(inv)))
                Console.Error.WriteLine("apple-tools: warning: " + warning);
        }
        // Stub links bind through a per-link copy of the stubs (see StubLink).
        string? linkSysroot = null;
        if (stubs is not null && !args.Contains("-c"))
        {
            linkSysroot = Directory.CreateTempSubdirectory("appletools-stubs-").FullName;
            var sdkClasses = new HashSet<string>(StringComparer.Ordinal);
            inv = inv with
            {
                Args = StubLink.Prepare(inv.Args, stubs.Sysroot, linkSysroot, autolinkStart, referenced, weakOnly, flatObjCClasses: true, flatClasses: sdkClasses),
                FlatObjCClasses = true,
                SdkObjCClasses = sdkClasses,
                ZigLibc = ClangToZig.ZigLibcFile(stubs with { Sysroot = linkSysroot }),
            };
        }
        // Objects with sections zig would leave out that ld64 links (NativeAotSections.LinkableCopy).
        var linkedObjects = args.Where(a => !a.StartsWith('-') && a.EndsWith(".o", StringComparison.Ordinal) && File.Exists(a)).ToList();
        if (!args.Contains("-c"))
        {
            var copies = linkedObjects.Select(o => (Original: o, Copy: NativeAotSections.LinkableCopy(o))).Where(c => c.Copy is not null).ToDictionary(c => c.Original, c => c.Copy!, StringComparer.Ordinal);
            if (copies.Count > 0)
            {
                inv = inv with { Args = inv.Args.Select(a => copies.TryGetValue(a, out var c) ? c : a).ToList() };
                linkedObjects = linkedObjects.Select(o => copies.TryGetValue(o, out var c) ? c : o).ToList();
            }
        }
        int exit;
        try
        {
            exit = RunZig(inv);
        }
        finally
        {
            if (linkSysroot is not null && !Debug)
                Directory.Delete(linkSysroot, recursive: true);
        }
        // Native AOT: zig moves the managed code out of the sections the runtime finds it by
        // (NativeAotSections); point the bootstrapper at where it went.
        if (exit == 0 && !args.Contains("-c") && args.IndexOf("-o") is int output and >= 0 && output + 1 < args.Count && File.Exists(args[output + 1]))
        {
            try
            {
                foreach (var line in NativeAotSections.Fix(args[output + 1], linkedObjects))
                    if (Debug)
                        Console.Error.WriteLine("apple-tools: native aot sections: " + line);
            }
            catch
            {
                // Leave no unrepaired (or half-written) executable for an incremental build to reuse.
                File.Delete(args[output + 1]);
                throw;
            }
        }
        // Like clang, leave no output behind on failure: zig can leave an empty object, which
        // the workload's incremental build would then take as up to date.
        if (exit != 0 && args.IndexOf("-o") is int o and >= 0 && o + 1 < args.Count && File.Exists(args[o + 1]))
            File.Delete(args[o + 1]);
        return exit;
    }

    // The libraries and frameworks the link's objects ask for through LC_LINKER_OPTION.
    static List<string> Autolink(List<string> clangArgs, IReadOnlyList<string> zigArgs, bool onlyNeeded, out List<string> missing,
        out IReadOnlySet<string>? referenced, out IReadOnlySet<string>? weakOnly)
    {
        missing = [];
        referenced = weakOnly = null;
        int a = clangArgs.IndexOf("-arch");
        if (a < 0 || a + 1 >= clangArgs.Count)
            return [];
        var inputs = clangArgs.Where(x => !x.StartsWith('-') && (x.EndsWith(".a", StringComparison.Ordinal) || x.EndsWith(".o", StringComparison.Ordinal)) && File.Exists(x)).ToList();
        // Static libraries linked by name (libxamarin, the runtime's), and static frameworks
        // (xcframework slices, e.g. MAUI's Swift interop library).
        var libraryDirs = SearchDirs(clangArgs, "-L");
        foreach (var l in clangArgs.Where(x => x.StartsWith("-l", StringComparison.Ordinal) && x.Length > 2))
            inputs.AddRange(libraryDirs.Select(d => Path.Combine(d, "lib" + l[2..] + ".a")).Where(File.Exists).Take(1));
        var frameworkDirs = SearchDirs(clangArgs, "-F");
        for (int i = 0; i + 1 < clangArgs.Count; i++)
            if (clangArgs[i] is "-framework" or "-weak_framework")
                inputs.AddRange(frameworkDirs.Select(d => Path.Combine(d, clangArgs[i + 1] + ".framework", clangArgs[i + 1])).Where(File.Exists).Take(1));
        var forceLoaded = clangArgs.Select((x, i) => (x, i)).Where(t => t.x == "-force_load" && t.i + 1 < clangArgs.Count).Select(t => clangArgs[t.i + 1]).ToHashSet(StringComparer.Ordinal);
        var analysis = MachoAutolink.Analyze(inputs, clangArgs[a + 1], objC: clangArgs.Contains("-ObjC"), forceLoaded);
        referenced = analysis.Undefined;
        weakOnly = analysis.WeakOnly;
        return MachoAutolink.Resolve(analysis.Options, SearchDirs(zigArgs, "-L"), SearchDirs(zigArgs, "-F"), zigArgs.ToList(), out missing, onlyNeeded ? analysis.Undefined : null);
    }

    static List<string> SearchDirs(IReadOnlyList<string> args, string flag)
    {
        var dirs = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == flag && i + 1 < args.Count)
                dirs.Add(args[++i]);
            else if (args[i].StartsWith(flag, StringComparison.Ordinal) && args[i].Length > flag.Length)
                dirs.Add(args[i][flag.Length..]);
        }
        return dirs;
    }

    static int RunZig(ZigInvocation inv)
    {
        var sources = (inv.Sections ?? []).Select(ClangToZig.SectionAssembly).Concat(inv.ExtraAssembly).ToList();
        if (sources.Count == 0 && inv.ZigLibc is null)
            return Exec(Zig(), [inv.Driver, .. inv.Args]);

        // Side objects for what zig's linker can't do itself (-sectcreate, toolchain-only
        // libraries), and the libc installation file for stub links.
        var linkArgs = inv.Args.ToList();
        var dir = Directory.CreateTempSubdirectory("appletools-link-").FullName;
        try
        {
            for (int i = 0; i < sources.Count; i++)
            {
                string asm = Path.Combine(dir, $"extra{i}.s"), obj = Path.Combine(dir, $"extra{i}.o");
                File.WriteAllText(asm, sources[i]);
                int rc = Exec(Zig(), ["cc", ClangToZig.TargetOf(inv), "-c", asm, "-o", obj]);
                if (rc != 0)
                    return rc;
                linkArgs.Add(obj);
            }
            Dictionary<string, string?>? env = null;
            if (inv.ZigLibc is not null)
            {
                string libc = Path.Combine(dir, "libc.txt");
                File.WriteAllText(libc, inv.ZigLibc);
                env = new() { ["ZIG_LIBC"] = libc };
            }
            if (!inv.FlatObjCClasses)
                return Exec(Zig(), [inv.Driver, .. linkArgs], env);

            // Stub links leave Objective-C classes undefined for dyld's flat lookup. zig can only
            // allow that for all undefined symbols at once (no -U), so link normally first and
            // retry with -undefined dynamic_lookup only if classes are all that is missing - any
            // other undefined symbol still fails the link.
            var errors = new System.Text.StringBuilder();
            int first = Exec(Zig(), [inv.Driver, .. linkArgs], env, errors);
            if (first == 0)
                return 0;
            if (!ClangToZig.OnlyObjCClassesUndefined(errors.ToString()))
            {
                Console.Error.Write(errors);
                return first;
            }
            // A class the SDK doesn't have is the app's own or a library's: left to dyld, it stops
            // the app at launch unless something loaded later defines it.
            var unknown = ClangToZig.UndefinedObjCClasses(errors.ToString())
                .Where(c => inv.SdkObjCClasses?.Contains(c) == false && !c.StartsWith("_OBJC_METACLASS_$_", StringComparison.Ordinal)).ToList();
            if (unknown.Count > 0)
                Console.Error.WriteLine($"apple-tools: warning: {unknown.Count} Objective-C classes are not the SDK's and no linked library defines them, so they are left to dyld (the app stops at launch if nothing it loads does): "
                    + string.Join(", ", unknown.Take(10).Select(c => c["_OBJC_CLASS_$_".Length..])) + (unknown.Count > 10 ? ", ..." : "") + ". Is a static library or framework missing from the link?");
            return Exec(Zig(), [inv.Driver, .. linkArgs, "-Wl,-undefined,dynamic_lookup"], env);
        }
        finally
        {
            if (!Debug)
                Directory.Delete(dir, recursive: true);
        }
    }

    // install_name_tool [-id <name>] [-change <old> <new>]... <file>
    static int InstallNameTool(List<string> args)
    {
        string? id = null;
        var changes = new List<(string, string)>();
        string? file = null;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-id":
                    id = NextArg(args, ref i, "-id");
                    break;
                case "-change":
                    changes.Add((NextArg(args, ref i, "-change"), NextArg(args, ref i, "-change")));
                    break;
                default:
                    if (args[i].StartsWith('-'))
                        throw new AppleToolException($"apple-tools: install_name_tool option '{args[i]}' is not supported.");
                    file = args[i];
                    break;
            }
        }
        if (file is null)
            throw new AppleToolException("apple-tools: install_name_tool was called without a file.");
        File.WriteAllBytes(file, MachoInstallName.Edit(File.ReadAllBytes(file), id, changes));
        return 0;
    }

    // codesign [-v] [--force] [--timestamp[=none]] --sign <identity> [--entitlements <file>]
    //          [--generate-entitlement-der] [--keychain <kc>] [--allocate <path>] <path>...
    // "-" signs ad-hoc (simulator builds). Any other identity is the certificate in the .p12
    // the Apple package's targets point APPLETOOLS_SIGN_P12 at (there is no keychain off-Mac).
    static int Codesign(List<string> args)
    {
        string? identity = null, entitlementsFile = null, identifier = null;
        bool runtime = false, timestamp = false;
        var paths = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-s" or "--sign":
                    identity = NextArg(args, ref i, a);
                    break;
                case "--entitlements":
                    entitlementsFile = NextArg(args, ref i, a);
                    break;
                case "-i" or "--identifier":
                    identifier = NextArg(args, ref i, a);
                    break;
                // Paths to keychain / codesign_allocate: meaningless here.
                case "--keychain" or "--allocate":
                    NextArg(args, ref i, a);
                    break;
                case "--options" or "-o":
                    foreach (var option in NextArg(args, ref i, a).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (option == "runtime")
                            runtime = true;
                        else
                            throw new AppleToolException($"apple-tools: codesign --options {option} is not supported (runtime is).");
                    }
                    break;
                // The DER entitlements are always generated (iOS 15+ requires them).
                case "--timestamp":
                    timestamp = true;
                    break;
                case "-v" or "-f" or "--force" or "--generate-entitlement-der" or "--timestamp=none" or "--preserve-metadata=entitlements":
                    break;
                default:
                    if (a.StartsWith('-'))
                        throw new AppleToolException($"apple-tools: codesign option '{a}' is not supported.");
                    paths.Add(a);
                    break;
            }
        }
        if (identity is null)
            throw new AppleToolException("apple-tools: codesign was called without --sign.");

        SigningIdentity? signer = identity == "-" ? null : SigningIdentities.Load(identity);
        // A secure timestamp comes from Apple's timestamp server; signatures here have none, which
        // only matters for notarization (Developer ID distribution).
        if (timestamp && signer is not null)
            Console.Error.WriteLine("apple-tools: warning: codesign --timestamp: the signature has no secure timestamp (Apple's timestamp server is not used), so it cannot be notarized.");
        byte[]? entitlements = entitlementsFile is null ? null : File.ReadAllBytes(entitlementsFile);

        foreach (var path in paths)
        {
            string full = Path.TrimEndingDirectorySeparator(path);
            if (Directory.Exists(full))
            {
                BundleSigner.Sign(full, signer, entitlements, runtime);
            }
            else
            {
                byte[] macho = File.ReadAllBytes(full);
                // Not code (the workload signs Metal libraries, .metallib, one by one): Apple's
                // codesign puts such a file's signature in extended attributes, which an .ipa or a
                // copy to another host doesn't keep; the enclosing bundle's resource seal hashes it.
                if (!MachoSigner.IsMachO(macho))
                {
                    Console.Error.WriteLine($"{path}: not Mach-O code; sealed as a resource by its bundle's signature");
                    continue;
                }
                var signed = MachoSigner.Sign(macho, new SignOptions(identifier ?? MachoSigner.DefaultIdentifier(full, macho), signer, entitlements, HardenedRuntime: runtime));
                File.WriteAllBytes(full, signed);
            }
            Console.Error.WriteLine($"{path}: signed {(signer is null ? "ad-hoc" : "with " + signer.CommonName)}");
        }
        return 0;
    }

    // signing-identity --p12 <file> [--password-file <file>] --profile <file.mobileprovision> --bundle-id <id> --out <dir> [--install]
    // Stands in for the workload's DetectSigningIdentity (Keychain + ~/Library profile lookup):
    // checks that the profile covers the bundle ID and allows the .p12's certificate, copies it to
    // <dir>/<UUID>.mobileprovision, and prints "thumbprint|profile path without extension|app ID|
    // distribution type|certificate name|profile name" for the targets. (Workloads before 27.2 look a
    // profile up as Path.Combine(profileDir, name + ".mobileprovision"), so a rooted path works as the
    // name. 27.2 only searches its profile folders: --install puts the copy there, as Xcode does,
    // and prints the UUID in place of the path.)
    static int SigningIdentityTool(List<string> args)
    {
        string? p12 = null, passwordFile = null, profilePath = null, bundleId = null, outDir = null;
        bool install = false;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--p12": p12 = NextArg(args, ref i, args[i]); break;
                case "--password-file": passwordFile = NextArg(args, ref i, args[i]); break;
                case "--profile": profilePath = NextArg(args, ref i, args[i]); break;
                case "--bundle-id": bundleId = NextArg(args, ref i, args[i]); break;
                case "--out": outDir = NextArg(args, ref i, args[i]); break;
                case "--install": install = true; break;
                default: throw new AppleToolException($"apple-tools: signing-identity: unknown argument '{args[i]}'.");
            }
        }
        if (p12 is null || profilePath is null || bundleId is null || outDir is null)
            throw new AppleToolException("usage: signing-identity --p12 <file> [--password-file <file>] --profile <file> --bundle-id <id> --out <dir>");

        var identity = SigningIdentities.LoadP12(p12, passwordFile);
        var profile = Provisioning.Load(File.ReadAllBytes(profilePath));
        string appId = profile.CheckSigning(identity, p12, bundleId, DateTime.UtcNow)!;

        Directory.CreateDirectory(outDir);
        string copy = Path.Combine(Path.GetFullPath(outDir), profile.Uuid + ".mobileprovision");
        File.Copy(profilePath, copy, overwrite: true);
        string name = Path.ChangeExtension(copy, null);
        if (install)
        {
            Provisioning.Install(copy, Provisioning.WorkloadProfileFolder());
            name = profile.Uuid;
        }
        // One line on stdout only (the targets parse it); nothing on stderr.
        return Print(string.Join('|', identity.Certificate.Thumbprint, name, appId, profile.DistributionType, identity.CommonName, profile.Name));
    }

    // patch-workload --from <workload task folder> --out <dir>   (see WorkloadPatch)
    static int PatchWorkload(List<string> args)
    {
        var options = Options("patch-workload", args, ["--from", "--out"]);
        WorkloadPatch.Write(Required(options, "--from", "patch-workload"), Required(options, "--out", "patch-workload"));
        return 0;
    }

    // Options of the form --name <value>, each at most once; anything else is an error.
    static Dictionary<string, string> Options(string command, List<string> args, string[] known, List<string>? positional = null, string[]? repeatable = null, List<(string, string)>? repeated = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (repeatable?.Contains(a) == true)
                repeated!.Add((a, NextArg(args, ref i, a)));
            else if (known.Contains(a))
            {
                if (!values.TryAdd(a, NextArg(args, ref i, a)))
                    throw new AppleToolException($"apple-tools: {command}: '{a}' was given twice.");
            }
            else if (positional is not null && !a.StartsWith('-'))
                positional.Add(a);
            else
                throw new AppleToolException($"apple-tools: {command}: unknown argument '{a}'. See `apple-tools help`.");
        }
        return values;
    }

    static string Required(Dictionary<string, string> o, string name, string command) =>
        o.TryGetValue(name, out var v) ? v : throw new AppleToolException($"apple-tools: {command} needs {name}. See `apple-tools help`.");

    static int DoctorTool(List<string> args)
    {
        var o = Options("doctor", args, ["--p12", "--password-file", "--profile", "--bundle-id", "--zig", "--dotnet"]);
        var findings = Doctor.Run(new Doctor.Options
        {
            P12 = o.GetValueOrDefault("--p12"),
            P12PasswordFile = o.GetValueOrDefault("--password-file"),
            Profile = o.GetValueOrDefault("--profile"),
            BundleId = o.GetValueOrDefault("--bundle-id"),
            Zig = o.GetValueOrDefault("--zig"),
            Dotnet = o.GetValueOrDefault("--dotnet") ?? DotnetInstall.DefaultHost(),
        });
        Console.WriteLine(Doctor.Format(findings));
        int failures = findings.Count(f => f.Status == Doctor.Status.Fail);
        int warnings = findings.Count(f => f.Status == Doctor.Status.Warn);
        Console.WriteLine(failures == 0
            ? $"Ready{(warnings > 0 ? $", with {warnings} warning(s)" : "")}."
            : $"{failures} problem(s) to fix before building.");
        return failures == 0 ? 0 : 1;
    }

    static int InstallWorkload(List<string> args)
    {
        var positional = new List<string>();
        var o = Options("install-workload", args, ["--dotnet", "--platforms"], positional);
        if (positional.Count > 1)
            throw new AppleToolException("apple-tools: install-workload takes one version (e.g. 26.5.10318, or latest).");
        var platforms = o.GetValueOrDefault("--platforms")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return WorkloadInstaller.RunAsync(positional.FirstOrDefault(), o.GetValueOrDefault("--dotnet") ?? DotnetInstall.DefaultHost(), Console.Out, platforms).GetAwaiter().GetResult();
    }

    static int SigningRequestTool(List<string> args)
    {
        const string command = "signing-request";
        var o = Options(command, args, ["--name", "--email", "--country", "--key", "--csr", "--key-password-file"]);
        string keyPath = Required(o, "--key", command), csrPath = Required(o, "--csr", command);
        foreach (var path in new[] { keyPath, csrPath })
            if (File.Exists(path))
                throw new AppleToolException($"apple-tools: '{path}' already exists; not overwriting it.");
        string? keyPassword = o.TryGetValue("--key-password-file", out var kp) ? SigningRequests.ReadPassword(kp) : null;
        var (key, csr) = SigningRequests.Create(Required(o, "--name", command), Required(o, "--email", command), o.GetValueOrDefault("--country"), keyPassword);
        SigningRequests.WritePrivateFile(keyPath, System.Text.Encoding.ASCII.GetBytes(key));
        File.WriteAllText(csrPath, csr);
        Console.WriteLine($"""
            Wrote the private key to {keyPath}{(keyPassword is null ? " (unencrypted: keep it private, or pass --key-password-file)" : " (encrypted)")}
            and the certificate signing request to {csrPath}.

            Next:
              1. At https://developer.apple.com/account/resources/certificates/add choose
                 "Apple Development", upload {Path.GetFileName(csrPath)} and download the certificate (.cer).
              2. apple-tools signing-import --key {keyPath} --cert <downloaded .cer> --out dev.p12 --password-file <file>
            """);
        return 0;
    }

    static int SigningImportTool(List<string> args)
    {
        const string command = "signing-import";
        var chain = new List<(string, string)>();
        var o = Options(command, args, ["--key", "--cert", "--out", "--password-file", "--key-password-file"], repeatable: ["--chain"], repeated: chain);
        string outPath = Required(o, "--out", command);
        string? keyPassword = o.TryGetValue("--key-password-file", out var kp) ? SigningRequests.ReadPassword(kp) : null;
        string password = o.TryGetValue("--password-file", out var pf) ? SigningRequests.ReadPassword(pf) : "";
        byte[] p12 = SigningRequests.CreateP12(File.ReadAllText(Required(o, "--key", command)), keyPassword,
            File.ReadAllBytes(Required(o, "--cert", command)), chain.Select(c => File.ReadAllBytes(c.Item2)), password);
        SigningRequests.WritePrivateFile(outPath, p12);
        // Read it back the way the build will.
        var identity = SigningIdentities.LoadP12(outPath, o.GetValueOrDefault("--password-file"));
        Console.WriteLine($"Wrote {outPath}: '{identity.CommonName}', team {identity.TeamId}, valid until {identity.Certificate.NotAfter:yyyy-MM-dd}.");
        Console.WriteLine($"Build with -p:AppleToolsSignP12File={outPath}{(password.Length > 0 ? $" -p:AppleToolsSignP12PasswordFile={o["--password-file"]}" : "")} -p:AppleToolsProvisioningProfile=<profile>.");
        if (password.Length == 0)
            Console.WriteLine("The .p12 has no password; pass --password-file to set one.");
        return 0;
    }

    static int ProvisionTool(List<string> args)
    {
        const string command = "provision";
        var o = Options(command, args, ["--key-id", "--issuer-id", "--key", "--bundle-id", "--out", "--p12", "--password-file", "--udid", "--device-name", "--name", "--email"]);
        string? udid = o.GetValueOrDefault("--udid"), deviceName = o.GetValueOrDefault("--device-name");
        if (udid is null)
        {
            // The connected device, if a device tool sees exactly one.
            try
            {
                var tools = Device.Tools.Find();
                foreach (var b in Device.Backends(tools, null))
                {
                    var devices = Device.List(tools, b, Device.RunProcess);
                    if (devices.Count == 1)
                    {
                        (udid, deviceName) = (devices[0].Udid, deviceName ?? devices[0].Name);
                        break;
                    }
                }
            }
            catch (Exception e) when (e is AppleToolException or System.Text.Json.JsonException or IOException)
            {
            }
        }
        using var key = AppStoreConnect.LoadKey(Required(o, "--key", command));
        using var http = new HttpClient();
        var client = new AppStoreConnect(http, Required(o, "--key-id", command), Required(o, "--issuer-id", command), key);
        var result = client.Provision(new AppStoreConnect.ProvisionOptions(
            Required(o, "--bundle-id", command), Required(o, "--out", command),
            o.GetValueOrDefault("--p12"), o.GetValueOrDefault("--password-file"),
            o.GetValueOrDefault("--name"), o.GetValueOrDefault("--email"),
            udid, deviceName)).GetAwaiter().GetResult();
        foreach (var note in result.Notes)
            Console.WriteLine(note);
        Console.WriteLine($"""

            Build and run with:
              dotnet run -r ios-arm64 -p:PublishAot=true -p:_IsPublishing=true \
                -p:AppleToolsSignP12File={result.P12}{(result.PasswordFile.Length > 0 ? $" -p:AppleToolsSignP12PasswordFile={result.PasswordFile}" : "")} \
                -p:AppleToolsProvisioningProfile={result.Profile}
            """);
        return 0;
    }

    static int ProfileDump(List<string> args)
    {
        const string command = "profile-dump";
        var positional = new List<string>();
        var o = Options(command, args, ["--p12", "--password-file", "--bundle-id"], positional);
        if (positional.Count != 1)
            throw new AppleToolException("apple-tools: profile-dump takes one .mobileprovision file. See `apple-tools help`.");
        var profile = Provisioning.Load(File.ReadAllBytes(positional[0]));
        Console.WriteLine(DescribeProfile(profile));
        if (!o.TryGetValue("--p12", out var p12))
        {
            if (o.TryGetValue("--bundle-id", out var id))
                Console.WriteLine(profile.AppIdFor(id) is string appId ? $"Covers {id} as {appId}." : $"Does not cover {id}.");
            return 0;
        }
        var identity = SigningIdentities.LoadP12(p12, o.GetValueOrDefault("--password-file"));
        string? covered = profile.CheckSigning(identity, p12, o.GetValueOrDefault("--bundle-id"), DateTime.UtcNow);
        Console.WriteLine($"'{identity.CommonName}' from {p12} can sign with this profile{(covered is null ? "" : $", for {o["--bundle-id"]} as {covered}")}.");
        return 0;
    }

    public static string DescribeProfile(Provisioning p)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Name:          {p.Name}");
        sb.AppendLine($"UUID:          {p.Uuid}");
        sb.AppendLine($"Type:          {p.DistributionType}");
        sb.AppendLine($"Team:          {(p.TeamName.Length > 0 ? $"{p.TeamName} ({p.TeamId})" : p.TeamId)}");
        sb.AppendLine($"App ID:        {p.ApplicationIdentifier}");
        sb.AppendLine($"Platforms:     {(p.Platforms.Count > 0 ? string.Join(", ", p.Platforms) : "(not listed)")}");
        if (p.CreationDate is DateTime created)
            sb.AppendLine($"Created:       {created:yyyy-MM-dd}");
        sb.AppendLine($"Expires:       {(p.Expiration == DateTime.MaxValue ? "(not listed)" : $"{p.Expiration:yyyy-MM-dd}{(p.Expiration < DateTime.UtcNow ? "  EXPIRED" : "")}")}");
        sb.AppendLine($"Certificates:  {p.DeveloperCertificates.Count}");
        foreach (var c in p.DeveloperCertificates)
            sb.AppendLine($"  {c.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false)}  SHA-1 {c.Thumbprint}  until {c.NotAfter:yyyy-MM-dd}");
        sb.AppendLine($"Devices:       {(p.Devices.Count > 0 ? p.Devices.Count.ToString() : p.DistributionType == "InHouse" ? "all (enterprise)" : "none")}");
        foreach (var d in p.Devices)
            sb.AppendLine($"  {d}");
        sb.AppendLine($"Entitlements:  {p.Entitlements.Count}");
        foreach (var (key, value) in p.Entitlements.OrderBy(e => e.Key, StringComparer.Ordinal))
            sb.AppendLine($"  {key} = {EntitlementValue(value)}");
        return sb.ToString().TrimEnd();
    }

    static string EntitlementValue(object value) => value switch
    {
        bool b => b ? "true" : "false",
        string s => s,
        List<object> l => "[" + string.Join(", ", l.Select(EntitlementValue)) + "]",
        Dictionary<string, object> d => "{" + string.Join(", ", d.Select(e => $"{e.Key}: {EntitlementValue(e.Value)}")) + "}",
        _ => value.ToString() ?? "",
    };

    // ibtool [--errors --warnings --notices --output-format xml1 ...] (--compilation-directory <dir> | --compile <path>) <input>...
    // Prints the result plist the workload's IBTool task parses.
    static int IbTool(List<string> args)
    {
        string? directory = null, compileTo = null, link = null;
        var inputs = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--compilation-directory": directory = NextArg(args, ref i, args[i]); break;
                case "--compile": compileTo = NextArg(args, ref i, args[i]); break;
                case "--output-format" or "--minimum-deployment-target" or "--target-device" or "--sdk" or "--module"
                    or "--output-partial-info-plist" or "--target-device-family" or "--platform":
                    NextArg(args, ref i, args[i]); break;
                case "--link": link = NextArg(args, ref i, args[i]); break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                        break; // --errors, --warnings, --notices, --auto-activate-custom-fonts, ...
                    inputs.Add(args[i]);
                    break;
            }
        }

        var errors = new List<object>();
        // --link: the workload compiles each storyboard on its own, then links them into one folder.
        // Linking merges storyboards that reference each other (storyboard references), which isn't
        // supported, so it is a copy of each compiled storyboard.
        if (link is not null)
        {
            foreach (var input in inputs)
            {
                if (!Directory.Exists(input) || !input.TrimEnd('/', '\\').EndsWith(".storyboardc", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new Dictionary<string, object>(StringComparer.Ordinal) { ["description"] = $"{input}: ibtool --link expects compiled storyboards" });
                    continue;
                }
                string target = Path.Combine(link, Path.GetFileName(input.TrimEnd('/', '\\')));
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                Ditto.Run([input.TrimEnd('/', '\\') + "/", target]);
            }
        }
        else
        foreach (var input in inputs)
        {
            try
            {
                string outDir = directory ?? Path.GetDirectoryName(Path.GetFullPath(compileTo ?? input))!;
                var written = InterfaceBuilder.Compile(input, outDir);
                // --compile names the output itself.
                if (compileTo is not null && directory is null && written.Count == 1 && !string.Equals(written[0], Path.GetFullPath(compileTo), StringComparison.Ordinal))
                    File.Move(written[0], compileTo, overwrite: true);
            }
            catch (Exception e) when (e is InterfaceBuilder.CompileError or System.Xml.XmlException)
            {
                if (Environment.GetEnvironmentVariable("APPLETOOLS_IBTOOL_TRACE") is { Length: > 0 })
                    Console.Error.WriteLine(e);
                errors.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["description"] = $"{input}: {e.Message} (see docs/reference.md for what this ibtool supports; build on a Mac with Xcode for anything else)",
                });
            }
        }

        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["com.apple.ibtool.document.errors"] = new Dictionary<string, object>(StringComparer.Ordinal),
            ["com.apple.ibtool.document.notices"] = new Dictionary<string, object>(StringComparer.Ordinal),
            ["com.apple.ibtool.document.warnings"] = new Dictionary<string, object>(StringComparer.Ordinal),
        };
        if (errors.Count > 0)
            result["com.apple.ibtool.errors"] = errors;
        Console.Out.Write(System.Text.Encoding.UTF8.GetString(Plist.WriteXml(result)));
        return errors.Count > 0 ? 1 : 0;
    }

    // actool [--errors --warnings --notices --output-format xml1 ...] --compile <dir> [--app-icon <name>]
    //        [--target-device <idiom>]... [--output-partial-info-plist <path>] <catalog.xcassets>...
    // Prints the result plist the workload's ACTool task parses.
    static int AcTool(List<string> args)
    {
        string? compile = null, appIcon = null, partialInfo = null, platform = null;
        var devices = new List<string>();
        var catalogs = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--compile": compile = NextArg(args, ref i, args[i]); break;
                case "--app-icon": appIcon = NextArg(args, ref i, args[i]); break;
                case "--target-device": devices.Add(NextArg(args, ref i, args[i])); break;
                case "--output-partial-info-plist": partialInfo = NextArg(args, ref i, args[i]); break;
                case "--platform": platform = NextArg(args, ref i, args[i]); break;
                case "--output-format" or "--minimum-deployment-target" or "--ui-framework-family" or "--product-type" or "--launch-image"
                    or "--filter-for-device-model" or "--filter-for-device-os-version" or "--asset-pack-output-specifications"
                    or "--development-region" or "--optimization":
                    NextArg(args, ref i, args[i]); break;
                case "--enable-on-demand-resources":
                    if (i + 1 < args.Count && args[i + 1] is "YES" or "NO")
                        i++;
                    break;
                case "--accent-color" or "--alternate-app-icon" or "--complication" or "--sticker-pack-identifier-prefix" or "--widget-background-color":
                    return AcToolResult([], [$"This actool does not support {args[i]}; build on a Mac with Xcode for that."]);
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                        break; // --errors, --warnings, --notices, --compress-pngs, --include-all-app-icons, ...
                    catalogs.Add(args[i]);
                    break;
            }
        }
        if (compile is null)
            throw new AppleToolException("apple-tools: actool needs --compile <directory>.");

        try
        {
            return AcToolResult(AssetCatalog.Compile(catalogs, new AssetCatalog.Options(compile, appIcon, devices, partialInfo, platform)), []);
        }
        catch (AssetCatalog.CompileError e)
        {
            return AcToolResult([], [$"{e.Message} (This actool compiles app icons and PNG image sets only; build on a Mac with Xcode for anything else)"]);
        }
    }

    static int AcToolResult(List<string> outputs, List<string> errors)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["com.apple.actool.compilation-results"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["output-files"] = outputs.Select(Path.GetFullPath).Cast<object>().ToList(),
            },
        };
        if (errors.Count > 0)
            result["com.apple.actool.errors"] = errors.Select(e => (object)new Dictionary<string, object>(StringComparer.Ordinal) { ["description"] = e }).ToList();
        Console.Out.Write(System.Text.Encoding.UTF8.GetString(Plist.WriteXml(result)));
        return errors.Count > 0 ? 1 : 0;
    }

    static int RunDitto(List<string> args)
    {
        Ditto.Run(args);
        return 0;
    }

    // synthetic-xcode --out <Xcode.app> --xcode-version <x.y> --sdk-version <x.y> [--workload-versions <Versions.plist>]
    static int SyntheticXcodeTool(List<string> args)
    {
        string? output = null, xcode = null, sdk = null, versions = null;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--out": output = NextArg(args, ref i, "--out"); break;
                case "--xcode-version": xcode = NextArg(args, ref i, "--xcode-version"); break;
                case "--sdk-version": sdk = NextArg(args, ref i, "--sdk-version"); break;
                case "--workload-versions": versions = NextArg(args, ref i, "--workload-versions"); break;
                default: throw new AppleToolException($"apple-tools: unknown synthetic-xcode option '{args[i]}'.");
            }
        }
        if (output is null || xcode is null || sdk is null)
            throw new AppleToolException("usage: synthetic-xcode --out <Xcode.app> --xcode-version <x.y> --sdk-version <x.y> [--workload-versions <Versions.plist>]");
        SyntheticXcode.Write(output, xcode, sdk, versions is not null && File.Exists(versions) ? SyntheticXcode.CatalystVersionMap(File.ReadAllBytes(versions)) : null);
        return 0;
    }

    // objc-shims --out <dir> (<assembly> | @<file listing assemblies>)...
    static int ObjCShimsTool(List<string> args)
    {
        string? output = null;
        var assemblies = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--out")
                output = NextArg(args, ref i, "--out");
            else if (args[i].StartsWith('@'))
                assemblies.AddRange(File.ReadAllLines(args[i][1..]).Where(l => l.Trim().Length > 0));
            else
                assemblies.Add(args[i]);
        }
        if (output is null || assemblies.Count == 0)
            throw new AppleToolException("usage: objc-shims --out <dir> (<assembly> | @<file>)...");
        var r = ObjCShims.Generate(assemblies, output);
        Console.WriteLine($"apple-tools: Objective-C declarations for {r.Classes} classes, {r.Protocols} protocols and {r.Structs} structs written to {output}.");
        return 0;
    }

    // strip [-i] -s <list> <executable>: what the workload runs after dsymutil (Strip.cs; Apple's
    // own strip rejects zig-linked binaries over the debug map's absolute symbols). Other forms
    // leave the file as it is.
    static int Strip(List<string> args)
    {
        string? list = null;
        bool ignoreMissing = false, other = false;
        var files = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-s": list = NextArg(args, ref i, "-s"); break;
                case "-i": ignoreMissing = true; break;
                case "-o": other = true; NextArg(args, ref i, "-o"); break;
                default:
                    if (args[i].StartsWith('-'))
                        other = true;
                    else
                        files.Add(args[i]);
                    break;
            }
        }
        if (list is null || other)
            return 0;
        var save = Majorsilence.AppleTools.Strip.ReadList(list);
        foreach (var file in files)
            Majorsilence.AppleTools.Strip.Run(file, save, ignoreMissing);
        return 0;
    }

    // dsymutil [-num-threads N] [-z | --minimize] [--flat] -o <X.dSYM> <executable>
    // Builds the .dSYM from the debug map and the object files the linker read (DSym.cs).
    // `--help` is the ILCompiler targets' probe.
    static int DSymUtil(List<string> args)
    {
        if (args is ["--help"])
            return Print("OVERVIEW: Majorsilence.AppleTools dsymutil stand-in");
        string? output = null, input = null;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-o":
                    output = NextArg(args, ref i, a);
                    break;
                case "-num-threads" or "--num-threads" or "-j":
                    NextArg(args, ref i, a);
                    break;
                // Accelerator tables and pubnames are not written either way.
                case "-z" or "--minimize" or "-minimize":
                    break;
                default:
                    if (a.StartsWith('-'))
                        throw new AppleToolException($"apple-tools: dsymutil option '{a}' is not supported.");
                    input = a;
                    break;
            }
        }
        if (input is null)
            throw new AppleToolException("apple-tools: dsymutil was called without an input file.");
        output ??= input + ".dSYM";
        if (Directory.Exists(output))
            Directory.Delete(output, recursive: true);
        string warningsFile = DSym.WarningsFile(output);
        File.Delete(warningsFile);
        var warnings = DSym.Write(input, output);
        foreach (var warning in warnings)
            Console.Error.WriteLine("warning: " + warning);
        // The workload's DSymUtil task logs a tool's output only when it fails, so these would
        // go unseen: the package's targets report this file's lines as build warnings.
        var summary = DSym.SummarizeWarnings(warnings);
        if (summary.Count > 0)
            File.WriteAllLines(warningsFile, summary.Select(w => $"apple-tools: dsymutil {Path.GetFileName(input)}: {w}"));
        return 0;
    }

    static string DeveloperDir() =>
        Environment.GetEnvironmentVariable("DEVELOPER_DIR") is { Length: > 0 } d
            ? d
            : throw new AppleToolException("apple-tools: DEVELOPER_DIR is not set, so the Xcode location is unknown.");

    // The directory of generated PATH wrappers (one per tool name).
    static string ToolsBin() =>
        Environment.GetEnvironmentVariable("APPLETOOLS_XCODE_BIN") is { Length: > 0 } b
            ? b
            : throw new AppleToolException("apple-tools: APPLETOOLS_XCODE_BIN is not set.");

    static string Zig() =>
        Environment.GetEnvironmentVariable("APPLETOOLS_ZIG") is { Length: > 0 } z
            ? z
            : throw new AppleToolException("apple-tools: APPLETOOLS_ZIG is not set, so zig cannot be found.");

    // zig's lib directory, as zig reports it: a zig from PATH (UseExternalZig) has no directory in
    // APPLETOOLS_ZIG, and packaged zigs (Homebrew, distributions) keep lib somewhere else.
    static string ZigLibDir()
    {
        string zig = Zig();
        try
        {
            using var p = Process.Start(new ProcessStartInfo(zig, "env") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            var m = System.Text.RegularExpressions.Regex.Match(output, "\\.lib_dir = \"((?:[^\"\\\\]|\\\\.)*)\"");
            if (p.ExitCode == 0 && m.Success)
                return m.Groups[1].Value.Replace("\\\\", "\\");
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
        return Path.Combine(Path.GetDirectoryName(zig)!, "lib");
    }

    // "<sdks>/iPhoneOS26.5.sdk" -> "26.5"
    static string SdkVersion(string sdkPath, string platform) =>
        Path.GetFileNameWithoutExtension(sdkPath).Substring(platform.Length);

    static string NextArg(List<string> args, ref int i, string flag) =>
        i + 1 < args.Count ? args[++i] : throw new AppleToolException($"apple-tools: '{flag}' is missing its value.");

    static int Print(string s)
    {
        Console.WriteLine(s);
        return 0;
    }

    static int Done(Action action)
    {
        action();
        return 0;
    }

    // command -v <name>: print where <name> resolves on PATH (with PATHEXT on Windows); exit 1 if nowhere.
    static int CommandV(List<string> args)
    {
        if (args is not ["-v", var name])
            throw new AppleToolException("apple-tools: only `command -v <name>` is supported.");
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries).Prepend("")
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in extensions)
            {
                string candidate = Path.Combine(dir.Trim('"'), name + ext);
                if (File.Exists(candidate))
                    return Print(candidate);
            }
        return 1;
    }

    // APPLETOOLS_DEBUG=1: log the commands run and keep per-link temporary files.
    static readonly bool Debug = Environment.GetEnvironmentVariable("APPLETOOLS_DEBUG") is "1" or "true";

    static int Exec(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string?>? environment = null, System.Text.StringBuilder? stderr = null)
    {
        if (Debug)
            Console.Error.WriteLine("apple-tools: " + string.Join(' ', (environment ?? new Dictionary<string, string?>()).Select(e => $"{e.Key}={e.Value}").Append(fileName).Concat(arguments).Select(a => a.Contains(' ') ? $"'{a}'" : a)));
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardError = stderr is not null };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        foreach (var (k, v) in environment ?? new Dictionary<string, string?>())
        {
            if (v is null)
                psi.Environment.Remove(k);
            else
                psi.Environment[k] = v;
        }
        using var p = Process.Start(psi) ?? throw new AppleToolException($"apple-tools: failed to start '{fileName}'.");
        if (stderr is not null)
            stderr.Append(p.StandardError.ReadToEnd());
        p.WaitForExit();
        return p.ExitCode;
    }
}
