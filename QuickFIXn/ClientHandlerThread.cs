using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System;
using Microsoft.Extensions.Logging;
using QuickFix.Logger;
using QuickFix.Util;

namespace QuickFix;

/// <summary>
/// Created by a ThreadedSocketReactor to handle a client connection.
/// Each ClientHandlerThread has a SocketReader which reads
/// from the socket.
/// </summary>
internal class ClientHandlerThread : IResponder, IDisposable
{
    internal class ExitedEventArgs : EventArgs
    {
        public ClientHandlerThread ClientHandlerThread { get; private set; }

        public ExitedEventArgs(ClientHandlerThread clientHandlerThread)
        {
            ClientHandlerThread = clientHandlerThread;
        }
    }

    internal delegate void ExitedEventHandler(object sender, ExitedEventArgs e);
    internal event ExitedEventHandler? Exited;

    public long Id { get; private set; }

    private Thread? _thread = null;
    private volatile bool _isShutdownRequested = false;

    private readonly TcpClient _tcpClient;
    private readonly SocketSettings _socketSettings;
    private readonly AcceptorSocketDescriptor? _acceptorDescriptor;
    private readonly IQuickFixLoggerFactory _loggerFactory;
    private readonly ILogger _nonSessionLog;

    /// <summary>
    /// Cancels a stream setup (e.g. an SSL handshake) that is still in progress when shutdown is requested
    /// </summary>
    private readonly CancellationTokenSource _setupCancellation = new();

    private readonly Lock _readerLock = new();

    /// <summary>
    /// Created on this object's own thread (see <see cref="Run"/>), because creating it may
    /// block on the network, e.g. for the SSL handshake.
    /// Null until the stream is set up.
    /// </summary>
    private volatile SocketReader? _socketReader;

    /// <summary>
    /// Does not do any network I/O, so it is safe to call from the acceptor's accept loop.
    /// Stream setup (including any SSL handshake) happens on this object's own thread once <see cref="Start"/> is called.
    /// </summary>
    internal ClientHandlerThread(
        TcpClient tcpClient,
        long clientId,
        SocketSettings socketSettings,
        AcceptorSocketDescriptor? acceptorDescriptor,
        IQuickFixLoggerFactory loggerFactory
    ) {
        Id = clientId;
        _tcpClient = tcpClient;
        _socketSettings = socketSettings;
        _acceptorDescriptor = acceptorDescriptor;
        _loggerFactory = loggerFactory;
        _nonSessionLog = loggerFactory.CreateNonSessionLogger<ClientHandlerThread>();
    }

    public void Start()
    {
        _thread = new Thread(Run);
        _thread.Start();
    }

    public void Shutdown(string reason)
    {
        // TODO - need the reason param?
        _isShutdownRequested = true;
        try
        {
            _setupCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        { }
    }

    public void Join()
    {
        if (_thread is null)
            return;
        if (_thread.IsAlive)
            _thread.Join(5000);
        _thread = null;
    }

    private void Run()
    {
        SocketReader? reader = CreateSocketReader();

        while (reader is not null && !_isShutdownRequested)
        {
            try
            {
                reader.Read();
            }
            catch (Exception e)
            {
                Shutdown(e.Message);
            }
        }

        OnExited();
    }

    /// <summary>
    /// Set up the stream (including the SSL handshake, if enabled) and the SocketReader.
    /// On failure, the connection is closed and null is returned.
    /// </summary>
    private SocketReader? CreateSocketReader()
    {
        SocketReader reader;
        try
        {
            reader = new SocketReader(_tcpClient, _socketSettings, this, _acceptorDescriptor, _loggerFactory,
                _setupCancellation.Token);
        }
        catch (Exception e)
        {
            // AuthenticationExceptions are already logged by SslStreamFactory
            if (!_isShutdownRequested && e is not AuthenticationException)
                _nonSessionLog.Log(LogLevel.Error, e, "Error accepting connection: {Message}", e.GetFullMessage());
            _tcpClient.Close();
            return null;
        }

        lock (_readerLock)
        {
            if (_disposed)
            {
                // Dispose() ran while the stream was being set up
                reader.Dispose();
                return null;
            }
            _socketReader = reader;
        }
        return reader;
    }

    private void OnExited() {
        Exited?.Invoke(this, new ExitedEventArgs(this));
    }

    #region Responder Members

    public bool Send(string data)
    {
        SocketReader? reader = _socketReader;
        return reader is not null && reader.Send(data) > 0;
    }

    public void Disconnect()
    {
        Shutdown("Disconnected");
    }

    #endregion

    ~ClientHandlerThread() => Dispose(false);
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private bool _disposed = false;
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            lock (_readerLock)
            {
                _disposed = true;
                if (_socketReader is not null)
                    _socketReader.Dispose();
                else
                    _tcpClient.Close(); // stream setup still in progress (or failed); this also aborts it
            }
            _setupCancellation.Dispose();
        }
        _disposed = true;
    }
}
