using System;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleSync.Networking;

// TLS supplies key exchange, unique record nonces, integrity and replay protection.
// The session certificate identifies the service type, not a trusted device.
internal static class MeshTls
{
    private const string ServiceName = "mesh.simplesync.invalid";
    private const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    private static readonly TlsCipherSuite[] Suites =
    [
        TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
    ];

    // Schannel does not support a per-connection cipher list. Always check the
    // negotiated suite on both ends before allowing even the first mesh packet.
    private static readonly CipherSuitesPolicy? CipherPolicy =
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? new(Suites) : null;

    internal static X509Certificate2 CreateHostCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={ServiceName}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(ServiceName);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        // Import a temporary native key usable by Schannel / Apple's TLS provider.
        // The key is never put into mesh settings or sent to a peer.
        byte[] pfx = certificate.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal static async Task<SslStream> OpenAsync(TcpClient socket, X509Certificate2? hostCertificate, CancellationToken ct)
    {
        var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            if (hostCertificate != null)
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = hostCertificate, EnabledSslProtocols = Protocols,
                    CipherSuitesPolicy = CipherPolicy, AllowRenegotiation = false
                }, ct).ConfigureAwait(false);
            else
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = ServiceName, EnabledSslProtocols = Protocols, CipherSuitesPolicy = CipherPolicy,
                    AllowRenegotiation = false, RemoteCertificateValidationCallback = AcceptSessionCertificate
                }, ct).ConfigureAwait(false);
            if (!tls.IsEncrypted || !Suites.Contains(tls.NegotiatedCipherSuite))
                throw new AuthenticationException("The TLS provider did not negotiate AES-GCM.");
            return tls;
        }
        catch { tls.Dispose(); throw; }
    }

    private static bool AcceptSessionCertificate(object _, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        // No CA, shared secret or device enrollment is required to join a mesh.
        // Allow a self-signed leaf, but not a missing, expired or wrong-name cert.
        if (certificate == null || chain == null) return false;
        return errors == SslPolicyErrors.None ||
            (errors == SslPolicyErrors.RemoteCertificateChainErrors && chain.ChainElements.Count == 1 &&
             chain.ChainStatus.All(s => (s.Status & ~X509ChainStatusFlags.UntrustedRoot) == 0));
    }
}
