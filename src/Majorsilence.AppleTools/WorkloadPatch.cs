using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Majorsilence.AppleTools;

/// <summary>
/// Works around a dotnet/macios bug that stops .NET 11 Mac Catalyst builds off a Mac: the
/// workload's <c>PrepareAssemblies</c> task sets <c>Application.DeveloperDirectory</c> only on
/// macOS (<c>LinkerConfiguration</c>), then needs it on every host to map the macOS SDK version to
/// the Mac Catalyst one, and fails with "DeveloperDirectory is not set". A copy of the workload's
/// task folder is made, and in it the property falls back to <c>DEVELOPER_DIR</c>, which the build
/// sets to the Xcode folder in use. The installed workload is not changed.
/// </summary>
public static class WorkloadPatch
{
    const string PatchedAssembly = "assembly-preparer.dll";

    /// <summary>
    /// Copies the task folder <paramref name="from"/> to <paramref name="to"/> with the patched
    /// assembly. Files already up to date are left alone, since a reused MSBuild node holds them open.
    /// </summary>
    public static void Write(string from, string to)
    {
        string source = Path.Combine(from, PatchedAssembly);
        if (!File.Exists(source))
            throw new AppleToolException($"apple-tools: the workload has no {PatchedAssembly} in {from}.");

        // Builds of one project (Debug and Release, say) share the folder and may run at once.
        Directory.CreateDirectory(to);
        using var exclusive = Lock(Path.Combine(to, ".lock"));

        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(from, file);
            if (relative == PatchedAssembly)
                continue;
            string copy = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            var original = new FileInfo(file);
            var existing = new FileInfo(copy);
            if (!existing.Exists || existing.Length != original.Length || existing.LastWriteTimeUtc != original.LastWriteTimeUtc)
                File.Copy(file, copy, overwrite: true);
        }

        // The patched file keeps the original's time stamp, which marks what it was made from.
        string patched = Path.Combine(to, PatchedAssembly);
        DateTime stamp = File.GetLastWriteTimeUtc(source);
        if (File.Exists(patched) && File.GetLastWriteTimeUtc(patched) == stamp)
            return;
        string temporary = patched + ".tmp";
        Patch(source, temporary);
        File.SetLastWriteTimeUtc(temporary, stamp);
        File.Move(temporary, patched, overwrite: true);
    }

    // Held until disposed; another process opening it gets an IOException until then.
    static FileStream Lock(string path)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>
    /// Writes <paramref name="source"/> to <paramref name="destination"/> with
    /// <c>Application.DeveloperDirectory</c> returning <c>DEVELOPER_DIR</c> when it was never set.
    /// </summary>
    static void Patch(string source, string destination)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(source)));
        using var module = ModuleDefinition.ReadModule(source, new ReaderParameters { AssemblyResolver = resolver });

        var getter = module.GetType("Xamarin.Bundler.Application")?.Methods
            .FirstOrDefault(m => m.Name == "get_DeveloperDirectory" && m.HasBody)
            ?? throw new AppleToolException($"apple-tools: {source} has no Application.DeveloperDirectory to patch; this workload is newer than apple-tools knows.");

        var environment = new TypeReference("System", "Environment", module, module.TypeSystem.CoreLibrary);
        var getVariable = new MethodReference("GetEnvironmentVariable", module.TypeSystem.String, environment);
        getVariable.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        // return <value> ?? Environment.GetEnvironmentVariable("DEVELOPER_DIR");
        var il = getter.Body.GetILProcessor();
        var ret = getter.Body.Instructions[^1];
        il.InsertBefore(ret, il.Create(OpCodes.Dup));
        il.InsertBefore(ret, il.Create(OpCodes.Brtrue_S, ret));
        il.InsertBefore(ret, il.Create(OpCodes.Pop));
        il.InsertBefore(ret, il.Create(OpCodes.Ldstr, "DEVELOPER_DIR"));
        il.InsertBefore(ret, il.Create(OpCodes.Call, getVariable));
        module.Write(destination);
    }
}
