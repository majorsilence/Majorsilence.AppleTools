using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Majorsilence.AppleTools;

/// <summary>
/// Signing material without a Mac's Keychain Access: a private key and certificate signing
/// request (CSR) to upload to the Apple Developer portal, then the certificate the portal issues
/// for it combined with that key into the .p12 the build signs with.
/// </summary>
public static class SigningRequests
{
    /// <summary>
    /// A new 2048-bit RSA key and a CSR for it, as Keychain Access makes them ("Request a
    /// Certificate From a Certificate Authority"): subject e-mail address, common name and an
    /// optional country, signed with SHA-256. Both returned as PEM.
    /// </summary>
    public static (string KeyPem, string CsrPem) Create(string commonName, string email, string? country, string? keyPassword)
    {
        if (string.IsNullOrWhiteSpace(commonName))
            throw new AppleToolException("apple-tools: signing-request needs a name (--name).");
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            throw new AppleToolException("apple-tools: signing-request needs the e-mail address of your Apple Developer account (--email).");
        if (country is not null && (country.Length != 2 || !country.All(char.IsAsciiLetter)))
            throw new AppleToolException($"apple-tools: --country must be a two-letter country code, not '{country}'.");

        var subject = new X500DistinguishedNameBuilder();
        subject.AddEmailAddress(email);
        subject.AddCommonName(commonName);
        if (country is not null)
            subject.AddCountryOrRegion(country.ToUpperInvariant());

        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        string csr = request.CreateSigningRequestPem();
        string keyPem = keyPassword is { Length: > 0 }
            ? key.ExportEncryptedPkcs8PrivateKeyPem(keyPassword, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000))
            : key.ExportPkcs8PrivateKeyPem();
        return (keyPem + "\n", csr + "\n");
    }

    /// <summary>
    /// The .p12 for a certificate the Apple Developer portal issued (<c>.cer</c>, DER or PEM) and
    /// the private key its CSR was made with. <paramref name="chain"/> certificates (Apple's WWDR
    /// intermediate) are included without keys. Throws when the key isn't the certificate's.
    /// </summary>
    public static byte[] CreateP12(string keyPem, string? keyPassword, byte[] certificate, IEnumerable<byte[]> chain, string p12Password)
    {
        using var key = RSA.Create();
        try
        {
            if (keyPem.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal))
            {
                if (keyPassword is not { Length: > 0 })
                    throw new AppleToolException("apple-tools: the private key is encrypted; pass its password with --key-password-file.");
                key.ImportFromEncryptedPem(keyPem, keyPassword);
            }
            else
            {
                key.ImportFromPem(keyPem);
            }
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            throw new AppleToolException($"apple-tools: could not read the private key: {e.Message}");
        }

        using var cert = LoadCertificate(certificate, "certificate");
        using var certKey = cert.GetRSAPublicKey()
            ?? throw new AppleToolException("apple-tools: the certificate does not have an RSA key; Apple signing certificates do.");
        if (!certKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()))
            throw new AppleToolException($"apple-tools: the certificate '{cert.GetNameInfo(X509NameType.SimpleName, false)}' was not issued for this private key. Use the key the certificate signing request was made with.");

        using var withKey = cert.CopyWithPrivateKey(key);
        var collection = new X509Certificate2Collection(withKey);
        foreach (var c in chain)
            collection.Add(LoadCertificate(c, "chain certificate"));
        return collection.Export(X509ContentType.Pkcs12, p12Password)
            ?? throw new AppleToolException("apple-tools: could not write the .p12.");
    }

    static X509Certificate2 LoadCertificate(byte[] data, string what)
    {
        try
        {
            // The portal's .cer is DER; accept PEM too.
            return Encoding.ASCII.GetString(data).Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
                ? X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(data))
                : new X509Certificate2(data);
        }
        catch (CryptographicException e)
        {
            throw new AppleToolException($"apple-tools: could not read the {what}: {e.Message}");
        }
    }

    /// <summary>
    /// Writes a file only its owner can read (on Unix: mode 0600 from creation), for private keys
    /// and passwords. Refuses to overwrite an existing file.
    /// </summary>
    public static void WritePrivateFile(string path, byte[] contents)
    {
        if (File.Exists(path))
            throw new AppleToolException($"apple-tools: '{path}' already exists; not overwriting it.");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(contents);
    }

    /// <summary>A password file's contents: its first line, as the build reads it.</summary>
    public static string ReadPassword(string path) => File.ReadAllText(path).TrimEnd('\r', '\n');
}
