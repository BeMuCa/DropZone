using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DropZone.LocalSend;

/// <summary>
/// LocalSend peers do not use a CA. Trust is pinned to the SHA-256 of the certificate,
/// which is exactly what the protocol calls the device "fingerprint".
/// </summary>
public static class SelfSignedCertificate
{
    public static X509Certificate2 Create(string commonName = "dropzone") =>
        // Kestrel needs a cert with an exportable private key attached.
        X509CertificateLoader.LoadPkcs12(CreatePfx(commonName), null);

    static byte[] CreatePfx(string commonName)
    {
        using var rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            $"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: false, false, 0, critical: true));

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(10));

        return cert.Export(X509ContentType.Pfx);
    }

    /// <summary>
    /// Reuses the certificate stored at <paramref name="path"/>. Peers recognise this device by its
    /// fingerprint, so a new certificate on every start would make it a stranger every time.
    /// </summary>
    public static X509Certificate2 LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var stored = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(path), null);
                if (stored.HasPrivateKey && stored.NotAfter > DateTime.Now) return stored;
            }
        }
        catch (CryptographicException)
        {
            // Damaged file: replace it with a fresh identity below.
        }

        var pfx = CreatePfx("dropzone");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    public static string FingerprintOf(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
}
