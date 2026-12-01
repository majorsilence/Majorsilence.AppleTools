using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Majorsilence.AppleTools;

/// <summary>
/// Development signing set up through the App Store Connect API instead of the developer portal:
/// with an API key (Users and Access > Integrations > App Store Connect API, role Developer or
/// higher), make or find the Apple Development certificate, register the app's bundle ID and the
/// device, and make the development provisioning profile - everything a device build needs.
/// The API is Apple's documented REST API (https://developer.apple.com/documentation/appstoreconnectapi);
/// requests are authorized with a short-lived ES256 token signed with the key.
/// </summary>
public sealed class AppStoreConnect(HttpClient http, string keyId, string issuerId, ECDsa key, Func<DateTimeOffset>? clock = null)
{
    public const string BaseUrl = "https://api.appstoreconnect.apple.com/v1/";

    readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Reads an App Store Connect API key (AuthKey_XXXX.p8, PKCS#8 PEM).</summary>
    public static ECDsa LoadKey(string p8Path)
    {
        var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(p8Path));
        return key;
    }

    /// <summary>The API token: a JWT signed with ES256, valid for 20 minutes (the most Apple allows).</summary>
    public string Token()
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        long iat = _now().ToUnixTimeSeconds();
        string header = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["alg"] = "ES256", ["kid"] = keyId, ["typ"] = "JWT" }));
        string payload = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["iss"] = issuerId, ["iat"] = iat, ["exp"] = iat + 1200, ["aud"] = "appstoreconnect-v1" }));
        byte[] signature = key.SignData(Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return header + "." + payload + "." + B64(signature);
    }

    async Task<JsonNode?> Send(HttpMethod method, string path, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token());
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            string detail = text;
            try
            {
                detail = string.Join("; ", JsonNode.Parse(text)?["errors"]?.AsArray().Select(e => $"{e?["title"]}: {e?["detail"]}") ?? []);
            }
            catch (JsonException)
            {
            }
            throw new AppleToolException($"apple-tools: App Store Connect {method} {path.Split('?')[0]} failed ({(int)response.StatusCode}): {detail}");
        }
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    static string Q(string s) => Uri.EscapeDataString(s);

    static JsonObject Resource(string type, JsonObject attributes, JsonObject? relationships = null)
    {
        var data = new JsonObject { ["type"] = type, ["attributes"] = attributes };
        if (relationships is not null)
            data["relationships"] = relationships;
        return new JsonObject { ["data"] = data };
    }

    static JsonObject Ref(string type, string id) => new() { ["data"] = new JsonObject { ["type"] = type, ["id"] = id } };

    public sealed record Certificate(string Id, string SerialNumber, byte[] Content);

    public async Task<List<Certificate>> DevelopmentCertificates()
    {
        var r = await Send(HttpMethod.Get, "certificates?filter[certificateType]=DEVELOPMENT,IOS_DEVELOPMENT&limit=200");
        return [.. r!["data"]!.AsArray().Select(c => new Certificate(
            (string)c!["id"]!,
            (string?)c["attributes"]?["serialNumber"] ?? "",
            Convert.FromBase64String((string?)c["attributes"]?["certificateContent"] ?? "")))];
    }

    public async Task<Certificate> CreateDevelopmentCertificate(string csrPem)
    {
        var r = await Send(HttpMethod.Post, "certificates", Resource("certificates", new JsonObject
        {
            ["certificateType"] = "DEVELOPMENT",
            ["csrContent"] = csrPem,
        }));
        var c = r!["data"]!;
        return new Certificate((string)c["id"]!, (string?)c["attributes"]?["serialNumber"] ?? "", Convert.FromBase64String((string)c["attributes"]!["certificateContent"]!));
    }

    /// <summary>The bundle ID resource for an identifier, registered (as an iOS app ID) if missing.</summary>
    public async Task<(string Id, bool Created)> BundleId(string identifier)
    {
        var r = await Send(HttpMethod.Get, $"bundleIds?filter[identifier]={Q(identifier)}&limit=200");
        // The filter also matches identifiers that contain this one.
        var found = r!["data"]!.AsArray().FirstOrDefault(b => (string?)b?["attributes"]?["identifier"] == identifier);
        if (found is not null)
            return ((string)found["id"]!, false);
        var created = await Send(HttpMethod.Post, "bundleIds", Resource("bundleIds", new JsonObject
        {
            ["identifier"] = identifier,
            ["name"] = "apple tools " + new string(identifier.Select(c => char.IsAsciiLetterOrDigit(c) ? c : ' ').ToArray()),
            ["platform"] = "IOS",
        }));
        return ((string)created!["data"]!["id"]!, true);
    }

    /// <summary>The device resource for a UDID, registered if missing.</summary>
    public async Task<(string Id, bool Created)> Device(string udid, string name)
    {
        var r = await Send(HttpMethod.Get, $"devices?filter[udid]={Q(udid)}&limit=200");
        var found = r!["data"]!.AsArray().FirstOrDefault(d => string.Equals((string?)d?["attributes"]?["udid"], udid, StringComparison.OrdinalIgnoreCase));
        if (found is not null)
            return ((string)found["id"]!, false);
        var created = await Send(HttpMethod.Post, "devices", Resource("devices", new JsonObject
        {
            ["name"] = name,
            ["udid"] = udid,
            ["platform"] = "IOS",
        }));
        return ((string)created!["data"]!["id"]!, true);
    }

    /// <summary>The enabled iOS devices registered on the account.</summary>
    public async Task<List<string>> EnabledIosDevices()
    {
        var r = await Send(HttpMethod.Get, "devices?filter[platform]=IOS&filter[status]=ENABLED&limit=200");
        return [.. r!["data"]!.AsArray().Select(d => (string)d!["id"]!)];
    }

    /// <summary>
    /// Makes the development profile named <paramref name="name"/> for the bundle ID, certificate
    /// and devices, replacing a profile of that name (profiles can't be edited, so a new device
    /// means a new profile). Returns the .mobileprovision bytes.
    /// </summary>
    public async Task<byte[]> DevelopmentProfile(string name, string bundleIdId, string certificateId, IEnumerable<string> deviceIds)
    {
        var existing = await Send(HttpMethod.Get, $"profiles?filter[name]={Q(name)}&limit=200");
        foreach (var p in existing!["data"]!.AsArray().Where(p => (string?)p?["attributes"]?["name"] == name))
            await Send(HttpMethod.Delete, $"profiles/{(string)p!["id"]!}");
        var devices = new JsonArray();
        foreach (var id in deviceIds.Distinct())
            devices.Add(new JsonObject { ["type"] = "devices", ["id"] = id });
        var created = await Send(HttpMethod.Post, "profiles", Resource("profiles",
            new JsonObject { ["name"] = name, ["profileType"] = "IOS_APP_DEVELOPMENT" },
            new JsonObject
            {
                ["bundleId"] = Ref("bundleIds", bundleIdId),
                ["certificates"] = new JsonObject { ["data"] = new JsonArray(new JsonObject { ["type"] = "certificates", ["id"] = certificateId }) },
                ["devices"] = new JsonObject { ["data"] = devices },
            }));
        return Convert.FromBase64String((string)created!["data"]!["attributes"]!["profileContent"]!);
    }

    // ------------------------------------------------------------------ the command

    public sealed record ProvisionOptions(
        string BundleId, string OutDir,
        string? P12 = null, string? P12PasswordFile = null,
        string? Name = null, string? Email = null,
        string? Udid = null, string? DeviceName = null);

    public sealed record ProvisionResult(string P12, string PasswordFile, string Profile, List<string> Notes);

    /// <summary>
    /// Everything a development device build needs, in <see cref="ProvisionOptions.OutDir"/>: the
    /// .p12 (a new key and certificate, unless one is given), its password file, and the profile.
    /// </summary>
    public async Task<ProvisionResult> Provision(ProvisionOptions o)
    {
        var notes = new List<string>();
        Directory.CreateDirectory(o.OutDir);
        string p12Path, passwordPath;
        Certificate certificate;
        if (o.P12 is not null)
        {
            var identity = SigningIdentities.LoadP12(o.P12, o.P12PasswordFile);
            string serial = identity.Certificate.SerialNumber;
            certificate = (await DevelopmentCertificates()).FirstOrDefault(c => string.Equals(c.SerialNumber.TrimStart('0'), serial.TrimStart('0'), StringComparison.OrdinalIgnoreCase))
                ?? throw new AppleToolException($"apple-tools: the certificate in {o.P12} ('{identity.CommonName}', serial {serial}) is not a development certificate of this App Store Connect account.");
            p12Path = o.P12;
            passwordPath = o.P12PasswordFile ?? "";
            notes.Add($"Using the certificate in {o.P12} ('{identity.CommonName}').");
        }
        else
        {
            p12Path = Path.Combine(o.OutDir, "dev.p12");
            passwordPath = Path.Combine(o.OutDir, "dev.p12.password");
            foreach (var path in new[] { p12Path, passwordPath })
                if (File.Exists(path))
                    throw new AppleToolException($"apple-tools: '{path}' already exists; pass it with --p12 (and --password-file) to reuse it, or choose another --out.");
            var (keyPem, csrPem) = SigningRequests.Create(o.Name ?? "apple-tools", o.Email ?? "apple-tools@example.invalid", null, null);
            certificate = await CreateDevelopmentCertificate(csrPem);
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            SigningRequests.WritePrivateFile(passwordPath, Encoding.ASCII.GetBytes(password + "\n"));
            SigningRequests.WritePrivateFile(p12Path, SigningRequests.CreateP12(keyPem, null, certificate.Content, [], password));
            using var cert = new X509Certificate2(certificate.Content);
            notes.Add($"Made a new Apple Development certificate ('{cert.GetNameInfo(X509NameType.SimpleName, false)}', valid until {cert.NotAfter:yyyy-MM-dd}); its key is only in {p12Path}.");
        }

        var (bundleIdId, bundleCreated) = await BundleId(o.BundleId);
        if (bundleCreated)
            notes.Add($"Registered the app ID {o.BundleId}.");
        if (o.Udid is not null)
        {
            var (_, deviceCreated) = await Device(o.Udid, o.DeviceName ?? "apple-tools " + o.Udid[..Math.Min(8, o.Udid.Length)]);
            if (deviceCreated)
                notes.Add($"Registered the device {o.Udid}.");
        }
        var devices = await EnabledIosDevices();
        if (devices.Count == 0)
            throw new AppleToolException("apple-tools: the account has no registered iOS devices; connect one (or pass --udid) so it can be registered.");

        string name = "apple-tools " + o.BundleId;
        byte[] profile = await DevelopmentProfile(name, bundleIdId, certificate.Id, devices);
        string profilePath = Path.Combine(o.OutDir, o.BundleId + ".mobileprovision");
        File.WriteAllBytes(profilePath, profile);
        notes.Add($"Made the development profile '{name}' for {devices.Count} device(s).");
        return new ProvisionResult(p12Path, passwordPath, profilePath, notes);
    }
}
