using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using QuickFix;
using QuickFix.Logger;
using QuickFix.Transport;

namespace UnitTests;

[TestFixture]
public class StreamFactoryTests
{
    private static SocketSettings CreateSettings(int? connectTimeoutSeconds)
    {
        SettingsDictionary dict = new();
        dict.SetBool(SessionSettings.SOCKET_IGNORE_PROXY, true);
        if (connectTimeoutSeconds.HasValue)
            dict.SetLong(SessionSettings.SOCKET_CONNECT_TIMEOUT, connectTimeoutSeconds.Value);

        SocketSettings settings = new();
        settings.Configure(dict);
        return settings;
    }

    private static readonly IQuickFixLoggerFactory NullLoggerFactory = new LogFactoryAdapter(new NullLogFactory());

    [Test]
    public void ConnectSucceedsWithConnectTimeoutSet()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using Stream stream = StreamFactory.CreateClientStream(endpoint, CreateSettings(5), NullLoggerFactory);
            Assert.That(stream.CanWrite, Is.True);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// 192.0.2.1 is in TEST-NET-1 (RFC 5737), which should never be routed, so a connect to it
    /// normally hangs until it times out.  Some networks reject it right away instead;
    /// either way the connect must not take much longer than SocketConnectTimeout.
    /// Without the timeout, the OS default applies (typically 20s to over 2 minutes).
    /// </summary>
    [Test]
    public void ConnectGivesUpAfterConnectTimeout()
    {
        var unroutable = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5001);
        var stopwatch = Stopwatch.StartNew();

        Assert.Throws<SocketException>(() =>
            StreamFactory.CreateClientStream(unroutable, CreateSettings(1), NullLoggerFactory));

        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    }
}
