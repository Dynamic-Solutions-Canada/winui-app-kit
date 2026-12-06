using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WinUIAppKit.EspHome;

namespace WinUIAppKit.EspHome.Tests;

/// <summary>A device with one entity of each kind, served on a free local port, that records the commands it gets.</summary>
sealed class FakeDevice : IEspHomeDevice, IDisposable
{
    public const uint SetupKey = 1, AutoKey = 2, SwitchingKey = 3, MixKey = 4, ShutDownKey = 5, CpuKey = 6;

    /// <param name="port">0 for a free port; -1 for no server (just the device's shape).</param>
    public FakeDevice(int port = 0)
    {
        if (port >= 0)
        {
            Server = new EspHomeServer(this, Key, port, "Test 1.0");
            Server.Start();
        }
    }

    public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);

    public EspHomeServer Server { get; } = null!;

    public List<string> Commands { get; } = new();

    public EspHomeIdentity Identity { get; } = new(
        Name: "testapp-test",
        FriendlyName: "Test PC",
        MacHex: "02abcdef0123",
        Manufacturer: "Test maker",
        Model: "Test model",
        ProjectName: "test.testapp",
        ProjectVersion: "1.0");

    public IReadOnlyList<EspHomeEntity> Entities { get; } =
    [
        new EspHomeSelect(SetupKey, "setup", "Setup", "mdi:monitor", ["Desk", "TV"]),
        new EspHomeSwitch(AutoKey, "auto_switch", "Auto-switch", "mdi:usb"),
        new EspHomeBinarySensor(SwitchingKey, "switching", "Switching", "", "running"),
        new EspHomeNumber(MixKey, "mix", "Mix", "mdi:tune-vertical", 0, 100, 1, "%"),
        new EspHomeButton(ShutDownKey, "shut_down", "Shut down", "mdi:power", "restart"),
        new EspHomeSensor(CpuKey, "cpu", "CPU", "mdi:cpu-64-bit", "%", 1, "", EspHomeStateClass.Measurement),
    ];

    public IReadOnlyList<EspHomeState> States { get; } =
    [
        new EspHomeSelectState(SetupKey, "Desk"),
        new EspHomeSwitchState(AutoKey, true),
        new EspHomeBinarySensorState(SwitchingKey, false),
        new EspHomeNumberState(MixKey, 50),
        new EspHomeSensorState(CpuKey, 12.5f),
    ];

    public void Select(uint key, string option)
    {
        lock (Commands)
        {
            Commands.Add($"select {key} {option}");
        }
    }

    public void SetSwitch(uint key, bool on)
    {
        lock (Commands)
        {
            Commands.Add($"switch {key} {on}");
        }
    }

    public void SetNumber(uint key, float value)
    {
        lock (Commands)
        {
            Commands.Add($"number {key} {value}");
        }
    }

    public void Press(uint key)
    {
        lock (Commands)
        {
            Commands.Add($"press {key}");
        }
    }

    public void Dispose() => Server?.Dispose();
}

/// <summary>
/// The device the interop test talks to: the same identity and entities as <see cref="FakeDevice"/>, but it acts on
/// commands. A pick in the select and a new number become their states (and are pushed back), a button press turns the binary sensor on; turning the switch off makes the server
/// relist, which is how the test sees aioesphomeapi handle a device-initiated disconnect.
/// </summary>
sealed class InteropDevice : IEspHomeDevice, IDisposable
{
    readonly FakeDevice _shape = new(port: -1);
    string _setup = "Desk";
    bool _auto = true;
    float _mix = 50;
    bool _shutDown;

    public InteropDevice(int port, byte[] key)
    {
        Server = new EspHomeServer(this, key, port, "Interop 1.0");
        Server.Start();
    }

    public EspHomeServer Server { get; }

    public EspHomeIdentity Identity => _shape.Identity;

    public IReadOnlyList<EspHomeEntity> Entities => _shape.Entities;

    public IReadOnlyList<EspHomeState> States =>
    [
        new EspHomeSelectState(FakeDevice.SetupKey, _setup),
        new EspHomeSwitchState(FakeDevice.AutoKey, _auto),
        new EspHomeBinarySensorState(FakeDevice.SwitchingKey, _shutDown),
        new EspHomeNumberState(FakeDevice.MixKey, _mix),
        new EspHomeSensorState(FakeDevice.CpuKey, 12.5f),
    ];

    public void Select(uint key, string option)
    {
        Console.WriteLine($"select {key} {option}");
        _setup = option;
        Server.Publish(new EspHomeSelectState(key, option));
    }

    public void SetSwitch(uint key, bool on)
    {
        Console.WriteLine($"switch {key} {on}");
        _auto = on;
        Server.Publish(new EspHomeSwitchState(key, on));
        if (!on)
        {
            Server.Relist();
        }
    }

    /// <summary>A new mix becomes the number's state, pushed back.</summary>
    public void SetNumber(uint key, float value)
    {
        Console.WriteLine($"number {key} {value}");
        _mix = value;
        Server.Publish(new EspHomeNumberState(key, value));
    }

    /// <summary>A press turns the binary sensor on, so the client can see it arrived.</summary>
    public void Press(uint key)
    {
        Console.WriteLine($"press {key}");
        _shutDown = true;
        Server.Publish(new EspHomeBinarySensorState(FakeDevice.SwitchingKey, true));
    }

    public void Dispose() => Server.Dispose();
}

/// <summary>The server refused the handshake with this reason.</summary>
sealed class HandshakeRejectedException(string reason) : Exception("Handshake rejected: " + reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The client side of the ESPHome Noise connection, written from the protocol description (as aioesphomeapi sends
/// it: an empty hello, then message A), to drive the server from the outside.
/// </summary>
sealed class TestClient : IAsyncDisposable
{
    readonly TcpClient _tcp;
    readonly NetworkStream _stream;
    readonly NoiseCipher _send, _receive;

    TestClient(TcpClient tcp, NoiseCipher send, NoiseCipher receive, string name, string mac)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _send = send;
        _receive = receive;
        ServerName = name;
        ServerMac = mac;
    }

    public string ServerName { get; }

    public string ServerMac { get; }

    public static async Task<TestClient> ConnectAsync(int port, byte[] key)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        var stream = tcp.GetStream();

        // Empty hello, then 0x00 + message A, in one write as aioesphomeapi does.
        using var handshake = new NoiseHandshake(key, [.. "NoiseAPIInit"u8, 0, 0]);
        var messageA = handshake.WriteMessageA();
        await stream.WriteAsync((byte[])[0x01, 0x00, 0x00, 0x01, 0x00, (byte)(messageA.Length + 1), 0x00, .. messageA]);

        var serverHello = await ReadFrameAsync(stream) ?? throw new EndOfStreamException("No server hello.");
        if (serverHello[0] != 0x01)
        {
            throw new InvalidDataException("The server chose an unknown protocol.");
        }

        var parts = Encoding.ASCII.GetString(serverHello, 1, serverHello.Length - 1).Split('\0');

        var reply = await ReadFrameAsync(stream) ?? throw new EndOfStreamException("No handshake reply.");
        if (reply[0] != 0x00)
        {
            throw new HandshakeRejectedException(Encoding.ASCII.GetString(reply, 1, reply.Length - 1));
        }

        handshake.ReadMessageB(reply.AsSpan(1));
        var (send, receive) = handshake.Split();
        return new TestClient(tcp, send, receive, parts[0], parts[1]);
    }

    public async Task SendAsync(int id, byte[]? payload = null)
    {
        payload ??= [];
        byte[] plaintext = [(byte)(id >> 8), (byte)id, (byte)(payload.Length >> 8), (byte)payload.Length, .. payload];
        var ciphertext = _send.Encrypt(plaintext);
        await _stream.WriteAsync((byte[])[0x01, (byte)(ciphertext.Length >> 8), (byte)ciphertext.Length, .. ciphertext]);
    }

    /// <summary>The next message, or null when the server closed the connection.</summary>
    public async Task<(int Id, ProtoFields Fields)?> ReadAsync()
    {
        byte[]? frame;
        try
        {
            frame = await ReadFrameAsync(_stream);
        }
        catch (IOException)
        {
            return null;   // a reset counts as closed
        }

        if (frame == null)
        {
            return null;
        }

        var plaintext = _receive.Decrypt(frame);
        int id = (plaintext[0] << 8) | plaintext[1];
        int length = (plaintext[2] << 8) | plaintext[3];
        return (id, ProtoFields.Parse(plaintext.AsSpan(4, length)));
    }

    /// <summary>The next message, which must have id <paramref name="id"/>.</summary>
    public async Task<ProtoFields> ExpectAsync(int id)
    {
        var message = await ReadAsync() ?? throw new EndOfStreamException($"The server closed while message {id} was expected.");
        if (message.Id != id)
        {
            throw new InvalidDataException($"Expected message {id}, got {message.Id}.");
        }

        return message.Fields;
    }

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        _send.Dispose();
        _receive.Dispose();
        return ValueTask.CompletedTask;
    }

    static async Task<byte[]?> ReadFrameAsync(NetworkStream stream)
    {
        var header = new byte[3];
        int read = await stream.ReadAsync(header.AsMemory(0, 1));
        if (read == 0)
        {
            return null;
        }

        await stream.ReadExactlyAsync(header.AsMemory(1, 2));
        var body = new byte[(header[1] << 8) | header[2]];
        await stream.ReadExactlyAsync(body);
        return body;
    }
}
