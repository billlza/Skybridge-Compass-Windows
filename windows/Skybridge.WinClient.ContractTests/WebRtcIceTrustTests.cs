using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SIPSorcery.Net;

internal static class WebRtcIceTrustTests
{
    internal static async Task RejectUntrustedRelay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = CreateListenerCertificate(request);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // The positive control uses only this test certificate. Neither the
        // platform trust store nor the peer's certificate policy is modified.
        var positive = Task.WhenAll(Serve(listener, certificate, true, token),
            SendControl(port, certificate, token));
        try { await positive; }
        catch when (positive.Exception is { } causes)
        {
            // A failed listener may appear to the client as an unexplained EOF.
            throw new AggregateException("The local TLS control failed.", causes.Flatten().InnerExceptions);
        }

        var rejection = Serve(listener, certificate, false, token);
        using var peer = new RTCPeerConnection(new RTCConfiguration
        {
            iceTransportPolicy = RTCIceTransportPolicy.relay,
            iceServers = [new RTCIceServer
            {
                urls = $"turns:127.0.0.1:{port}?transport=tcp",
                username = "temporary",
                credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                credentialType = RTCIceCredentialType.password
            }]
        });
        await peer.createDataChannel("skybridge").WaitAsync(token);
        await peer.setLocalDescription(peer.createOffer(null)).WaitAsync(token);
        await rejection;
    }

    private static X509Certificate2 CreateListenerCertificate(CertificateRequest request)
    {
        var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(8));
        if (!OperatingSystem.IsWindows()) return issued;

        // Schannel may be unable to acquire a credential backed by an ephemeral
        // RSA handle. Use a temporary user key container for this server only.
        // No certificate store is opened and no PersistKeySet flag is set.
        using (issued)
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var data = issued.Export(X509ContentType.Pkcs12, password);
            try { return X509CertificateLoader.LoadPkcs12(data, password, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
    }

    private static async Task SendControl(int port, X509Certificate2 certificate, CancellationToken token)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        using var tls = new SslStream(client.GetStream());
        using var anchor = X509CertificateLoader.LoadCertificate(certificate.RawData);
        var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
        trust.CustomTrustStore.Add(anchor);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = IPAddress.Loopback.ToString(),
            CertificateChainPolicy = trust
        }, token);
        if (!tls.IsAuthenticated || tls.RemoteCertificate is not { } peer ||
            !peer.GetRawCertData().AsSpan().SequenceEqual(anchor.RawData))
            throw new AuthenticationException("The control received the wrong certificate.");
        await tls.WriteAsync(new byte[] { 0x42 }, token);
    }

    private static async Task Serve(TcpListener listener, X509Certificate2 certificate,
        bool trustedControl, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        using var server = new SslStream(client.GetStream());
        bool requested = false;
        var data = new byte[1];
        int received;
        try
        {
            await server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12,
                ServerCertificateSelectionCallback = (_, _) => { requested = true; return certificate; },
            }, token);
            // Some TLS stacks finish the server side of the handshake before
            // the client has checked its peer. Observe the first application byte.
            received = await server.ReadAsync(data, token);
        }
        catch (Exception failure) when (!trustedControl && requested && !token.IsCancellationRequested &&
            failure is AuthenticationException or IOException)
        {
            // The same TLS endpoint succeeded with the isolated trust anchor.
            // Either the handshake or the first read must end before TURN.
            return;
        }
        if (!requested || token.IsCancellationRequested)
            throw new InvalidDataException("No completed certificate decision on the private listener.");
        if (trustedControl && (received != 1 || data[0] != 0x42))
            throw new InvalidDataException("TLS control did not reach this listener.");
        if (!trustedControl && received != 0)
            throw new InvalidDataException("The WebRTC client sent TURN data to an untrusted relay.");
    }
}
