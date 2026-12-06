using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace WinUIAppKit.EspHome;

/// <summary>
/// Presents an <see cref="IEspHomeDevice"/> to Home Assistant over ESPHome's native API: listens on TCP, runs one
/// <see cref="EspHomeConnection"/> per client, and fans state changes out to every subscribed client. Every connection
/// is encrypted with the pre-shared key; there is no plaintext mode. Knows nothing about what the device controls.
/// </summary>
internal sealed class EspHomeServer : IDisposable
{
    static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Home Assistant opens one connection; the rest is headroom for reconnects. Further sockets are closed as soon as
    /// they are accepted, so idle connections that never finish the handshake cannot pile up.
    /// </summary>
    const int MaxConnections = 8;

    readonly IEspHomeDevice _device;
    readonly byte[] _psk;
    readonly int _port;
    readonly string _serverInfo;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<EspHomeConnection, byte> _connections = new();
    TcpListener? _listener;

    /// <param name="device">The device to present; called from connection threads.</param>
    /// <param name="psk">The 32-byte encryption key Home Assistant must use. Copied.</param>
    /// <param name="port">The TCP port; 0 picks a free one (tests).</param>
    /// <param name="serverInfo">Shown in Home Assistant's logs, for example "MyApp 1.4.0".</param>
    public EspHomeServer(IEspHomeDevice device, ReadOnlySpan<byte> psk, int port, string serverInfo)
    {
        if (psk.Length != NoiseHandshake.PskSize)
        {
            throw new ArgumentException($"The encryption key is {NoiseHandshake.PskSize} bytes.", nameof(psk));
        }

        _device = device;
        _psk = psk.ToArray();
        _port = port;
        _serverInfo = serverInfo;
    }

    /// <summary>
    /// The ports to try, in order: the one used last (so Home Assistant finds the device where it was), the app's
    /// preferred one, then 0, which lets the system pick any free port. Unset (0) and repeated ports are skipped.
    /// </summary>
    /// <param name="saved">The port saved with the pairing, or 0.</param>
    /// <param name="preferred">The app's own port from the family's block.</param>
    public static IReadOnlyList<int> PortsToTry(int saved, int preferred) =>
        [.. new[] { saved, preferred }.Where(p => p > 0).Distinct(), 0];

    /// <summary>Raised from any thread when a client connects (finishes the handshake) or disconnects.</summary>
    public event Action? ClientsChanged;

    /// <summary>The port actually listened on (useful with port 0). Valid after <see cref="Start"/>.</summary>
    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    /// <summary>Clients that finished the handshake, so know the key.</summary>
    public int ConnectedClients => _connections.Keys.Count(c => c.IsEstablished);

    /// <summary>
    /// Starts listening on every interface: IPv4 and IPv6, or IPv4 alone where IPv6 is turned off. Throws
    /// <see cref="SocketException"/> when it cannot listen, with <see cref="SocketError.AddressAlreadyInUse"/> when
    /// another program has the port.
    /// </summary>
    public void Start()
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.IPv6Any, _port);
            listener.Server.DualMode = true;
            Exclusive(listener);
            listener.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode != SocketError.AddressAlreadyInUse)
        {
            Logger.Info("Listening on IPv4 only: {Reason}", ex.Message);
            listener = new TcpListener(IPAddress.Any, _port);
            Exclusive(listener);
            listener.Start();
        }

        _listener = listener;
        Logger.Info("ESPHome API listening on port {Port}", Port);
        _ = AcceptLoopAsync(listener, _stop.Token);
    }

    /// <summary>
    /// On Windows, makes the port this listener's alone (SO_EXCLUSIVEADDRUSE), so another program can't bind the same
    /// port beside it and quietly take Home Assistant's connections. Other systems already refuse a second listener.
    /// </summary>
    static void Exclusive(TcpListener listener)
    {
        if (OperatingSystem.IsWindows())
        {
            listener.ExclusiveAddressUse = true;
        }
    }

    /// <summary>Sends a changed state to every subscribed client.</summary>
    public void Publish(EspHomeState state)
    {
        foreach (var connection in _connections.Keys)
        {
            connection.Push(state);
        }
    }

    /// <summary>
    /// Makes every client read the entity list again, after it changed. Home Assistant only reads it on connect, so
    /// each client is asked to disconnect and reconnects about 5 s later.
    /// </summary>
    public void Relist()
    {
        foreach (var connection in _connections.Keys)
        {
            connection.RequestDisconnect();
        }
    }

    /// <summary>
    /// Stops listening and closes every connection without waiting for clients, so it is safe in an exit step.
    /// </summary>
    public void Dispose()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        _stop.Cancel();
        _listener?.Stop();
        foreach (var connection in _connections.Keys)
        {
            connection.Dispose();
        }

        Logger.Info("ESPHome API stopped");
    }

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                Logger.Warn("Accepting a connection failed: {Reason}", ex.Message);
                await Task.Delay(200, CancellationToken.None);
                continue;
            }

            if (_connections.Count >= MaxConnections)
            {
                Logger.Debug("Refused a connection: {Max} are already open", MaxConnections);
                client.Dispose();
                continue;
            }

            _ = ServeAsync(client, ct);
        }
    }

    /// <summary>Owns one client from accept to close. Never throws.</summary>
    async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        EnableKeepAlive(client.Client);
        var connection = new EspHomeConnection(client, _device, _psk, _serverInfo, RaiseClientsChanged);
        _connections[connection] = 0;
        try
        {
            await connection.RunAsync(ct);
        }
        finally
        {
            _connections.TryRemove(connection, out _);
            connection.Dispose();
            RaiseClientsChanged();
        }
    }

    /// <summary>Notices a Home Assistant host that vanished without closing (crash, network change) within about a minute.</summary>
    static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        }
        catch (SocketException ex)
        {
            Logger.Debug("Couldn't turn on TCP keep-alive: {Reason}", ex.Message);
        }
    }

    void RaiseClientsChanged()
    {
        try
        {
            ClientsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "A ClientsChanged handler failed");
        }
    }
}
