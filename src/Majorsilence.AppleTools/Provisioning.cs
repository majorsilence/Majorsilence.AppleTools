using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace Majorsilence.AppleTools;

/// <summary>
/// A provisioning profile (<c>.mobileprovision</c>): a CMS-signed property list from Apple's
/// developer portal naming the team, the app IDs and devices it covers, the certificates allowed
/// to sign with it, and the entitlements it grants. Read here instead of the workload's
/// Keychain/profile-folder lookup (DetectSigningIdentity), with the same matching rules as the
/// MIT-licensed dotnet/macios (DetectSigningIdentity.ConstructValidAppId) and dotnet/macios-devtools
/// (MobileProvision.DistributionType).
/// </summary>
public sealed class Provisioning
{
    public required string Uuid { get; init; }
    public required string Name { get; init; }
    public required string TeamId { get; init; }
    public required string AppIdPrefix { get; init; }
    public required string ApplicationIdentifier { get; init; }
    public required DateTime Expiration { get; init; }
    public required IReadOnlyList<X509Certificate2> DeveloperCertificates { get; init; }
    public required IReadOnlyList<string> Platforms { get; init; }
    public required string DistributionType { get; init; }
    public string TeamName { get; init; } = "";
    public DateTime? CreationDate { get; init; }
    /// <summary>The device UDIDs a development or ad hoc profile is limited to; empty otherwise.</summary>
    public IReadOnlyList<string> Devices { get; init; } = [];
    public IReadOnlyDictionary<string, object> Entitlements { get; init; } = new Dictionary<string, object>();

    /// <summary>
    /// The folder the workload searches for profiles (dotnet/macios-devtools
    /// MobileProvision.ProfileDirectories): Xcode's, or on Windows the one Visual Studio fills.
    /// </summary>
    public static string WorkloadProfileFolder() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Xamarin", "iOS", "Provisioning", "Profiles")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Developer", "Xcode", "UserData", "Provisioning Profiles");

    /// <summary>
    /// Copies <paramref name="profile"/> into <paramref name="folder"/> under its own file name,
    /// replacing it in one step: the projects of a solution may install the same one at once.
    /// </summary>
    public static void Install(string profile, string folder)
    {
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, Path.GetFileName(profile));
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(profile)))
            return;
        string temporary = Path.Combine(folder, Path.GetRandomFileName());
        File.Copy(profile, temporary);
        File.Move(temporary, target, overwrite: true);
    }

    public static Provisioning Load(byte[] data)
    {
        byte[] content;
        try
        {
            var cms = new SignedCms();
            cms.Decode(data);
            content = cms.ContentInfo.Content;
        }
        catch (CryptographicException e)
        {
            throw new AppleToolException($"apple-tools: not a provisioning profile (no CMS envelope): {e.Message}");
        }

        var plist = Plist.ReadDictionary(content);
        string S(string key) => plist.TryGetValue(key, out var v) && v is string s ? s
            : throw new AppleToolException($"apple-tools: the provisioning profile has no {key}.");
        List<object> L(string key) => plist.TryGetValue(key, out var v) && v is List<object> l ? l : [];

        var entitlements = plist.TryGetValue("Entitlements", out var ent) && ent is Dictionary<string, object> d ? d : [];
        string prefix = L("ApplicationIdentifierPrefix").OfType<string>().FirstOrDefault()
            ?? throw new AppleToolException("apple-tools: the provisioning profile has no ApplicationIdentifierPrefix.");

        string type;
        if (plist.ContainsKey("ProvisionedDevices"))
            type = entitlements.TryGetValue("get-task-allow", out var gta) && gta is true ? "Development" : "AdHoc";
        else if (plist.TryGetValue("ProvisionsAllDevices", out var all) && all is true)
            type = "InHouse";
        else
            type = "AppStore";

        return new Provisioning
        {
            Uuid = S("UUID"),
            Name = S("Name"),
            TeamId = L("TeamIdentifier").OfType<string>().FirstOrDefault() ?? prefix,
            AppIdPrefix = prefix,
            ApplicationIdentifier = entitlements.TryGetValue("application-identifier", out var a) && a is string s ? s : "",
            Expiration = plist.TryGetValue("ExpirationDate", out var x) && x is DateTime dt ? dt : DateTime.MaxValue,
            DeveloperCertificates = L("DeveloperCertificates").OfType<byte[]>().Select(b => new X509Certificate2(b)).ToList(),
            Platforms = L("Platform").OfType<string>().ToList(),
            DistributionType = type,
            TeamName = plist.TryGetValue("TeamName", out var tn) && tn is string t ? t : "",
            CreationDate = plist.TryGetValue("CreationDate", out var c) && c is DateTime cd ? cd : null,
            Devices = L("ProvisionedDevices").OfType<string>().ToList(),
            Entitlements = entitlements,
        };
    }

    /// <summary>
    /// Checks that <paramref name="identity"/> can sign with this profile: neither has expired, the
    /// profile is for iOS and lists the certificate, and (when given) it covers
    /// <paramref name="bundleId"/>. Returns the app ID for the bundle ID (null without one); throws
    /// <see cref="AppleToolException"/> with what to fix otherwise.
    /// </summary>
    public string? CheckSigning(SigningIdentity identity, string identitySource, string? bundleId, DateTime utcNow)
    {
        if (identity.Certificate.NotAfter.ToUniversalTime() < utcNow)
            throw new AppleToolException($"apple-tools: the signing certificate '{identity.CommonName}' expired on {identity.Certificate.NotAfter:yyyy-MM-dd}.");
        if (Expiration < utcNow)
            throw new AppleToolException($"apple-tools: the provisioning profile '{Name}' expired on {Expiration:yyyy-MM-dd}.");
        if (Platforms.Count > 0 && !Platforms.Contains("iOS"))
            throw new AppleToolException($"apple-tools: the provisioning profile '{Name}' is for {string.Join(", ", Platforms)}, not iOS.");
        if (!Allows(identity.Certificate))
            throw new AppleToolException($"apple-tools: the provisioning profile '{Name}' does not include the certificate '{identity.CommonName}' from {identitySource}. Download a profile that lists it, or export the matching certificate.");
        if (bundleId is null)
            return null;
        return AppIdFor(bundleId)
            ?? throw new AppleToolException($"apple-tools: the provisioning profile '{Name}' (app ID {ApplicationIdentifier}) does not cover the bundle identifier '{bundleId}'.");
    }

    /// <summary>
    /// The app ID ("TEAMPREFIX.bundle.id") this profile grants for <paramref name="bundleId"/>:
    /// an exact match, or a trailing-wildcard one ("TEAMPREFIX.com.example.*"). Null if it doesn't cover it.
    /// </summary>
    public string? AppIdFor(string bundleId)
    {
        string appId = AppIdPrefix + "." + bundleId;
        if (bundleId.Contains('*') || ApplicationIdentifier.Length == 0)
            return null;
        if (ApplicationIdentifier == appId)
            return appId;
        int star = ApplicationIdentifier.IndexOf('*');
        return star >= 0 && star == ApplicationIdentifier.Length - 1 && appId.StartsWith(ApplicationIdentifier[..star], StringComparison.Ordinal)
            ? appId
            : null;
    }

    public bool Allows(X509Certificate2 certificate) =>
        DeveloperCertificates.Any(c => c.Thumbprint.Equals(certificate.Thumbprint, StringComparison.OrdinalIgnoreCase));
}
