using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace WinUIAppKit.EspHome;

/// <summary>
/// One Home Assistant connection: the encrypted handshake, then requests answered from the device and states pushed
/// to it once it subscribes. Replies and pushes go through one send queue drained by one task, so frames never
/// interleave and the encryption counter stays in order. <see cref="RunAsync"/> never throws; any protocol or I/O
/// error ends the connection, and Home Assistant reconnects on its own.
/// </summary>
internal sealed class EspHomeConnection : IDisposable
{
    static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>Time a new connection gets to finish the handshake (before it has proved it knows the key).</summary>
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Home Assistant pings every 20 s and gives up after about 90 s without an answer; a connection silent for
    /// longer than that is dead (a PC that slept, an HA host that vanished) and is closed.
    /// </summary>
    static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);

    /// <summary>How long a relist waits for Home Assistant to acknowledge the disconnect before closing anyway.</summary>
    static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(3);

    readonly TcpClient _tcp;
    readonly IEspHomeDevice _device;
    readonly byte[] _psk;
    readonly string _serverInfo;
    readonly Action _changed;
    readonly CancellationTokenSource _lifetime = new();
    readonly Channel<ApiMessage> _outbox = Channel.CreateUnbounded<ApiMessage>(new UnboundedChannelOptions { SingleReader = true });
    volatile bool _established, _subscribed;

    /// <param name="tcp">The accepted socket; disposed with the connection.</param>
    /// <param name="device">The device to present.</param>
    /// <param name="psk">The 32-byte encryption key.</param>
    /// <param name="serverInfo">Shown in Home Assistant's logs.</param>
    /// <param name="changed">Called (from any thread) when the connection is established or ends.</param>
    public EspHomeConnection(TcpClient tcp, IEspHomeDevice device, byte[] psk, string serverInfo, Action changed)
    {
        _tcp = tcp;
        _device = device;
        _psk = psk;
        _serverInfo = serverInfo;
        _changed = changed;
        Remote = tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
    }

    public string Remote { get; }

    /// <summary>The handshake succeeded: the client knows the key.</summary>
    public bool IsEstablished => _established;

    /// <summary>Queues a state for the client if it has subscribed to states.</summary>
    public void Push(EspHomeState state)
    {
        if (_subscribed)
        {
            _outbox.Writer.TryWrite(ApiMessages.State(state));
        }
    }

    /// <summary>
    /// Asks the client to disconnect, as ESPHome does when its entities change: Home Assistant acknowledges, closes,
    /// and reconnects about 5 s later, reading the entity list again. Closes anyway if no acknowledgement comes.
    /// </summary>
    public void RequestDisconnect()
    {
        if (!_established)
        {
            Close();
            return;
        }

        _outbox.Writer.TryWrite(ApiMessages.Empty(ApiMessages.DisconnectRequest));
        _ = CloseAfterGraceAsync();
    }

    /// <summary>Ends the connection now. Safe to call more than once, from any thread.</summary>
    public void Close()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Serves the client until it leaves, errs, or <paramref name="ct"/> is cancelled. Never throws.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        NoiseTransport? transport = null;
        Task? sending = null;
        try
        {
            transport = await HandshakeAsync(linked.Token);
            _established = true;
            Logger.Info("Home Assistant connected from {Remote}", Remote);
            _changed();

            sending = SendLoopAsync(transport, linked);
            await ReadLoopAsync(transport, linked.Token);
        }
        catch (OperationCanceledException)
        {
            // Closed by the app (exit, feature turned off, relist) or idle too long.
        }
        catch (PlaintextRefusedException)
        {
            Logger.Info("Refused an unencrypted client from {Remote}", Remote);
        }
        catch (NoiseAuthenticationException)
        {
            Logger.Warn("A client from {Remote} used a different encryption key", Remote);
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException)
        {
            Logger.Debug("Client {Remote} disconnected: {Reason}", Remote, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            Logger.Warn("Dropped client {Remote}: {Reason}", Remote, ex.Message);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Unexpected error serving {Remote}", Remote);
        }
        finally
        {
            // Let queued replies (a DisconnectResponse) go out before the socket closes.
            _outbox.Writer.TryComplete();
            if (sending != null)
            {
                try
                {
                    await sending.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception)
                {
                }
            }

            transport?.Dispose();
            if (_established)
            {
                Logger.Info("Home Assistant disconnected from {Remote}", Remote);
            }

            _established = false;
            _changed();
        }
    }

    public void Dispose()
    {
        Close();
        _tcp.Dispose();
        _lifetime.Dispose();
    }

    async Task<NoiseTransport> HandshakeAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            return await NoiseTransport.AcceptAsync(_tcp.GetStream(), _psk, _device.Identity, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException($"No completed handshake within {HandshakeTimeout.TotalSeconds:0} s.");
        }
    }

    /// <summary>Reads requests and answers them until the client closes or asks to disconnect.</summary>
    async Task ReadLoopAsync(NoiseTransport transport, CancellationToken ct)
    {
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(IdleTimeout);
            var message = await transport.ReadAsync(idle.Token);
            if (message == null)
            {
                return;   // the client closed
            }

            if (!Handle(message.Value.Id, ProtoFields.Parse(message.Value.Payload)))
            {
                return;
            }
        }
    }

    /// <summary>Answers one request. Returns false when the connection should end.</summary>
    bool Handle(int id, ProtoFields fields)
    {
        switch (id)
        {
            case ApiMessages.HelloRequest:
                Logger.Debug("Client {Remote} is {ClientInfo}, API {Major}.{Minor}", Remote, fields.String(1), fields.Number(2), fields.Number(3));
                Send(ApiMessages.Hello(_device.Identity, _serverInfo));
                return true;

            case ApiMessages.DeviceInfoRequest:
                Send(ApiMessages.DeviceInfo(_device.Identity));
                return true;

            case ApiMessages.ListEntitiesRequest:
                foreach (var entity in _device.Entities)
                {
                    Send(ApiMessages.Describe(entity));
                }

                Send(ApiMessages.Empty(ApiMessages.ListEntitiesDoneResponse));
                return true;

            case ApiMessages.SubscribeStatesRequest:
                // Subscribed first, so a change while the snapshot is sent is pushed too (a duplicate at worst).
                _subscribed = true;
                foreach (var state in _device.States)
                {
                    Send(ApiMessages.State(state));
                }

                return true;

            case ApiMessages.SelectCommandRequest:
                RunCommand(() => _device.Select(fields.Fixed32(1), fields.String(2)));
                return true;

            case ApiMessages.SwitchCommandRequest:
                RunCommand(() => _device.SetSwitch(fields.Fixed32(1), fields.Bool(2)));
                return true;

            case ApiMessages.NumberCommandRequest:
                RunCommand(() => _device.SetNumber(fields.Fixed32(1), fields.Float(2)));
                return true;

            case ApiMessages.ButtonCommandRequest:
                RunCommand(() => _device.Press(fields.Fixed32(1)));
                return true;

            case ApiMessages.PingRequest:
                Send(ApiMessages.Empty(ApiMessages.PingResponse));
                return true;

            case ApiMessages.DisconnectRequest:
                Send(ApiMessages.Empty(ApiMessages.DisconnectResponse));
                return false;

            case ApiMessages.DisconnectResponse:
                return false;   // the acknowledgement of our own request (a relist)

            default:
                // Authentication (still sent by Home Assistant, nothing waits for it), the Home Assistant service
                // and state subscriptions, logs, and anything newer: ignored, as ESPHome firmware does.
                return true;
        }
    }

    void Send(ApiMessage message) => _outbox.Writer.TryWrite(message);

    void RunCommand(Action command)
    {
        try
        {
            command();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "A command from {Remote} failed", Remote);
        }
    }

    /// <summary>Writes queued messages in order. A failed write ends the connection.</summary>
    async Task SendLoopAsync(NoiseTransport transport, CancellationTokenSource lifetime)
    {
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync(lifetime.Token))
            {
                await transport.WriteAsync(message, lifetime.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug("Writing to {Remote} failed: {Reason}", Remote, ex.Message);
            lifetime.Cancel();
        }
    }

    async Task CloseAfterGraceAsync()
    {
        try
        {
            await Task.Delay(DisconnectGrace, _lifetime.Token);
            Close();
        }
        catch (Exception)
        {
            // Already closed.
        }
    }
}
