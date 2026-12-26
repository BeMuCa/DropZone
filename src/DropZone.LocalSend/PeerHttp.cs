using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace DropZone.LocalSend;

/// <summary>
/// HTTP towards other LocalSend devices. Both ends identify themselves with a self-signed
/// certificate: LocalSend refuses a connection without a client certificate, and trust comes from
/// the certificate's fingerprint instead of a CA chain.
/// </summary>
static class PeerHttp
{
    /// <param name="expectedFingerprint">Null when the device is only being asked who it is.</param>
    public static HttpClient Create(
        X509Certificate2 identity, string? expectedFingerprint, TimeSpan timeout, Action<string>? onFingerprint = null) =>
        new(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is not X509Certificate2 presented) return false;

                    var actual = SelfSignedCertificate.FingerprintOf(presented);
                    onFingerprint?.Invoke(actual);

                    return string.IsNullOrEmpty(expectedFingerprint) ||
                           actual.Equals(expectedFingerprint, StringComparison.OrdinalIgnoreCase);
                }
            }
        })
        { Timeout = timeout };
}
