using NUnit.Framework;
using QuickFix;
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using QuickFix.Logger;

namespace UnitTests;

[TestFixture]
public class ThreadedSocketReactorTests
{
    static TcpListener? _tcpListener;

    private int OccupyAPort()
    {
        Random random = new();
        for (int i = 0; i < 10; i++)
        {
            try
            {
                int randomPort = random.Next(5000, 6000);
                _tcpListener = new TcpListener(IPAddress.Loopback, randomPort);
                _tcpListener.Start();

                return randomPort;
            }
            catch { }
        }

        throw new Exception("Could not occupy a port in 10 attempts");
    }

    static StringWriter GetStdOut()
    {
        var stringWriter = new StringWriter();
        Console.SetOut(stringWriter);
        return stringWriter;
    }

    [Test]
    public void TestStartOnBusyPort()
    {
        var port = OccupyAPort();

        var settings = new SocketSettings();
        var testingObject = new ThreadedSocketReactor(
            new IPEndPoint(IPAddress.Loopback, port),
            settings,
            acceptorSocketDescriptor: null,
            new LogFactoryAdapter(new ScreenLogFactory(true, true, true)));

        var stdOut = GetStdOut();
        var ex = Assert.Throws<SocketException>(delegate { testingObject.Start(); })!;

        Assert.That(stdOut.ToString(), Does.StartWith("<event> Error starting listener"));
        Assert.That(ex.SocketErrorCode, Is.EqualTo(SocketError.AddressAlreadyInUse));
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private const string ServerPfxPassword = "test-password";
    private string? _serverPfxPath;

    private ThreadedSocketReactor StartSslReactor(int port, int? socketReceiveTimeout = null)
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false)); // Server Authentication
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _serverPfxPath = Path.Combine(Path.GetTempPath(), $"qfn-reactor-test-{Guid.NewGuid():N}.pfx");
        File.WriteAllBytes(_serverPfxPath, cert.Export(X509ContentType.Pfx, ServerPfxPassword));

        SettingsDictionary dict = new();
        dict.SetBool(SessionSettings.SSL_ENABLE, true);
        dict.SetString(SessionSettings.SSL_CERTIFICATE, _serverPfxPath);
        dict.SetString(SessionSettings.SSL_CERTIFICATE_PASSWORD, ServerPfxPassword);
        dict.SetBool(SessionSettings.SSL_REQUIRE_CLIENT_CERTIFICATE, false);
        dict.SetBool(SessionSettings.SSL_VALIDATE_CERTIFICATES, false);
        dict.SetBool(SessionSettings.SSL_CHECK_CERTIFICATE_REVOCATION, false);
        if (socketReceiveTimeout.HasValue)
            dict.SetLong(SessionSettings.SOCKET_RECEIVE_TIMEOUT, socketReceiveTimeout.Value);

        var settings = new SocketSettings();
        settings.Configure(dict);

        var reactor = new ThreadedSocketReactor(
            new IPEndPoint(IPAddress.Loopback, port),
            settings,
            acceptorSocketDescriptor: null,
            new LogFactoryAdapter(new NullLogFactory()));
        reactor.Start();
        return reactor;
    }

    /// <summary>
    /// Regression test for #763 (and #511): a client that connects but never sends a ClientHello
    /// (port scanner, half-open connection, ...) must not stop the acceptor from accepting other connections.
    /// </summary>
    [Test]
    public void SilentSslClientDoesNotBlockOtherConnections()
    {
        int port = GetFreePort();
        ThreadedSocketReactor reactor = StartSslReactor(port);
        try
        {
            using var silentClient = new TcpClient();
            silentClient.Connect(IPAddress.Loopback, port);
            Thread.Sleep(500); // let the reactor accept the silent connection first

            using var goodClient = new TcpClient();
            goodClient.Connect(IPAddress.Loopback, port);
            using var sslStream = new SslStream(goodClient.GetStream(), false, (_, _, _, _) => true);
            Task handshake = sslStream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = "localhost" });

            Assert.That(handshake.Wait(TimeSpan.FromSeconds(10)), Is.True,
                "SSL handshake of a second client was blocked by a silent client");
        }
        finally
        {
            reactor.Shutdown();
        }
    }

    [Test]
    public void SilentSslClientIsDisconnectedAfterHandshakeTimeout()
    {
        int port = GetFreePort();
        ThreadedSocketReactor reactor = StartSslReactor(port, socketReceiveTimeout: 500);
        try
        {
            using var silentClient = new TcpClient();
            silentClient.Connect(IPAddress.Loopback, port);
            silentClient.ReceiveTimeout = 10_000;

            // The server should give up on the handshake and close the connection
            int bytesRead;
            try
            {
                bytesRead = silentClient.GetStream().Read(new byte[16], 0, 16);
            }
            catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
            {
                bytesRead = 0;
            }
            Assert.That(bytesRead, Is.EqualTo(0), "server did not close the connection");
        }
        finally
        {
            reactor.Shutdown();
        }
    }

    [Test]
    public void ShutdownIsNotDelayedByPendingSslHandshake()
    {
        int port = GetFreePort();
        ThreadedSocketReactor reactor = StartSslReactor(port);

        using var silentClient = new TcpClient();
        silentClient.Connect(IPAddress.Loopback, port);
        Thread.Sleep(500); // let the reactor accept the silent connection

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        reactor.Shutdown();
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
    }

    [TearDown]
    public void TearDown() {
        _tcpListener?.Stop();
        if (_serverPfxPath is not null && File.Exists(_serverPfxPath))
            File.Delete(_serverPfxPath);
        _serverPfxPath = null;
    }
}
