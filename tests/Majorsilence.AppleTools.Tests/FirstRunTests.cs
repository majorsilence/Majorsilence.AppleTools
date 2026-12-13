using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// The commands people run to set a machine up: doctor, install-workload, signing-request,
// signing-import and profile-dump.
public class FirstRunTests
{
    static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "apple-tools-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // What the Apple Developer portal does with an uploaded CSR: issue a certificate for its key,
    // with Apple's own subject (team ID in OU), signed by an intermediate.
    static (byte[] Certificate, X509Certificate2 Issuer) Issue(string csrPem, DateTimeOffset notAfter)
    {
        var csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default);
        using var caKey = RSA.Create(2048);
        var ca = new CertificateRequest("CN=Test WWDR, O=Test", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var issuer = ca.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var leaf = new CertificateRequest(
            new X500DistinguishedName("CN=Apple Development: Test Person (ABCDE12345), OU=TEAM123456, O=Test Person, C=CA"),
            csr.PublicKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], true));
        using var cert = leaf.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), notAfter, [1, 2, 3]);
        return (cert.RawData, issuer);
    }

    [Test]
    public async Task SigningRequestIsAValidCsrForANewKey()
    {
        var (key, csr) = SigningRequests.Create("Test Person", "test@example.com", "ca", keyPassword: null);
        await Assert.That(key).StartsWith("-----BEGIN PRIVATE KEY-----");
        var request = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default);
        string subject = request.SubjectName.Name;
        await Assert.That(subject).Contains("CN=Test Person");
        await Assert.That(subject).Contains("C=CA");
        await Assert.That(subject).Contains("test@example.com");

        using var rsa = RSA.Create();
        rsa.ImportFromPem(key);
        await Assert.That(rsa.KeySize).IsEqualTo(2048);
        await Assert.That(request.PublicKey.ExportSubjectPublicKeyInfo().SequenceEqual(rsa.ExportSubjectPublicKeyInfo())).IsTrue();
    }

    [Test]
    public async Task SigningRequestEncryptsTheKeyWithAPassword()
    {
        var (key, _) = SigningRequests.Create("Test Person", "test@example.com", null, "secret");
        await Assert.That(key).StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----");
        using var rsa = RSA.Create();
        rsa.ImportFromEncryptedPem(key, "secret");
        await Assert.That(rsa.KeySize).IsEqualTo(2048);
    }

    [Test]
    [Arguments("", "test@example.com", null)]
    [Arguments("Test", "not-an-address", null)]
    [Arguments("Test", "test@example.com", "Canada")]
    public async Task SigningRequestRejectsBadDetails(string name, string email, string? country)
    {
        await Assert.That(() => SigningRequests.Create(name, email, country, null)).Throws<AppleToolException>();
    }

    [Test]
    public async Task ImportedP12IsWhatTheBuildSignsWith()
    {
        var (key, csr) = SigningRequests.Create("Test Person", "test@example.com", "CA", "key-pass");
        var (cert, issuer) = Issue(csr, DateTimeOffset.UtcNow.AddYears(1));
        byte[] p12 = SigningRequests.CreateP12(key, "key-pass", cert, [issuer.RawData], "p12-pass");

        string dir = TempDir();
        string p12Path = Path.Combine(dir, "dev.p12"), passwordPath = Path.Combine(dir, "dev.p12.password");
        File.WriteAllBytes(p12Path, p12);
        File.WriteAllText(passwordPath, "p12-pass\n");
        var identity = SigningIdentities.LoadP12(p12Path, passwordPath);
        await Assert.That(identity.TeamId).IsEqualTo("TEAM123456");
        await Assert.That(identity.CommonName).IsEqualTo("Apple Development: Test Person (ABCDE12345)");
        await Assert.That(identity.Certificate.HasPrivateKey).IsTrue();
        await Assert.That(identity.Chain.Count).IsEqualTo(1);
        await Assert.That(identity.Chain[0].Thumbprint).IsEqualTo(issuer.Thumbprint);
    }

    [Test]
    public async Task ImportRejectsAKeyTheCertificateWasNotIssuedFor()
    {
        var (_, csr) = SigningRequests.Create("Test Person", "test@example.com", null, null);
        var (other, _) = SigningRequests.Create("Someone Else", "else@example.com", null, null);
        var (cert, _) = Issue(csr, DateTimeOffset.UtcNow.AddYears(1));
        await Assert.That(() => SigningRequests.CreateP12(other, null, cert, [], "")).Throws<AppleToolException>();
    }

    [Test]
    public async Task ImportNeedsThePasswordOfAnEncryptedKey()
    {
        var (key, csr) = SigningRequests.Create("Test Person", "test@example.com", null, "key-pass");
        var (cert, _) = Issue(csr, DateTimeOffset.UtcNow.AddYears(1));
        await Assert.That(() => SigningRequests.CreateP12(key, null, cert, [], "")).Throws<AppleToolException>();
        await Assert.That(() => SigningRequests.CreateP12(key, "wrong", cert, [], "")).Throws<AppleToolException>();
    }

    [Test]
    public async Task ImportAcceptsAPemCertificate()
    {
        var (key, csr) = SigningRequests.Create("Test Person", "test@example.com", null, null);
        var (cert, _) = Issue(csr, DateTimeOffset.UtcNow.AddYears(1));
        string pem = PemEncoding.WriteString("CERTIFICATE", cert);
        byte[] p12 = SigningRequests.CreateP12(key, null, Encoding.ASCII.GetBytes(pem), [], "");
        using var loaded = new X509Certificate2(p12, "");
        await Assert.That(loaded.HasPrivateKey).IsTrue();
    }

    [Test]
    [ExcludeOn(TUnit.Core.Enums.OS.Windows)]
    public async Task PrivateFilesAreOwnerOnlyAndNeverOverwritten()
    {
        string path = Path.Combine(TempDir(), "key.pem");
        SigningRequests.WritePrivateFile(path, "secret"u8.ToArray());
        await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await Assert.That(() => SigningRequests.WritePrivateFile(path, "other"u8.ToArray())).Throws<AppleToolException>();
        await Assert.That(File.ReadAllText(path)).IsEqualTo("secret");
    }

    // A development profile listing one certificate, signed like the portal's (CMS, attached content).
    static Provisioning Profile(X509Certificate2 listed, string applicationIdentifier, DateTime expires, string devices = "<string>00008110-000000000000001E</string>")
    {
        string plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
            <key>ApplicationIdentifierPrefix</key><array><string>TEAM123456</string></array>
            <key>CreationDate</key><date>2026-01-01T00:00:00Z</date>
            <key>DeveloperCertificates</key><array><data>{Convert.ToBase64String(listed.RawData)}</data></array>
            <key>Entitlements</key><dict>
              <key>application-identifier</key><string>{applicationIdentifier}</string>
              <key>get-task-allow</key><true/>
            </dict>
            <key>ExpirationDate</key><date>{expires:yyyy-MM-ddTHH:mm:ssZ}</date>
            <key>Name</key><string>Test Development</string>
            <key>Platform</key><array><string>iOS</string></array>
            <key>ProvisionedDevices</key><array>{devices}</array>
            <key>TeamIdentifier</key><array><string>TEAM123456</string></array>
            <key>TeamName</key><string>Test Team</string>
            <key>UUID</key><string>11111111-2222-3333-4444-555555555555</string>
            </dict></plist>
            """;
        using var key = RSA.Create(2048);
        using var signer = new CertificateRequest("CN=Profile Signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(plist)), detached: false);
        cms.ComputeSignature(new CmsSigner(signer));
        return Provisioning.Load(cms.Encode());
    }

    static SigningIdentity Identity(DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var cert = new CertificateRequest("CN=Apple Development: Test Person (ABCDE12345), OU=TEAM123456, O=Test, C=CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), notAfter);
        return new SigningIdentity(cert, [], "TEAM123456", "Apple Development: Test Person (ABCDE12345)");
    }

    [Test]
    public async Task ProfileDetailsAreRead()
    {
        var identity = Identity(DateTimeOffset.UtcNow.AddYears(1));
        var profile = Profile(identity.Certificate, "TEAM123456.com.example.*", new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            "<string>00008110-000000000000001E</string><string>00008120-000000000000002F</string>");
        await Assert.That(profile.TeamName).IsEqualTo("Test Team");
        await Assert.That(profile.Devices.Count).IsEqualTo(2);
        await Assert.That(profile.CreationDate).IsEqualTo(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await Assert.That(profile.Entitlements["get-task-allow"]).IsEqualTo(true);
    }

    [Test]
    public async Task SigningCheckExplainsWhatIsWrong()
    {
        var now = DateTime.UtcNow;
        var identity = Identity(DateTimeOffset.UtcNow.AddYears(1));
        var profile = Profile(identity.Certificate, "TEAM123456.com.example.*", now.AddYears(1));
        await Assert.That(profile.CheckSigning(identity, "dev.p12", "com.example.app", now)).IsEqualTo("TEAM123456.com.example.app");
        await Assert.That(profile.CheckSigning(identity, "dev.p12", null, now)).IsNull();

        await Assert.That(() => profile.CheckSigning(identity, "dev.p12", "org.other.app", now)).Throws<AppleToolException>();
        await Assert.That(() => profile.CheckSigning(Identity(DateTimeOffset.UtcNow.AddYears(1)), "other.p12", null, now)).Throws<AppleToolException>();
        await Assert.That(() => Profile(identity.Certificate, "TEAM123456.*", now.AddDays(-1)).CheckSigning(identity, "dev.p12", null, now)).Throws<AppleToolException>();
    }

    [Test]
    public async Task DoctorReportsSigningProblems()
    {
        string dir = TempDir();
        var (key, csr) = SigningRequests.Create("Test Person", "test@example.com", null, null);
        var (cert, _) = Issue(csr, DateTimeOffset.UtcNow.AddDays(10)); // expires soon
        string p12 = Path.Combine(dir, "dev.p12");
        File.WriteAllBytes(p12, SigningRequests.CreateP12(key, null, cert, [], ""));
        var identity = SigningIdentities.LoadP12(p12, null);

        string good = Path.Combine(dir, "good.mobileprovision"), other = Path.Combine(dir, "other.mobileprovision");
        File.WriteAllBytes(good, Encode(identity.Certificate, "TEAM123456.com.example.*"));
        File.WriteAllBytes(other, Encode(Identity(DateTimeOffset.UtcNow.AddYears(1)).Certificate, "TEAM123456.*"));

        var ok = Doctor.CheckSigning(new Doctor.Options { P12 = p12, Profile = good, BundleId = "com.example.app" }, DateTime.UtcNow).ToList();
        await Assert.That(ok.Single(f => f.Area == "certificate").Status).IsEqualTo(Doctor.Status.Warn);
        await Assert.That(ok.Single(f => f.Area == "signing").Status).IsEqualTo(Doctor.Status.Ok);

        var wrongApp = Doctor.CheckSigning(new Doctor.Options { P12 = p12, Profile = good, BundleId = "org.other.app" }, DateTime.UtcNow).ToList();
        await Assert.That(wrongApp.Single(f => f.Area == "signing").Status).IsEqualTo(Doctor.Status.Fail);

        var notListed = Doctor.CheckSigning(new Doctor.Options { P12 = p12, Profile = other }, DateTime.UtcNow).ToList();
        await Assert.That(notListed.Single(f => f.Area == "signing").Status).IsEqualTo(Doctor.Status.Fail);

        var missing = Doctor.CheckSigning(new Doctor.Options { P12 = Path.Combine(dir, "missing.p12") }, DateTime.UtcNow).ToList();
        await Assert.That(missing.Single().Status).IsEqualTo(Doctor.Status.Fail);

        var none = Doctor.CheckSigning(new Doctor.Options(), DateTime.UtcNow).ToList();
        await Assert.That(none.Single().Status).IsEqualTo(Doctor.Status.Info);
    }

    static byte[] Encode(X509Certificate2 listed, string applicationIdentifier)
    {
        string plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
            <key>ApplicationIdentifierPrefix</key><array><string>TEAM123456</string></array>
            <key>DeveloperCertificates</key><array><data>{Convert.ToBase64String(listed.RawData)}</data></array>
            <key>Entitlements</key><dict><key>application-identifier</key><string>{applicationIdentifier}</string><key>get-task-allow</key><true/></dict>
            <key>ExpirationDate</key><date>2099-01-01T00:00:00Z</date>
            <key>Name</key><string>Test Development</string>
            <key>Platform</key><array><string>iOS</string></array>
            <key>ProvisionedDevices</key><array><string>00008110-000000000000001E</string></array>
            <key>UUID</key><string>11111111-2222-3333-4444-555555555555</string>
            </dict></plist>
            """;
        using var key = RSA.Create(2048);
        using var signer = new CertificateRequest("CN=Profile Signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(plist)), detached: false);
        cms.ComputeSignature(new CmsSigner(signer));
        return cms.Encode();
    }

    [Test]
    public async Task DoctorFindsTheNewestIosPackOfTheNewestDotNet()
    {
        string root = TempDir();
        foreach (var (pack, version) in new[] { ("Microsoft.iOS.Sdk.net9.0_26.5", "26.5.9004"), ("Microsoft.iOS.Sdk.net10.0_26.0", "26.0.11017"), ("Microsoft.iOS.Sdk.net10.0_27.0", "27.0.10722") })
            Directory.CreateDirectory(Path.Combine(root, "packs", pack, version, "tools"));
        var finding = Doctor.CheckIosPacks(root, onMac: false).Single();
        await Assert.That(finding.Status).IsEqualTo(Doctor.Status.Ok);
        await Assert.That(finding.Message).Contains("27.0.10722");
        await Assert.That(finding.Message).Contains("also installed: 26.0.11017");
        await Assert.That(finding.Message).DoesNotContain("26.5.9004");
    }

    // The .NET 11 iOS workload also installs a .NET 10 SDK pack (for net10.0-ios projects): the
    // .NET 11 one is reported, and the .NET 10 ones aren't listed as its other versions.
    [Test]
    public async Task DoctorPrefersTheDotNet11IosPack()
    {
        string root = TempDir();
        foreach (var (pack, version) in new[] { ("Microsoft.iOS.Sdk.net10.0_26.0", "26.0.11017"), ("Microsoft.iOS.Sdk.net10.0_27.0", "27.0.10722"), ("Microsoft.iOS.Sdk.net11.0_27.2", "27.2.11078") })
            Directory.CreateDirectory(Path.Combine(root, "packs", pack, version, "tools"));
        var finding = Doctor.CheckIosPacks(root, onMac: false).Single();
        await Assert.That(finding.Status).IsEqualTo(Doctor.Status.Ok);
        await Assert.That(finding.Message).Contains("27.2.11078 (Microsoft.iOS.Sdk.net11.0_27.2)");
        await Assert.That(finding.Message).DoesNotContain("also installed");
    }

    [Test]
    public async Task DoctorWarnsAboutOldIosPacksOffAMac()
    {
        string root = TempDir();
        Directory.CreateDirectory(Path.Combine(root, "packs", "Microsoft.iOS.Sdk.net10.0_26.0", "26.0.11017", "tools"));
        await Assert.That(Doctor.CheckIosPacks(root, onMac: false).Single().Status).IsEqualTo(Doctor.Status.Warn);
        await Assert.That(Doctor.CheckIosPacks(root, onMac: true).Single().Status).IsEqualTo(Doctor.Status.Ok);
        await Assert.That(Doctor.CheckIosPacks(TempDir(), onMac: false).Single().Status).IsEqualTo(Doctor.Status.Fail);
    }

    [Test]
    public async Task DoctorReportsTheMacCatalystWorkload()
    {
        string root = TempDir();
        await Assert.That(Doctor.CheckCatalystPacks(root).Status).IsEqualTo(Doctor.Status.Info);
        // An iOS pack doesn't count as Catalyst, nor the Catalyst runtime pack as its SDK.
        Directory.CreateDirectory(Path.Combine(root, "packs", "Microsoft.iOS.Sdk.net10.0_27.0", "27.0.10722", "tools"));
        Directory.CreateDirectory(Path.Combine(root, "packs", "Microsoft.MacCatalyst.Runtime.maccatalyst-arm64.net10.0_27.0", "27.0.10722", "tools"));
        await Assert.That(Doctor.CheckCatalystPacks(root).Status).IsEqualTo(Doctor.Status.Info);

        Directory.CreateDirectory(Path.Combine(root, "packs", "Microsoft.MacCatalyst.Sdk.net10.0_27.0", "27.0.10722", "targets"));
        File.WriteAllText(Path.Combine(root, "packs", "Microsoft.MacCatalyst.Sdk.net10.0_27.0", "27.0.10722", "targets", "Microsoft.MacCatalyst.Sdk.targets"), "<Project />");
        var finding = Doctor.CheckCatalystPacks(root);
        await Assert.That(finding.Status).IsEqualTo(Doctor.Status.Ok);
        await Assert.That(finding.Message).Contains("27.0.10722");
    }

    [Test]
    public async Task DoctorNeedsOnlyOneOfTheIosAndCatalystWorkloads()
    {
        string root = TempDir();
        await Assert.That(Doctor.CheckPacks(root, onMac: false).Select(f => f.Status)).IsEquivalentTo(new[] { Doctor.Status.Fail, Doctor.Status.Info });

        Directory.CreateDirectory(Path.Combine(root, "packs", "Microsoft.MacCatalyst.Sdk.net10.0_27.0", "27.0.10722", "tools"));
        await Assert.That(Doctor.CheckPacks(root, onMac: false).Select(f => f.Status)).IsEquivalentTo(new[] { Doctor.Status.Info, Doctor.Status.Ok });
    }

    [Test]
    [Arguments("10.0.404", "10.0.100")]
    [Arguments("11.0.100-preview.6.12345", "11.0.100")]
    public async Task FeatureBand(string sdk, string band)
    {
        await Assert.That(WorkloadInstaller.FeatureBand(sdk)).IsEqualTo(band);
    }

    // The shape of the .NET 11 band's iOS manifest (microsoft.net.sdk.ios 27.2.11078 for
    // 11.0.100): the net11.0 packs, plus a net10.0 SDK pack for net10.0-ios projects.
    [Test]
    public async Task PacksOfTheDotNet11IosWorkload()
    {
        string manifests = TempDir();
        string dir = Path.Combine(manifests, "microsoft.net.sdk.ios", "27.2.11078");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "WorkloadManifest.json"), """
            {
              "version": "27.2.11078",
              "workloads": {
                "ios": {
                  "packs": [
                    "Microsoft.iOS.Sdk.net11.0_27.2",
                    "Microsoft.iOS.Sdk.net10.0_26.0",
                    "Microsoft.iOS.Windows.Sdk.Aliased.net11.0_27.2",
                    "Microsoft.iOS.Ref.net11.0_27.2",
                    "Microsoft.iOS.Runtime.ios-arm64.net11.0_27.2",
                  ],
                },
              },
              "packs": {
                "Microsoft.iOS.Sdk.net11.0_27.2": { "kind": "sdk", "version": "27.2.11078" },
                "Microsoft.iOS.Sdk.net10.0_26.0": { "kind": "sdk", "version": "26.0.11017" },
                "Microsoft.iOS.Windows.Sdk.Aliased.net11.0_27.2": { "kind": "sdk", "version": "27.2.11078",
                  "alias-to": { "win-x64": "Microsoft.iOS.Windows.Sdk.net11.0_27.2" } },
                "Microsoft.iOS.Ref.net11.0_27.2": { "kind": "framework", "version": "27.2.11078" },
                "Microsoft.iOS.Runtime.ios-arm64.net11.0_27.2": { "kind": "framework", "version": "27.2.11078" },
              },
            }
            """);
        var linux = WorkloadInstaller.ResolvePacks(manifests, "27.2.11078", "linux-x64");
        await Assert.That(linux).Contains(("Microsoft.iOS.Sdk.net11.0_27.2", "27.2.11078"));
        await Assert.That(linux).Contains(("Microsoft.iOS.Runtime.ios-arm64.net11.0_27.2", "27.2.11078"));
        await Assert.That(linux).Contains(("Microsoft.iOS.Sdk.net10.0_26.0", "26.0.11017"));
        await Assert.That(WorkloadInstaller.ResolvePacks(manifests, "27.2.11078", "win-x64")).Contains(("Microsoft.iOS.Windows.Sdk.net11.0_27.2", "27.2.11078"));
    }

    [Test]
    public async Task VersionsCompareNumerically()
    {
        string[] versions = ["26.10.1", "26.9.5", "27.0.10722", "26.5.10318"];
        await Assert.That(versions.OrderBy(v => v, WorkloadInstaller.VersionOrder.Instance).ToArray())
            .IsEquivalentTo(new[] { "26.5.10318", "26.9.5", "26.10.1", "27.0.10722" });
    }

    // Two manifests shaped like the real ones: iOS extends a Mono workload whose AOT packs exist
    // only for macOS and Windows hosts, and aliases its runtime packs per host.
    [Test]
    public async Task PacksOfTheIosWorkloadForTheHost()
    {
        string manifests = TempDir();
        void Manifest(string name, string version, string json)
        {
            string dir = Path.Combine(manifests, name, version);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "WorkloadManifest.json"), json);
        }
        Manifest("microsoft.net.sdk.ios", "26.5.10318", """{ "workloads": { "ios": { "packs": ["Microsoft.iOS.Sdk.net10.0_26.5", "Microsoft.iOS.Templates"], "extends": ["microsoft-net-runtime-ios"] } }, "packs": { "Microsoft.iOS.Sdk.net10.0_26.5": { "kind": "sdk", "version": "26.5.10318" }, "Microsoft.iOS.Templates": { "kind": "template", "version": "26.5.10318" } } }""");
        Manifest("microsoft.net.sdk.ios", "27.0.10722", """{ "workloads": { "ios": { "packs": ["Microsoft.iOS.Sdk.net10.0_27.0"] } }, "packs": { "Microsoft.iOS.Sdk.net10.0_27.0": { "kind": "sdk", "version": "27.0.10722" } } }""");
        Manifest("microsoft.net.workload.mono.toolchain.current", "10.0.1", """{ "workloads": { "microsoft-net-runtime-ios": { "packs": ["Microsoft.NET.Runtime.MonoTargets.Sdk"], "extends": ["microsoft-net-runtime-ios-aot"] } }, "packs": { "Microsoft.NET.Runtime.MonoTargets.Sdk": { "kind": "sdk", "version": "10.0.1" } } }""");
        Manifest("microsoft.net.workload.mono.toolchain.current", "10.0.2", """
            // newest installed version wins; comments and trailing commas are allowed
            { "workloads": {
                "microsoft-net-runtime-ios": { "packs": ["Microsoft.NET.Runtime.MonoTargets.Sdk"], "extends": ["microsoft-net-runtime-ios-aot"], },
                "microsoft-net-runtime-ios-aot": { "platforms": ["osx-arm64", "win-x64"], "packs": ["Microsoft.NETCore.App.Runtime.AOT.Cross.ios-arm64"] },
              },
              "packs": {
                "Microsoft.NET.Runtime.MonoTargets.Sdk": { "kind": "sdk", "version": "10.0.2" },
                "Microsoft.NETCore.App.Runtime.AOT.Cross.ios-arm64": { "kind": "Sdk", "version": "10.0.2",
                  "alias-to": { "osx-arm64": "Microsoft.NETCore.App.Runtime.AOT.osx-arm64.Cross.ios-arm64", "win-x64": "Microsoft.NETCore.App.Runtime.AOT.win-x64.Cross.ios-arm64" } },
              },
            }
            """);

        var linux = WorkloadInstaller.ResolvePacks(manifests, "26.5.10318", "linux-x64");
        await Assert.That(linux).IsEquivalentTo(new List<(string, string)>
        {
            ("Microsoft.iOS.Sdk.net10.0_26.5", "26.5.10318"),
            ("Microsoft.NET.Runtime.MonoTargets.Sdk", "10.0.2"),
        });

        var mac = WorkloadInstaller.ResolvePacks(manifests, "26.5.10318", "osx-arm64");
        await Assert.That(mac).Contains(("Microsoft.NETCore.App.Runtime.AOT.osx-arm64.Cross.ios-arm64", "10.0.2"));

        await Assert.That(() => WorkloadInstaller.ResolvePacks(manifests, "99.0.1", "linux-x64")).Throws<AppleToolException>();

        // Mac Catalyst: its own manifest, pinned to the same version, alongside or instead of iOS.
        Manifest("microsoft.net.sdk.maccatalyst", "26.5.10318", """{ "workloads": { "maccatalyst": { "packs": ["Microsoft.MacCatalyst.Sdk.net10.0_26.5"], "extends": ["microsoft-net-runtime-ios"] } }, "packs": { "Microsoft.MacCatalyst.Sdk.net10.0_26.5": { "kind": "sdk", "version": "26.5.10318" } } }""");
        Manifest("microsoft.net.sdk.maccatalyst", "27.0.10722", """{ "workloads": { "maccatalyst": { "packs": ["Microsoft.MacCatalyst.Sdk.net10.0_27.0"] } }, "packs": { "Microsoft.MacCatalyst.Sdk.net10.0_27.0": { "kind": "sdk", "version": "27.0.10722" } } }""");
        var both = WorkloadInstaller.ResolvePacks(manifests, "26.5.10318", "linux-x64", ["ios", "maccatalyst"]);
        await Assert.That(both).IsEquivalentTo(new List<(string, string)>
        {
            ("Microsoft.iOS.Sdk.net10.0_26.5", "26.5.10318"),
            ("Microsoft.MacCatalyst.Sdk.net10.0_26.5", "26.5.10318"),
            ("Microsoft.NET.Runtime.MonoTargets.Sdk", "10.0.2"),
        });
        await Assert.That(WorkloadInstaller.ResolvePacks(manifests, "26.5.10318", "linux-x64", ["maccatalyst"]))
            .DoesNotContain(("Microsoft.iOS.Sdk.net10.0_26.5", "26.5.10318"));

        // .NET MAUI: its own manifest version; maui-ios extends ios, library packs come from NuGet at restore.
        const string maui = """{ "workloads": { "maui-ios": { "extends": ["maui-core", "ios"] }, "maui-maccatalyst": { "extends": ["maui-core", "maccatalyst"] }, "maui-core": { "abstract": true, "packs": ["Microsoft.Maui.Sdk.net10", "Microsoft.Maui.Core"] } }, "packs": { "Microsoft.Maui.Sdk.net10": { "kind": "sdk", "version": "VERSION" }, "Microsoft.Maui.Core": { "kind": "library", "version": "VERSION" } } }""";
        Manifest("microsoft.net.sdk.maui", "10.0.110", maui.Replace("VERSION", "10.0.110"));
        Manifest("microsoft.net.sdk.maui", "10.0.120", maui.Replace("VERSION", "10.0.120"));
        await Assert.That(WorkloadInstaller.ResolvePacks(manifests, "26.5.10318", "linux-x64", ["maui"], "10.0.110")).IsEquivalentTo(new List<(string, string)>
        {
            ("Microsoft.Maui.Sdk.net10", "10.0.110"),
            ("Microsoft.iOS.Sdk.net10.0_26.5", "26.5.10318"),
            ("Microsoft.NET.Runtime.MonoTargets.Sdk", "10.0.2"),
        });
        await Assert.That(WorkloadInstaller.ResolvePacks(manifests, "26.5.10318", "linux-x64", ["maccatalyst", "maui"], "10.0.110"))
            .DoesNotContain(("Microsoft.iOS.Sdk.net10.0_26.5", "26.5.10318"));
    }
}
