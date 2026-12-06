namespace WinUIAppKit.EspHome;

/// <summary>An encoded message ready to send: its ESPHome message id and protobuf payload.</summary>
internal readonly record struct ApiMessage(int Id, byte[] Payload);

/// <summary>
/// The ESPHome native API messages this device speaks: ids and field numbers from ESPHome's <c>api.proto</c>
/// (aioesphomeapi 46.30.0, the version Home Assistant pinned when this was written). Every other id a client sends is
/// ignored, as ESPHome firmware does.
/// </summary>
internal static class ApiMessages
{
    // Message ids (option (id) in api.proto).
    public const int HelloRequest = 1, HelloResponse = 2;
    public const int DisconnectRequest = 5, DisconnectResponse = 6;
    public const int PingRequest = 7, PingResponse = 8;
    public const int DeviceInfoRequest = 9, DeviceInfoResponse = 10;
    public const int ListEntitiesRequest = 11;
    public const int ListEntitiesBinarySensorResponse = 12;
    public const int ListEntitiesSensorResponse = 16;
    public const int ListEntitiesSwitchResponse = 17;
    public const int ListEntitiesDoneResponse = 19;
    public const int SubscribeStatesRequest = 20;
    public const int BinarySensorStateResponse = 21;
    public const int SensorStateResponse = 25;
    public const int SwitchStateResponse = 26;
    public const int SwitchCommandRequest = 33;
    public const int ListEntitiesNumberResponse = 49;
    public const int NumberStateResponse = 50;
    public const int NumberCommandRequest = 51;
    public const int ListEntitiesSelectResponse = 52;
    public const int SelectStateResponse = 53;
    public const int SelectCommandRequest = 54;
    public const int ListEntitiesButtonResponse = 61;
    public const int ButtonCommandRequest = 62;

    /// <summary>NumberMode.NUMBER_MODE_SLIDER: Home Assistant shows the number as a slider rather than a box.</summary>
    public const uint NumberModeSlider = 2;

    /// <summary>
    /// The API version reported in the hello. 1.13 is the newest that needs no DeviceCapabilities exchange (1.15 and
    /// later make Home Assistant wait for one), and Home Assistant accepts any 1.x.
    /// </summary>
    public const uint ApiVersionMajor = 1, ApiVersionMinor = 13;

    /// <summary>
    /// The ESPHome version reported in the device info and mDNS records. This device runs no ESPHome firmware;
    /// Home Assistant only compares the version for Bluetooth proxies, but shows it, so it is a recent real release.
    /// </summary>
    public const string EsphomeVersion = "2026.10.0";

    public static ApiMessage Hello(EspHomeIdentity identity, string serverInfo) => new(HelloResponse, new ProtoWriter()
        .UInt(1, ApiVersionMajor)
        .UInt(2, ApiVersionMinor)
        .String(3, serverInfo)
        .String(4, identity.Name)
        .ToArray());

    public static ApiMessage DeviceInfo(EspHomeIdentity identity) => new(DeviceInfoResponse, new ProtoWriter()
        .String(2, identity.Name)
        .String(3, identity.MacColon)
        .String(4, EsphomeVersion)
        .String(6, identity.Model)
        .String(8, identity.ProjectName)
        .String(9, identity.ProjectVersion)
        .String(12, identity.Manufacturer)
        .String(13, identity.FriendlyName)
        .Bool(19, true)   // api_encryption_supported: this device only speaks encrypted
        .ToArray());

    /// <summary>The ListEntities…Response for one entity.</summary>
    public static ApiMessage Describe(EspHomeEntity entity) => entity switch
    {
        EspHomeSelect select => new(ListEntitiesSelectResponse, new ProtoWriter()
            .String(1, select.ObjectId)
            .Fixed32(2, select.Key)
            .String(3, select.Name)
            .String(5, select.Icon)
            .Strings(6, select.Options)
            .ToArray()),
        EspHomeSwitch toggle => new(ListEntitiesSwitchResponse, new ProtoWriter()
            .String(1, toggle.ObjectId)
            .Fixed32(2, toggle.Key)
            .String(3, toggle.Name)
            .String(5, toggle.Icon)
            .ToArray()),
        EspHomeBinarySensor sensor => new(ListEntitiesBinarySensorResponse, new ProtoWriter()
            .String(1, sensor.ObjectId)
            .Fixed32(2, sensor.Key)
            .String(3, sensor.Name)
            .String(5, sensor.DeviceClass)
            .String(8, sensor.Icon)
            .ToArray()),
        EspHomeNumber number => new(ListEntitiesNumberResponse, new ProtoWriter()
            .String(1, number.ObjectId)
            .Fixed32(2, number.Key)
            .String(3, number.Name)
            .String(5, number.Icon)
            .Float(6, number.Min)
            .Float(7, number.Max)
            .Float(8, number.Step)
            .String(11, number.Unit)
            .UInt(12, NumberModeSlider)
            .ToArray()),
        EspHomeButton button => new(ListEntitiesButtonResponse, new ProtoWriter()
            .String(1, button.ObjectId)
            .Fixed32(2, button.Key)
            .String(3, button.Name)
            .String(5, button.Icon)
            .String(8, button.DeviceClass)
            .ToArray()),
        EspHomeSensor sensor => new(ListEntitiesSensorResponse, new ProtoWriter()
            .String(1, sensor.ObjectId)
            .Fixed32(2, sensor.Key)
            .String(3, sensor.Name)
            .String(5, sensor.Icon)
            .String(6, sensor.Unit)
            .UInt(7, (ulong)Math.Max(0, sensor.Decimals))
            .String(9, sensor.DeviceClass)
            .UInt(10, (ulong)sensor.StateClass)
            .ToArray()),
        _ => throw new ArgumentException($"No ESPHome entity type for {entity.GetType().Name}.", nameof(entity)),
    };

    /// <summary>The …StateResponse for one state.</summary>
    public static ApiMessage State(EspHomeState state) => state switch
    {
        EspHomeSelectState select => new(SelectStateResponse, new ProtoWriter()
            .Fixed32(1, select.Key)
            .String(2, select.Option)
            .Bool(3, select.Option == null)   // missing_state
            .ToArray()),
        EspHomeSwitchState toggle => new(SwitchStateResponse, new ProtoWriter()
            .Fixed32(1, toggle.Key)
            .Bool(2, toggle.On)
            .ToArray()),
        EspHomeBinarySensorState sensor => new(BinarySensorStateResponse, new ProtoWriter()
            .Fixed32(1, sensor.Key)
            .Bool(2, sensor.On)
            .ToArray()),
        EspHomeNumberState number => new(NumberStateResponse, new ProtoWriter()
            .Fixed32(1, number.Key)
            .Float(2, number.Value ?? 0)
            .Bool(3, number.Value == null)   // missing_state
            .ToArray()),
        EspHomeSensorState sensor => new(SensorStateResponse, new ProtoWriter()
            .Fixed32(1, sensor.Key)
            .Float(2, sensor.Value ?? 0)
            .Bool(3, sensor.Value == null)   // missing_state
            .ToArray()),
        _ => throw new ArgumentException($"No ESPHome state type for {state.GetType().Name}.", nameof(state)),
    };

    public static ApiMessage Empty(int id) => new(id, []);
}
