using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.UI.Dispatching;
using WinUIAppKit.Settings;

namespace WinUIAppKit.EspHome;

/// <summary>Where an <see cref="EspHomeHost"/> stands, for the app's Settings page.</summary>
public enum EspHomeStatus
{
    /// <summary>Turned off: nothing listens or is advertised.</summary>
    Off,

    /// <summary>Listening and advertised; Home Assistant has not connected (or has not been given the key yet).</summary>
    Waiting,

    /// <summary>Home Assistant is connected with the key.</summary>
    Connected,

    /// <summary>Turned on, but the server could not listen on any port (in the log).</summary>
    Failed,
}

/// <summary>
/// The app's side of a Home Assistant connection: what entities it has, what they show, and what to do when Home
/// Assistant changes one. Every member is called on the UI thread. The commands default to doing nothing, so an app
/// implements only those its entity types need. A command the app ignores or adjusts needs no extra work: the host
/// sends that entity's real state back to Home Assistant after every command.
/// </summary>
public interface IEspHomeEntitySource
{
    /// <summary>
    /// The entities as they are now, in the order Home Assistant lists them. Keys and names must stay the same for
    /// the life of each entity. A change (a select's options, an entity added) makes Home Assistant reconnect.
    /// </summary>
    IReadOnlyList<EspHomeEntity> Entities { get; }

    /// <summary>Every entity's current state. An entity with no state here shows as unknown.</summary>
    IReadOnlyList<EspHomeState> States { get; }

    /// <summary>Home Assistant picked <paramref name="option"/> in select <paramref name="key"/>.</summary>
    /// <param name="key">The select's key.</param>
    /// <param name="option">One of the options Home Assistant last read, which may no longer be one of today's.</param>
    void Select(uint key, string option)
    {
    }

    /// <summary>Home Assistant turned switch <paramref name="key"/> on or off.</summary>
    /// <param name="key">The switch's key.</param>
    /// <param name="on">The position Home Assistant asked for.</param>
    void SetSwitch(uint key, bool on)
    {
    }

    /// <summary>Home Assistant set number <paramref name="key"/>; clamp and round <paramref name="value"/> before use.</summary>
    /// <param name="key">The number's key.</param>
    /// <param name="value">The value Home Assistant asked for.</param>
    void SetNumber(uint key, float value)
    {
    }

    /// <summary>Home Assistant pressed button <paramref name="key"/>.</summary>
    /// <param name="key">The button's key.</param>
    void Press(uint key)
    {
    }
}

/// <summary>Who an app is to Home Assistant, and where it keeps its pairing. Every value is permanent once shipped.</summary>
/// <param name="Store">The app's protected store, which keeps the key and device id (kit README, "Credentials").</param>
/// <param name="StoreName">The name the pairing is kept under in <paramref name="Store"/>, for example "home-assistant".</param>
/// <param name="NodePrefix">The start of the node name, lower case, for example "chatmixr"; the PC's name follows.</param>
/// <param name="ProductName">The app's name, shown as the device's name and model.</param>
/// <param name="Manufacturer">The publisher, shown as the manufacturer (at most 20 characters).</param>
/// <param name="PreferredPort">
/// The app's own TCP port from the family's block (app-standards), tried on the first start. Each app has its own,
/// because several can run on one PC. When it is taken, the host takes any free port instead; either way the port is
/// saved with the pairing and tried first next time, and Home Assistant follows it through the advertisement.
/// </param>
public sealed record EspHomeHostOptions(ProtectedStore Store, string StoreName, string NodePrefix, string ProductName, string Manufacturer, int PreferredPort);

/// <summary>
/// Presents the app to Home Assistant as an ESPHome device, found by Home Assistant's built-in ESPHome integration
/// over mDNS, with every connection encrypted with a key the user pastes into Home Assistant. Owns the server, the
/// advertisement, the pairing and the status the Settings page shows; the app supplies the entities through an
/// <see cref="IEspHomeEntitySource"/> and calls <see cref="Refresh"/> whenever they might have changed.
/// <para>
/// Created and used on the UI thread. An app turns it on with <see cref="SetEnabled"/> (an opt-in setting) and adds
/// <see cref="Dispose"/> as an exit step. Entity list changes are sent after a short pause, because each makes Home
/// Assistant reconnect for about 5 seconds; state changes go out at once.
/// </para>
/// </summary>
public sealed class EspHomeHost : IDisposable
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>
    /// How long entity list changes must pause before Home Assistant is made to re-read the list. A name box saves on
    /// every keystroke, and each re-read disconnects Home Assistant for about 5 s.
    /// </summary>
    private static readonly TimeSpan RelistDelay = TimeSpan.FromSeconds(3);

    /// <summary>Network changes come in bursts (an adapter waking, DHCP); advertise again once they settle.</summary>
    private static readonly TimeSpan RepublishDelay = TimeSpan.FromSeconds(5);

    private readonly DispatcherQueue _dispatcher;
    private readonly EspHomeHostOptions _options;
    private readonly IEspHomeEntitySource _source;
    private readonly DispatcherQueueTimer _relist;
    private readonly DispatcherQueueTimer _republish;
    private readonly Dictionary<uint, EspHomeState> _published = [];
    private readonly Device _device;
    private EspHomePairing? _pairing;
    private EspHomeServer? _server;
    private DnsSdAdvertiser? _advertiser;

    /// <summary>The entities as connected clients last read them.</summary>
    private EntityList _listed = EntityList.Empty;

    /// <summary>The entities as they are now; a different list from <see cref="_listed"/> until the relist runs.</summary>
    private EntityList _current = EntityList.Empty;

    /// <summary>Creates the host, turned off. Call on the UI thread.</summary>
    /// <param name="dispatcher">The UI thread's dispatcher, where the source is called.</param>
    /// <param name="options">Who the app is to Home Assistant.</param>
    /// <param name="source">The app's entities.</param>
    public EspHomeHost(DispatcherQueue dispatcher, EspHomeHostOptions options, IEspHomeEntitySource source)
    {
        _dispatcher = dispatcher;
        _options = options;
        _source = source;
        _device = new Device(this);

        _relist = dispatcher.CreateTimer();
        _relist.Interval = RelistDelay;
        _relist.IsRepeating = false;
        _relist.Tick += (_, _) => Relist();

        _republish = dispatcher.CreateTimer();
        _republish.Interval = RepublishDelay;
        _republish.IsRepeating = false;
        _republish.Tick += (_, _) => Advertise();

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    /// <summary>Raised on the UI thread when <see cref="Status"/> or <see cref="Key"/> changes.</summary>
    public event Action? StatusChanged;

    /// <summary>Where the connection stands.</summary>
    public EspHomeStatus Status { get; private set; } = EspHomeStatus.Off;

    /// <summary>The encryption key to paste into Home Assistant; empty until the host is first turned on.</summary>
    public string Key => _pairing?.Key ?? "";

    /// <summary>
    /// The port Home Assistant connects to, for the Settings page ("Listening on port N"), so a user whose Home
    /// Assistant can't see the advertisement can add the device by hand. 0 until the host first starts.
    /// </summary>
    public int Port => _server?.Port ?? _pairing?.Port ?? 0;

    /// <summary>Turned on but not running; it stays so until turned off and on again.</summary>
    private bool HasFailed => Status == EspHomeStatus.Failed;

    /// <summary>
    /// Turns the connection on or off, to match the app's setting; call at startup and when the setting changes.
    /// Turning it on after a failure tries again. Making the first pairing reads and writes the
    /// protected store, so the first call that turns it on does a little file I/O.
    /// </summary>
    /// <param name="enabled">True to listen and advertise.</param>
    public void SetEnabled(bool enabled)
    {
        bool retry = enabled && HasFailed;
        if (retry)
        {
            SetStatus(EspHomeStatus.Off);
        }

        if (enabled && _server == null && !HasFailed)
        {
            Start();
        }
        else if (!enabled && Status != EspHomeStatus.Off)
        {
            Stop();
        }
    }

    /// <summary>
    /// Re-reads the source: sends changed states at once, and schedules a relist when the entity list Home Assistant
    /// has would change. When the list is back to the one Home Assistant already has (a rename typed and undone), a
    /// pending relist is dropped. Cheap when nothing changed; call it whenever the app's state changes.
    /// </summary>
    public void Refresh()
    {
        if (_server == null)
        {
            return;
        }

        var next = EntityList.From(_source.Entities);
        if (next.SameAs(_listed))
        {
            _relist.Stop();
        }
        else if (!next.SameAs(_current))
        {
            _relist.Stop();
            _relist.Start();
        }

        _current = next;
        PublishStates();
    }

    /// <summary>
    /// Replaces the encryption key. Home Assistant is disconnected and asks the user for the new key; the device and
    /// its entities stay the same in Home Assistant.
    /// </summary>
    public void NewKey()
    {
        _pairing = (_pairing ?? EspHomePairing.LoadOrCreate(_options.Store, _options.StoreName)).WithNewKey();
        if (_server != null)
        {
            Stop();
            Start();
        }
        else
        {
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Stops listening and withdraws the advertisement without waiting, so it can run as an exit step.</summary>
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _relist.Stop();
        _republish.Stop();
        _server?.Dispose();
        _server = null;
        _advertiser?.Stop(TimeSpan.Zero);
        _advertiser = null;
    }

    private void Start()
    {
        _pairing ??= EspHomePairing.LoadOrCreate(_options.Store, _options.StoreName);
        _device.Identity = EspHomeIdentity.For(
            _options.NodePrefix, Environment.MachineName, _pairing.DeviceId, _options.ProductName, _options.Manufacturer, AppEnvironment.Version);

        // Everything a first client reads, before the server can accept one.
        _published.Clear();
        _current = _listed = EntityList.From(_source.Entities);
        _device.Entities = _listed.Entities;
        _device.States = _source.States;

        var server = Listen();
        if (server == null)
        {
            SetStatus(EspHomeStatus.Failed);
            return;
        }

        _server = server;
        if (server.Port != _pairing.Port)
        {
            // A first start has no saved port, so only a later change is a move Home Assistant has to follow.
            if (_pairing.Port == 0)
            {
                Logger.Info("Home Assistant connection uses port {Port}", server.Port);
            }
            else
            {
                Logger.Info("Home Assistant connection moved from port {Old} to {Port}", _pairing.Port, server.Port);
            }

            _pairing = _pairing.WithPort(server.Port);
        }

        _advertiser = new DnsSdAdvertiser();
        Advertise();
        SetStatus(EspHomeStatus.Waiting);
    }

    /// <summary>
    /// Starts a server on the first port that is free: the saved port, then the app's preferred one, then any port
    /// Windows picks. Returns null only when none can listen (logged).
    /// </summary>
    private EspHomeServer? Listen()
    {
        string serverInfo = _options.ProductName + " " + AppEnvironment.Version;
        foreach (int port in EspHomeServer.PortsToTry(_pairing!.Port, _options.PreferredPort))
        {
            var server = new EspHomeServer(_device, _pairing.KeyBytes, port, serverInfo);
            server.ClientsChanged += () => _dispatcher.TryEnqueue(UpdateConnectionStatus);
            try
            {
                server.Start();
                return server;
            }
            catch (SocketException ex)
            {
                server.Dispose();
                if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied)
                {
                    Logger.Info("Port {Port} is taken, so the Home Assistant connection uses another", port);
                    continue;
                }

                Logger.Error("Couldn't start the Home Assistant connection on port {Port}: {Reason}", port, ex.Message);
                return null;
            }
        }

        Logger.Error("Couldn't start the Home Assistant connection on any port");
        return null;
    }

    private void Stop()
    {
        _relist.Stop();
        _republish.Stop();
        _server?.Dispose();
        _server = null;

        // Withdrawing waits for Windows to confirm; keep that off the UI thread.
        var advertiser = _advertiser;
        _advertiser = null;
        if (advertiser != null)
        {
            _ = Task.Run(advertiser.Dispose);
        }

        SetStatus(EspHomeStatus.Off);
    }

    /// <summary>Hands the new entity list to new connections and makes connected clients re-read it.</summary>
    private void Relist()
    {
        _listed = _current;
        _device.Entities = _listed.Entities;
        _published.Clear();
        _device.States = _source.States;
        Logger.Info("The Home Assistant entities changed; Home Assistant will reconnect to read them");
        _server?.Relist();
    }

    /// <summary>
    /// Sends each changed state, and keeps the snapshot new subscribers get. While a relist is pending, a select may
    /// pick an option the list Home Assistant has doesn't contain yet (a renamed setup, a device just added); Home
    /// Assistant would show that select as unknown, so its last valid state is kept until the relist sends the new one.
    /// </summary>
    private void PublishStates()
    {
        var shown = new List<EspHomeState>();
        foreach (var state in _source.States)
        {
            if (!_listed.Shows(state))
            {
                // Held back until the relist; new subscribers get what was last sent, or nothing.
                if (_published.TryGetValue(state.Key, out var held))
                {
                    shown.Add(held);
                }

                continue;
            }

            shown.Add(state);
            if (!_published.TryGetValue(state.Key, out var last) || last != state)
            {
                _published[state.Key] = state;
                _server?.Publish(state);
            }
        }

        _device.States = shown;
    }

    /// <summary>
    /// Runs a command from a connection thread on the UI thread, then sends the entity's state whether or not it
    /// changed, so Home Assistant shows what really happened (it does not update selects, numbers or switches itself).
    /// </summary>
    private void RunCommand(uint key, Action<IEspHomeEntitySource> command) => _dispatcher.TryEnqueue(() =>
    {
        if (_server == null)
        {
            return;
        }

        try
        {
            command(_source);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "A Home Assistant command failed");
        }

        _published.Remove(key);
        Refresh();
    });

    private void Advertise()
    {
        var advertiser = _advertiser;
        var identity = _device.Identity;
        int port = _server?.Port ?? 0;
        if (advertiser == null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                advertiser.Publish(identity, port);
                foreach (var network in PublicNetworks.Find())
                {
                    Logger.Warn("Windows treats network '{Network}' as public, so Home Assistant can't connect through it", network.Name);
                }
            }
            catch (ObjectDisposedException)
            {
                // Turned off meanwhile.
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Couldn't advertise to Home Assistant");
            }
        });
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_advertiser != null)
        {
            _republish.Stop();
            _republish.Start();
        }
    });

    private void UpdateConnectionStatus()
    {
        if (_server != null)
        {
            SetStatus(_server.ConnectedClients > 0 ? EspHomeStatus.Connected : EspHomeStatus.Waiting);
        }
    }

    private void SetStatus(EspHomeStatus status)
    {
        if (Status != status)
        {
            Status = status;
            StatusChanged?.Invoke();
        }
    }

    /// <summary>
    /// The device as the server's connection threads see it: snapshots swapped whole on the UI thread, and commands
    /// handed back to the UI thread.
    /// </summary>
    private sealed class Device(EspHomeHost host) : IEspHomeDevice
    {
        private volatile EspHomeIdentity _identity = EspHomeIdentity.For("esphome", "pc", "000000000000", "", "", "");
        private volatile IReadOnlyList<EspHomeEntity> _entities = [];
        private volatile IReadOnlyList<EspHomeState> _states = [];

        public EspHomeIdentity Identity { get => _identity; set => _identity = value; }

        public IReadOnlyList<EspHomeEntity> Entities { get => _entities; set => _entities = value; }

        public IReadOnlyList<EspHomeState> States { get => _states; set => _states = value; }

        public void Select(uint key, string option) => host.RunCommand(key, s => s.Select(key, option));

        public void SetSwitch(uint key, bool on) => host.RunCommand(key, s => s.SetSwitch(key, on));

        public void SetNumber(uint key, float value) => host.RunCommand(key, s => s.SetNumber(key, value));

        public void Press(uint key) => host.RunCommand(key, s => s.Press(key));
    }
}
