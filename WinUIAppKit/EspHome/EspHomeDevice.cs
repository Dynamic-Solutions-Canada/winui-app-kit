namespace WinUIAppKit.EspHome;

/// <summary>
/// What the device tells Home Assistant about itself, in the hello, the device info and the mDNS records.
/// </summary>
/// <param name="Name">Host-name style node name, at most 31 characters (lower case, digits and hyphens). Also the mDNS instance name.</param>
/// <param name="FriendlyName">The device name Home Assistant shows.</param>
/// <param name="MacHex">The device id as 12 lower-case hex digits. Home Assistant keys the device on it: it must never change.</param>
/// <param name="Manufacturer">Shown in Home Assistant's device card (at most 20 characters).</param>
/// <param name="Model">Shown in Home Assistant's device card.</param>
/// <param name="ProjectName">"author.project": Home Assistant splits it on the dot, so it must contain one.</param>
/// <param name="ProjectVersion">The app's version.</param>
internal sealed record EspHomeIdentity(
    string Name,
    string FriendlyName,
    string MacHex,
    string Manufacturer,
    string Model,
    string ProjectName,
    string ProjectVersion)
{
    /// <summary>The device id as Home Assistant's device info expects it: "AA:BB:CC:DD:EE:FF".</summary>
    public string MacColon => string.Join(":", Enumerable.Range(0, 6).Select(i => MacHex.Substring(i * 2, 2))).ToUpperInvariant();

    /// <summary>The longest node name ESPHome allows.</summary>
    public const int MaxNameLength = 31;

    /// <summary>
    /// An app's identity on this PC. The node name is <paramref name="nodePrefix"/>, a hyphen and the PC's name in
    /// host-name form, cut to <see cref="MaxNameLength"/>. The friendly name is the product name alone: Home
    /// Assistant's discovery card already adds the PC's host name (from the advertisement) in brackets, so naming the
    /// PC here too shows it twice. Home Assistant shows the project name's two parts as the manufacturer and model.
    /// </summary>
    /// <param name="nodePrefix">Lower-case letters, digits and hyphens, for example "chatmixr".</param>
    /// <param name="machineName">The PC's name, <see cref="Environment.MachineName"/>.</param>
    /// <param name="deviceId">The pairing's device id (12 lower-case hex digits).</param>
    /// <param name="productName">The app's name, for example "ChatMixr".</param>
    /// <param name="manufacturer">The publisher, for example "Dynamic Solutions" (at most 20 characters).</param>
    /// <param name="version">The app's version.</param>
    public static EspHomeIdentity For(string nodePrefix, string machineName, string deviceId, string productName, string manufacturer, string version)
    {
        var host = new System.Text.StringBuilder();
        foreach (char c in machineName.ToLowerInvariant())
        {
            host.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        }

        string name = (nodePrefix + "-" + host).TrimEnd('-');
        if (name.Length > MaxNameLength)
        {
            name = name[..MaxNameLength].TrimEnd('-');
        }

        return new EspHomeIdentity(
            Name: name,
            FriendlyName: productName,
            MacHex: deviceId,
            Manufacturer: manufacturer,
            Model: productName,
            ProjectName: manufacturer + "." + productName,
            ProjectVersion: version);
    }
}

/// <summary>
/// One entity as Home Assistant lists it. <paramref name="Key"/> identifies it in states and commands and must stay
/// the same for the life of the entity; <paramref name="Name"/> must be unique per entity type, because Home Assistant
/// builds the entity's unique id from it. Names are fixed and never translated: a language change would otherwise
/// turn them into new entities.
/// </summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id, for example "voice_chat".</param>
/// <param name="Name">The name Home Assistant shows and builds the entity id from.</param>
/// <param name="Icon">A Material Design Icons name, for example "mdi:headset", or empty.</param>
public abstract record EspHomeEntity(uint Key, string ObjectId, string Name, string Icon);

/// <summary>A drop-down whose options Home Assistant lists in order; a pick arrives as a select command.</summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id.</param>
/// <param name="Name">The name Home Assistant shows.</param>
/// <param name="Icon">A Material Design Icons name, or empty.</param>
/// <param name="Options">The options, distinct, in the order Home Assistant lists them.</param>
public sealed record EspHomeSelect(uint Key, string ObjectId, string Name, string Icon, IReadOnlyList<string> Options)
    : EspHomeEntity(Key, ObjectId, Name, Icon);

/// <summary>An on/off toggle; a change arrives as a switch command.</summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id.</param>
/// <param name="Name">The name Home Assistant shows.</param>
/// <param name="Icon">A Material Design Icons name, or empty.</param>
public sealed record EspHomeSwitch(uint Key, string ObjectId, string Name, string Icon)
    : EspHomeEntity(Key, ObjectId, Name, Icon);

/// <summary>A read-only on/off sensor.</summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id.</param>
/// <param name="Name">The name Home Assistant shows.</param>
/// <param name="Icon">A Material Design Icons name, or empty.</param>
/// <param name="DeviceClass">A Home Assistant binary sensor class, for example "running", or empty.</param>
public sealed record EspHomeBinarySensor(uint Key, string ObjectId, string Name, string Icon, string DeviceClass)
    : EspHomeEntity(Key, ObjectId, Name, Icon);

/// <summary>
/// A number Home Assistant shows as a slider; a change arrives as a number command. Home Assistant sends any value
/// in range on its step, but the receiver still clamps and rounds what it gets.
/// </summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id.</param>
/// <param name="Name">The name Home Assistant shows.</param>
/// <param name="Icon">A Material Design Icons name, or empty.</param>
/// <param name="Min">The lowest value.</param>
/// <param name="Max">The highest value.</param>
/// <param name="Step">The slider's step.</param>
/// <param name="Unit">The unit Home Assistant shows after the value, for example "%", or empty.</param>
public sealed record EspHomeNumber(uint Key, string ObjectId, string Name, string Icon, float Min, float Max, float Step, string Unit)
    : EspHomeEntity(Key, ObjectId, Name, Icon);

/// <summary>A button with no state; a press arrives as a button command.</summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id.</param>
/// <param name="Name">The name Home Assistant shows.</param>
/// <param name="Icon">A Material Design Icons name, or empty.</param>
/// <param name="DeviceClass">A Home Assistant button class, for example "restart", or empty.</param>
public sealed record EspHomeButton(uint Key, string ObjectId, string Name, string Icon, string DeviceClass)
    : EspHomeEntity(Key, ObjectId, Name, Icon);

/// <summary>How Home Assistant records a sensor's history (ESPHome's SensorStateClass).</summary>
public enum EspHomeStateClass
{
    /// <summary>No long-term statistics.</summary>
    None = 0,

    /// <summary>A value measured now, such as a temperature or a percentage.</summary>
    Measurement = 1,

    /// <summary>A total that only grows, such as energy used.</summary>
    TotalIncreasing = 2,

    /// <summary>A total that can go up and down.</summary>
    Total = 3,
}

/// <summary>A read-only numeric sensor.</summary>
/// <param name="Key">The entity's permanent key.</param>
/// <param name="ObjectId">A lower-case, underscore-separated id.</param>
/// <param name="Name">The name Home Assistant shows.</param>
/// <param name="Icon">A Material Design Icons name, or empty.</param>
/// <param name="Unit">The unit of measurement, for example "%" or "MiB", or empty.</param>
/// <param name="Decimals">How many decimals Home Assistant shows.</param>
/// <param name="DeviceClass">A Home Assistant sensor class, for example "data_size", or empty.</param>
/// <param name="StateClass">How Home Assistant records its history.</param>
public sealed record EspHomeSensor(uint Key, string ObjectId, string Name, string Icon, string Unit, int Decimals, string DeviceClass, EspHomeStateClass StateClass)
    : EspHomeEntity(Key, ObjectId, Name, Icon);

/// <summary>An entity's current value, pushed to Home Assistant when it subscribes and whenever it changes.</summary>
/// <param name="Key">The entity it belongs to.</param>
public abstract record EspHomeState(uint Key);

/// <summary>A select's chosen option.</summary>
/// <param name="Key">The select's key.</param>
/// <param name="Option">The selected option, or null when there is none (Home Assistant then shows "unknown").</param>
public sealed record EspHomeSelectState(uint Key, string? Option) : EspHomeState(Key);

/// <summary>A switch's position.</summary>
/// <param name="Key">The switch's key.</param>
/// <param name="On">True when on.</param>
public sealed record EspHomeSwitchState(uint Key, bool On) : EspHomeState(Key);

/// <summary>A binary sensor's reading.</summary>
/// <param name="Key">The sensor's key.</param>
/// <param name="On">True when on.</param>
public sealed record EspHomeBinarySensorState(uint Key, bool On) : EspHomeState(Key);

/// <summary>A number's value.</summary>
/// <param name="Key">The number's key.</param>
/// <param name="Value">The value, or null when there is none yet (Home Assistant then shows "unknown").</param>
public sealed record EspHomeNumberState(uint Key, float? Value) : EspHomeState(Key);

/// <summary>A sensor's reading.</summary>
/// <param name="Key">The sensor's key.</param>
/// <param name="Value">The reading, or null when there is none yet (Home Assistant then shows "unknown").</param>
public sealed record EspHomeSensorState(uint Key, float? Value) : EspHomeState(Key);

/// <summary>
/// The device the server presents. The server calls these from its connection threads, so implementations return
/// snapshots that are safe to read from any thread, and hand commands to their own thread themselves.
/// </summary>
internal interface IEspHomeDevice
{
    EspHomeIdentity Identity { get; }

    /// <summary>The entities, read when a client connects. Changing them needs <see cref="EspHomeServer.Relist"/>.</summary>
    IReadOnlyList<EspHomeEntity> Entities { get; }

    /// <summary>Every entity's current state, sent when a client subscribes.</summary>
    IReadOnlyList<EspHomeState> States { get; }

    /// <summary>Home Assistant picked <paramref name="option"/> in select <paramref name="key"/>.</summary>
    void Select(uint key, string option);

    /// <summary>Home Assistant turned switch <paramref name="key"/> on or off.</summary>
    void SetSwitch(uint key, bool on);

    /// <summary>Home Assistant set number <paramref name="key"/> to <paramref name="value"/>.</summary>
    void SetNumber(uint key, float value);

    /// <summary>Home Assistant pressed button <paramref name="key"/>.</summary>
    void Press(uint key);
}
