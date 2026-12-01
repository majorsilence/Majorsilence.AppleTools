using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// apple-tools provision against a fake App Store Connect API: the requests it makes and what it
// writes. (Apple's API is not called here.)
public class AppStoreConnectTests
{
    sealed class FakeApi : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, JsonNode? Body, string? Auth)> Requests = [];
        public readonly Func<string, string, JsonNode?, (HttpStatusCode, string)> Respond;

        public FakeApi(Func<string, string, JsonNode?, (HttpStatusCode, string)> respond) => Respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.PathAndQuery.Replace("/v1/", "");
            JsonNode? body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add((request.Method.Method, Uri.UnescapeDataString(path), body, request.Headers.Authorization?.ToString()));
            var (status, json) = Respond(request.Method.Method, Uri.UnescapeDataString(path), body);
            return new HttpResponseMessage(status) { Content = new StringContent(json) };
        }
    }

    // A certificate the fake API "issues" for a CSR: signed by a throwaway CA.
    static byte[] Issue(string csrPem)
    {
        var req = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Test WWDR", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var subject = new CertificateRequest(new X500DistinguishedName("CN=Apple Development: Test (ABCDE12345), OU=TEAM123456, O=Test, C=US"), req.PublicKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = subject.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), [1, 2, 3, 4]);
        return cert.RawData;
    }

    [Test]
    public async Task TokenIsAnEs256JwtForTheApi()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var api = new AppStoreConnect(new HttpClient(), "KEY123", "issuer-uuid", key, () => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        string[] parts = api.Token().Split('.');
        static byte[] Unb64(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        var header = JsonNode.Parse(Unb64(parts[0]))!;
        var payload = JsonNode.Parse(Unb64(parts[1]))!;

        await Assert.That((string)header["alg"]!).IsEqualTo("ES256");
        await Assert.That((string)header["kid"]!).IsEqualTo("KEY123");
        await Assert.That((string)payload["iss"]!).IsEqualTo("issuer-uuid");
        await Assert.That((string)payload["aud"]!).IsEqualTo("appstoreconnect-v1");
        await Assert.That((long)payload["exp"]! - (long)payload["iat"]!).IsEqualTo(1200L);
        await Assert.That(key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Unb64(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)).IsTrue();
    }

    [Test]
    public async Task ProvisionMakesTheCertificateAppIdDeviceAndProfile()
    {
        byte[] profileBytes = [1, 2, 3];
        var fake = new FakeApi((method, path, body) => (method, path) switch
        {
            ("POST", "certificates") => (HttpStatusCode.Created, new JsonObject
            {
                ["data"] = new JsonObject { ["id"] = "CERT1", ["attributes"] = new JsonObject { ["serialNumber"] = "01020304", ["certificateContent"] = Convert.ToBase64String(Issue((string)body!["data"]!["attributes"]!["csrContent"]!)) } },
            }.ToJsonString()),
            ("GET", var p) when p.StartsWith("bundleIds", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, """{"data":[{"id":"OTHER","attributes":{"identifier":"com.example.app.widget"}}]}"""),
            ("POST", "bundleIds") => (HttpStatusCode.Created, """{"data":{"id":"BUNDLE1"}}"""),
            ("GET", var p) when p.StartsWith("devices?filter[udid]", StringComparison.Ordinal) => (HttpStatusCode.OK, """{"data":[]}"""),
            ("POST", "devices") => (HttpStatusCode.Created, """{"data":{"id":"DEV9"}}"""),
            ("GET", var p) when p.StartsWith("devices?filter[platform]", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, """{"data":[{"id":"DEV1"},{"id":"DEV9"}]}"""),
            ("GET", var p) when p.StartsWith("profiles", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, """{"data":[{"id":"OLDPROF","attributes":{"name":"apple-tools com.example.app"}}]}"""),
            ("DELETE", "profiles/OLDPROF") => (HttpStatusCode.NoContent, ""),
            ("POST", "profiles") => (HttpStatusCode.Created, new JsonObject { ["data"] = new JsonObject { ["attributes"] = new JsonObject { ["profileContent"] = Convert.ToBase64String(profileBytes) } } }.ToJsonString()),
            _ => (HttpStatusCode.NotFound, """{"errors":[{"title":"unexpected","detail":"request"}]}"""),
        });
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var api = new AppStoreConnect(new HttpClient(fake), "KEY", "ISS", key);
        string dir = Directory.CreateTempSubdirectory("provision-").FullName;

        var result = await api.Provision(new AppStoreConnect.ProvisionOptions("com.example.app", dir, Udid: "00008140-0011", DeviceName: "Phone"));

        // A .p12 with the new key and certificate, readable the way the build reads it.
        var identity = SigningIdentities.LoadP12(result.P12, result.PasswordFile);
        await Assert.That(identity.CommonName).IsEqualTo("Apple Development: Test (ABCDE12345)");
        await Assert.That(File.ReadAllBytes(result.Profile)).IsEquivalentTo(profileBytes);
        // The app ID is registered (the existing one only contains the identifier), as is the device.
        await Assert.That((string)fake.Requests.Single(r => r is { Method: "POST", Path: "bundleIds" }).Body!["data"]!["attributes"]!["identifier"]!).IsEqualTo("com.example.app");
        await Assert.That((string)fake.Requests.Single(r => r is { Method: "POST", Path: "devices" }).Body!["data"]!["attributes"]!["udid"]!).IsEqualTo("00008140-0011");
        // The old profile of that name is replaced by one for both devices.
        await Assert.That(fake.Requests.Any(r => r is { Method: "DELETE", Path: "profiles/OLDPROF" })).IsTrue();
        var profile = fake.Requests.Single(r => r is { Method: "POST", Path: "profiles" }).Body!["data"]!;
        await Assert.That((string)profile["attributes"]!["profileType"]!).IsEqualTo("IOS_APP_DEVELOPMENT");
        await Assert.That((string)profile["relationships"]!["bundleId"]!["data"]!["id"]!).IsEqualTo("BUNDLE1");
        await Assert.That((string)profile["relationships"]!["certificates"]!["data"]![0]!["id"]!).IsEqualTo("CERT1");
        await Assert.That(profile["relationships"]!["devices"]!["data"]!.AsArray().Select(d => (string)d!["id"]!)).IsEquivalentTo(new[] { "DEV1", "DEV9" });
        await Assert.That(fake.Requests.All(r => r.Auth!.StartsWith("Bearer ey", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task ApiErrorsAreReported()
    {
        var fake = new FakeApi((_, _, _) => (HttpStatusCode.Forbidden, """{"errors":[{"title":"Forbidden","detail":"The API key in use does not allow this request"}]}"""));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var api = new AppStoreConnect(new HttpClient(fake), "KEY", "ISS", key);

        var ex = await Assert.ThrowsAsync<AppleToolException>(() => api.BundleId("com.example.app"));
        await Assert.That(ex!.Message).Contains("does not allow this request");
    }
}
