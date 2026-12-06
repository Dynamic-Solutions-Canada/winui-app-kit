// Portable harness for the kit's ESPHome native API core (WinUIAppKit/EspHome): the protobuf wire format, the Noise
// handshake, and a real server on a local socket driven by a small client written here. It proves the pieces agree
// with each other and with the protocol as documented; that Home Assistant's own client agrees too is proved by the
// interop test in tests/WinUIAppKit.EspHome.Interop. Exits non-zero on the first failed check.
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WinUIAppKit.EspHome.Tests;
using WinUIAppKit.EspHome;

// Server mode for the interop test (tests/WinUIAppKit.EspHome.Interop/run-interop.sh): serve the test device
// until stopped, so Home Assistant's own client can be pointed at it. Never used by npm test.
if (args is ["--serve", var servePort, var serveKey])
{
    using var served = new InteropDevice(int.Parse(servePort), Convert.FromBase64String(serveKey));
    Console.WriteLine("Serving the test device on port " + served.Server.Port);
    await Task.Delay(Timeout.Infinite);
}

var scenarios = new List<(string Name, Func<Task> Body)>
{
    ("protobuf fields written are read back", ProtobufRoundTrip),
    ("protobuf reading skips unknown fields and rejects truncated input", ProtobufUnknownAndTruncated),
    ("float fields round-trip", ProtobufFloat),
    ("node names follow the PC's name in host-name form", NodeNames),
    ("entity lists compare by what Home Assistant reads", EntityListsCompare),
    ("a select state is shown only with an option its listed select has", ListedSelectStates),
    ("ports are tried saved, then preferred, then any free one", PortOrder),
    ("a port in use is refused, and port 0 still listens", PortTaken),
    ("a handshake with the same key gives matching transport ciphers", HandshakeSameKey),
    ("a handshake with a different key fails to authenticate", HandshakeWrongKey),
    ("a client with the key connects and reads the device and its entities", ClientReadsDevice),
    ("a subscribed client gets every state, then each change", ClientGetsStates),
    ("select, switch, number and button commands reach the device", CommandsReachDevice),
    ("ping is answered and a client's disconnect is acknowledged", PingAndDisconnect),
    ("a relist asks the client to disconnect", RelistAsksToDisconnect),
    ("a client with a different key is told the key is wrong", WrongKeyRejected),
    ("an unencrypted client is told encryption is required", PlaintextRefused),
};

foreach (var (name, body) in scenarios)
{
    try
    {
        await body().WaitAsync(TimeSpan.FromSeconds(20));
    }
    catch (Exception ex)
    {
        Console.WriteLine("FAIL: " + name);
        Console.WriteLine("  " + ex);
        return 1;
    }

    Console.WriteLine("PASS: " + name);
}

Console.WriteLine($"All {scenarios.Count} scenarios passed.");
return 0;

// ── Wire format ─────────────────────────────────────────────────────────

Task ProtobufRoundTrip()
{
    var bytes = new ProtoWriter()
        .UInt(1, 300)
        .Bool(2, true)
        .Fixed32(3, 0xDEADBEEF)
        .String(4, "Écran télé")
        .Strings(5, ["a", "b"])
        .UInt(6, 0)
        .ToArray();
    var fields = ProtoFields.Parse(bytes);

    Check(fields.Number(1) == 300, "a multi-byte varint");
    Check(fields.Bool(2), "a bool");
    Check(fields.Fixed32(3) == 0xDEADBEEF, "a fixed32");
    Check(fields.String(4) == "Écran télé", "a UTF-8 string");
    Check(fields.String(5) == "b", "the last value of a repeated field");
    Check(fields.Number(6) == 0 && fields.String(7) == "", "absent fields read as defaults");
    return Task.CompletedTask;
}

Task ProtobufUnknownAndTruncated()
{
    // Field 9 as fixed64 and field 10 as a long string are not asked for, and must not stop field 1 being read.
    var bytes = new byte[] { 0x49, 1, 2, 3, 4, 5, 6, 7, 8, 0x52, 3, (byte)'a', (byte)'b', (byte)'c', 0x08, 0x2A };
    Check(ProtoFields.Parse(bytes).Number(1) == 42, "known fields after unknown ones are read");

    bool threw = false;
    try
    {
        ProtoFields.Parse([0x22, 10, (byte)'x']);
    }
    catch (InvalidDataException)
    {
        threw = true;
    }

    Check(threw, "a string longer than the message is refused");
    return Task.CompletedTask;
}

Task ProtobufFloat()
{
    var fields = ProtoFields.Parse(new ProtoWriter().Float(1, 37.5f).Float(2, -1.25f).Float(3, 0).ToArray());
    Check(fields.Float(1) == 37.5f && fields.Float(2) == -1.25f, "floats read back exactly");
    Check(fields.Float(3) == 0, "zero is omitted and reads back as zero");
    return Task.CompletedTask;
}

// ── Identity and entity lists ───────────────────────────────────────────

Task NodeNames()
{
    var identity = EspHomeIdentity.For("chatmixr", "Ryan's Gaming_PC", "02abcdef0123", "ChatMixr", "Dynamic Solutions", "1.4.0");
    Check(identity.Name == "chatmixr-ryan-s-gaming-pc", "the PC's name in host-name form follows the prefix: " + identity.Name);
    Check(identity.FriendlyName == "ChatMixr" && identity.Model == "ChatMixr", "the product names the device and its model");
    Check(identity.ProjectName == "Dynamic Solutions.ChatMixr", "the project name is manufacturer.product");

    var longName = EspHomeIdentity.For("displayswitchr", "A-VERY-LONG-COMPUTER-NAME-HERE", "02abcdef0123", "X", "Y", "1");
    Check(longName.Name.Length <= EspHomeIdentity.MaxNameLength, "a long name is cut to 31 characters");
    Check(!longName.Name.EndsWith('-'), "a cut name never ends in a hyphen: " + longName.Name);
    return Task.CompletedTask;
}

Task EntityListsCompare()
{
    var a = EntityList.From([new EspHomeSelect(1, "device", "Device", "", ["Headset", "Speakers"])]);
    var same = EntityList.From([new EspHomeSelect(1, "device", "Device", "", new List<string> { "Headset", "Speakers" })]);
    var renamed = EntityList.From([new EspHomeSelect(1, "device", "Device", "", ["Headset", "TV"])]);
    var more = EntityList.From([new EspHomeSelect(1, "device", "Device", "", ["Headset", "Speakers"]), new EspHomeSwitch(2, "voice_chat", "Voice chat", "")]);

    Check(a.SameAs(same), "equal options in a different list instance are the same");
    Check(!a.SameAs(renamed), "a changed option is a change");
    Check(!a.SameAs(more) && !more.SameAs(a), "an added entity is a change");
    Check(EntityList.Empty.SameAs(EntityList.From([])), "two empty lists are the same");
    return Task.CompletedTask;
}

Task PortOrder()
{
    Check(EspHomeServer.PortsToTry(0, 6722).SequenceEqual([6722, 0]), "first start: preferred, then any");
    Check(EspHomeServer.PortsToTry(51234, 6722).SequenceEqual([51234, 6722, 0]), "after a fallback: saved, preferred, then any");
    Check(EspHomeServer.PortsToTry(6722, 6722).SequenceEqual([6722, 0]), "saved and preferred the same: tried once");
    return Task.CompletedTask;
}

Task PortTaken()
{
    using var first = new FakeDevice();
    using var second = new EspHomeServer(first, first.Key, first.Server.Port, "Test 1.0");
    bool refused = false;
    try
    {
        second.Start();
    }
    catch (SocketException ex)
    {
        refused = ex.SocketErrorCode == SocketError.AddressAlreadyInUse;
    }

    Check(refused, "a second server on the same port is refused with AddressAlreadyInUse");

    using var any = new EspHomeServer(first, first.Key, 0, "Test 1.0");
    any.Start();
    Check(any.Port > 0 && any.Port != first.Server.Port, "port 0 listens on a free port and reports it");
    return Task.CompletedTask;
}

Task ListedSelectStates()
{
    var listed = EntityList.From([
        new EspHomeSelect(1, "setup", "Setup", "", ["Desk", "TV"]),
        new EspHomeSwitch(2, "auto_switch", "Auto-switch", ""),
    ]);

    Check(listed.Shows(new EspHomeSelectState(1, "TV")), "a listed option is shown");
    Check(!listed.Shows(new EspHomeSelectState(1, "Couch")), "an option the list doesn't have yet (a rename before the relist) is held back");
    Check(listed.Shows(new EspHomeSelectState(1, null)), "no option is shown, as unknown");
    Check(listed.Shows(new EspHomeSwitchState(2, false)), "other entity types are always shown");
    Check(listed.Shows(new EspHomeSelectState(9, "Anything")), "a state for an entity not in the list is passed through");
    return Task.CompletedTask;
}

// ── Noise handshake ─────────────────────────────────────────────────────

Task HandshakeSameKey()
{
    var key = RandomNumberGenerator.GetBytes(32);
    byte[] prologue = [.. "NoiseAPIInit"u8, 0, 0];
    using var client = new NoiseHandshake(key, prologue);
    using var server = new NoiseHandshake(key, prologue);

    server.ReadMessageA(client.WriteMessageA());
    client.ReadMessageB(server.WriteMessageB());
    var (clientSend, clientReceive) = client.Split();
    var (serverReceive, serverSend) = server.Split();

    var message = Encoding.UTF8.GetBytes("hello");
    Check(serverReceive.Decrypt(clientSend.Encrypt(message)).SequenceEqual(message), "client to server decrypts");
    Check(clientReceive.Decrypt(serverSend.Encrypt(message)).SequenceEqual(message), "server to client decrypts");
    Check(serverReceive.Decrypt(clientSend.Encrypt(message)).SequenceEqual(message), "the counters advance together");
    return Task.CompletedTask;
}

Task HandshakeWrongKey()
{
    byte[] prologue = [.. "NoiseAPIInit"u8, 0, 0];
    using var client = new NoiseHandshake(RandomNumberGenerator.GetBytes(32), prologue);
    using var server = new NoiseHandshake(RandomNumberGenerator.GetBytes(32), prologue);

    bool threw = false;
    try
    {
        server.ReadMessageA(client.WriteMessageA());
    }
    catch (CryptographicException)
    {
        threw = true;
    }

    Check(threw, "message A does not authenticate");
    return Task.CompletedTask;
}

// ── Server ──────────────────────────────────────────────────────────────

async Task ClientReadsDevice()
{
    using var device = new FakeDevice();
    await using var client = await TestClient.ConnectAsync(device.Server.Port, device.Key);

    Check(client.ServerName == device.Identity.Name, "the server hello names the device");
    Check(client.ServerMac == device.Identity.MacHex, "the server hello carries the device id");

    await client.SendAsync(ApiMessages.HelloRequest, new ProtoWriter().String(1, "test").UInt(2, 1).UInt(3, 13).ToArray());
    var hello = await client.ExpectAsync(ApiMessages.HelloResponse);
    Check(hello.Number(1) == 1 && hello.Number(2) == 13, "the hello reports API 1.13");
    Check(hello.String(4) == device.Identity.Name, "the hello names the device");

    await client.SendAsync(ApiMessages.DeviceInfoRequest);
    var info = await client.ExpectAsync(ApiMessages.DeviceInfoResponse);
    Check(info.String(3) == "02:AB:CD:EF:01:23", "the device info carries the id in colon form");
    Check(info.String(8).Contains('.'), "the project name has the dot Home Assistant splits on");
    Check(info.String(12) == "Test maker" && info.String(13) == "Test PC", "manufacturer and friendly name are sent");
    Check(info.Bool(19), "encryption is reported as supported");

    await client.SendAsync(ApiMessages.ListEntitiesRequest);
    var select = await client.ExpectAsync(ApiMessages.ListEntitiesSelectResponse);
    Check(select.Fixed32(2) == FakeDevice.SetupKey && select.String(3) == "Setup", "the select is listed with its key and name");
    var toggle = await client.ExpectAsync(ApiMessages.ListEntitiesSwitchResponse);
    Check(toggle.Fixed32(2) == FakeDevice.AutoKey, "the switch is listed");
    var sensor = await client.ExpectAsync(ApiMessages.ListEntitiesBinarySensorResponse);
    Check(sensor.Fixed32(2) == FakeDevice.SwitchingKey && sensor.String(5) == "running", "the binary sensor is listed with its class");
    var number = await client.ExpectAsync(ApiMessages.ListEntitiesNumberResponse);
    Check(number.Fixed32(2) == FakeDevice.MixKey && number.String(3) == "Mix", "the number is listed with its key and name");
    Check(number.Float(6) == 0 && number.Float(7) == 100 && number.Float(8) == 1, "the number's range and step are sent");
    Check(number.String(11) == "%" && number.Number(12) == ApiMessages.NumberModeSlider, "the number's unit and slider mode are sent");
    var button = await client.ExpectAsync(ApiMessages.ListEntitiesButtonResponse);
    Check(button.Fixed32(2) == FakeDevice.ShutDownKey && button.String(8) == "restart", "the button is listed with its class");
    var cpu = await client.ExpectAsync(ApiMessages.ListEntitiesSensorResponse);
    Check(cpu.Fixed32(2) == FakeDevice.CpuKey && cpu.String(6) == "%", "the sensor is listed with its unit");
    Check(cpu.Number(7) == 1 && cpu.Number(10) == (ulong)EspHomeStateClass.Measurement, "the sensor's decimals and state class are sent");
    await client.ExpectAsync(ApiMessages.ListEntitiesDoneResponse);
}

async Task ClientGetsStates()
{
    using var device = new FakeDevice();
    await using var client = await TestClient.ConnectAsync(device.Server.Port, device.Key);

    await client.SendAsync(ApiMessages.SubscribeStatesRequest);
    var setup = await client.ExpectAsync(ApiMessages.SelectStateResponse);
    Check(setup.String(2) == "Desk" && !setup.Bool(3), "the select's state is the current option");
    var auto = await client.ExpectAsync(ApiMessages.SwitchStateResponse);
    Check(auto.Bool(2), "the switch's state is sent");
    var switching = await client.ExpectAsync(ApiMessages.BinarySensorStateResponse);
    Check(!switching.Bool(2), "the binary sensor's state is sent");
    var mix = await client.ExpectAsync(ApiMessages.NumberStateResponse);
    Check(mix.Float(2) == 50 && !mix.Bool(3), "the number's state is sent");
    var cpu = await client.ExpectAsync(ApiMessages.SensorStateResponse);
    Check(cpu.Float(2) == 12.5f && !cpu.Bool(3), "the sensor's state is sent");

    device.Server.Publish(new EspHomeSelectState(FakeDevice.SetupKey, "TV"));
    var changed = await client.ExpectAsync(ApiMessages.SelectStateResponse);
    Check(changed.String(2) == "TV", "a change is pushed");

    device.Server.Publish(new EspHomeSelectState(FakeDevice.SetupKey, null));
    var missing = await client.ExpectAsync(ApiMessages.SelectStateResponse);
    Check(missing.Bool(3), "no option is sent as a missing state");

    device.Server.Publish(new EspHomeNumberState(FakeDevice.MixKey, null));
    var noMix = await client.ExpectAsync(ApiMessages.NumberStateResponse);
    Check(noMix.Bool(3), "no number is sent as a missing state");

    device.Server.Publish(new EspHomeSensorState(FakeDevice.CpuKey, null));
    var noCpu = await client.ExpectAsync(ApiMessages.SensorStateResponse);
    Check(noCpu.Bool(3), "no reading is sent as a missing state");
}

async Task CommandsReachDevice()
{
    using var device = new FakeDevice();
    await using var client = await TestClient.ConnectAsync(device.Server.Port, device.Key);

    await client.SendAsync(ApiMessages.SelectCommandRequest, new ProtoWriter().Fixed32(1, FakeDevice.SetupKey).String(2, "TV").ToArray());
    await client.SendAsync(ApiMessages.SwitchCommandRequest, new ProtoWriter().Fixed32(1, FakeDevice.AutoKey).Bool(2, false).ToArray());
    await client.SendAsync(ApiMessages.NumberCommandRequest, new ProtoWriter().Fixed32(1, FakeDevice.MixKey).Float(2, 73).ToArray());
    await client.SendAsync(ApiMessages.ButtonCommandRequest, new ProtoWriter().Fixed32(1, FakeDevice.ShutDownKey).ToArray());
    // A ping round trip proves the commands before it were handled.
    await client.SendAsync(ApiMessages.PingRequest);
    await client.ExpectAsync(ApiMessages.PingResponse);

    Check(device.Commands.SequenceEqual(["select 1 TV", "switch 2 False", "number 4 73", "press 5"]), "every command arrived in order: " + string.Join(", ", device.Commands));
}

async Task PingAndDisconnect()
{
    using var device = new FakeDevice();
    await using var client = await TestClient.ConnectAsync(device.Server.Port, device.Key);
    await WaitUntil(() => device.Server.ConnectedClients == 1, "the client counts as connected");

    await client.SendAsync(ApiMessages.PingRequest);
    await client.ExpectAsync(ApiMessages.PingResponse);

    await client.SendAsync(ApiMessages.DisconnectRequest);
    await client.ExpectAsync(ApiMessages.DisconnectResponse);
    Check(await client.ReadAsync() == null, "the server closes after acknowledging");
    await WaitUntil(() => device.Server.ConnectedClients == 0, "the client no longer counts as connected");
}

async Task RelistAsksToDisconnect()
{
    using var device = new FakeDevice();
    await using var client = await TestClient.ConnectAsync(device.Server.Port, device.Key);
    await WaitUntil(() => device.Server.ConnectedClients == 1, "the client counts as connected");

    device.Server.Relist();
    await client.ExpectAsync(ApiMessages.DisconnectRequest);
    await client.SendAsync(ApiMessages.DisconnectResponse);
    Check(await client.ReadAsync() == null, "the server closes once the client acknowledges");
}

async Task WrongKeyRejected()
{
    using var device = new FakeDevice();
    bool threw = false;
    try
    {
        await using var client = await TestClient.ConnectAsync(device.Server.Port, RandomNumberGenerator.GetBytes(32));
    }
    catch (HandshakeRejectedException ex)
    {
        threw = ex.Reason == "Handshake MAC failure";
    }

    Check(threw, "the reject carries the exact text Home Assistant treats as a wrong key");
}

async Task PlaintextRefused()
{
    using var device = new FakeDevice();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync("127.0.0.1", device.Server.Port);
    var stream = tcp.GetStream();
    // A plaintext HelloRequest: preamble 0x00, length 0, type 1.
    await stream.WriteAsync(new byte[] { 0x00, 0x00, 0x01 });
    var reply = new byte[3];
    await stream.ReadExactlyAsync(reply);
    Check(reply.SequenceEqual(new byte[] { 0x01, 0x00, 0x00 }), "the reply is the empty Noise frame that means encryption is required");
}

// ── Helpers ─────────────────────────────────────────────────────────────

static void Check(bool condition, string what)
{
    if (!condition)
    {
        throw new Exception("Check failed: " + what);
    }
}

static async Task WaitUntil(Func<bool> condition, string what)
{
    for (int i = 0; i < 100 && !condition(); i++)
    {
        await Task.Delay(20);
    }

    Check(condition(), what);
}
