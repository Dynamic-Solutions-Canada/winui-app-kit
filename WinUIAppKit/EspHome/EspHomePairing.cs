using System.Security.Cryptography;
using WinUIAppKit.Settings;

namespace WinUIAppKit.EspHome;

/// <summary>
/// What pairs this PC with Home Assistant: the encryption key the user pastes into Home Assistant, and the device id
/// Home Assistant knows this PC by. Kept in the app's <see cref="ProtectedStore"/> (SEC-1), never in its settings file:
/// the key is a credential, and the device id must survive "Reset settings" and must not be cloned when a settings
/// file is copied to another PC, because Home Assistant stops reconnecting to a device whose id changes.
/// </summary>
internal sealed class EspHomePairing
{
    static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>The stored form. Serialized as JSON inside the protected file.</summary>
    public sealed class Stored
    {
        /// <summary>The 32-byte key, base64, exactly as Home Assistant asks for it.</summary>
        public string Key { get; set; } = "";

        /// <summary>12 lower-case hex digits: a locally administered MAC-style id, made once per PC.</summary>
        public string DeviceId { get; set; } = "";

        /// <summary>The port last listened on, so Home Assistant finds the device where it was; 0 before the first start.</summary>
        public int Port { get; set; }
    }

    readonly ProtectedStore _store;
    readonly string _storeName;

    EspHomePairing(ProtectedStore store, string storeName, Stored stored)
    {
        _store = store;
        _storeName = storeName;
        Key = stored.Key;
        DeviceId = stored.DeviceId;
        Port = stored.Port;
    }

    /// <summary>The encryption key, base64, for the user to paste into Home Assistant.</summary>
    public string Key { get; }

    /// <summary>The device id Home Assistant keys this PC on (12 lower-case hex digits).</summary>
    public string DeviceId { get; }

    /// <summary>The port last listened on, or 0 when the device has never started.</summary>
    public int Port { get; }

    /// <summary>The key's 32 bytes.</summary>
    public byte[] KeyBytes => Convert.FromBase64String(Key);

    /// <summary>
    /// The stored pairing, or a new one made and stored now. An unreadable file (another Windows user, a restored
    /// profile) is replaced, which means Home Assistant sees a new device; that is logged.
    /// </summary>
    /// <param name="store">The app's protected store. Its folder, file pattern and entropy are permanent once shipped.</param>
    /// <param name="storeName">The name the pairing is kept under in <paramref name="store"/>; permanent once shipped.</param>
    public static EspHomePairing LoadOrCreate(ProtectedStore store, string storeName)
    {
        var stored = store.Load<Stored>(storeName);
        if (stored != null && IsValid(stored))
        {
            return new EspHomePairing(store, storeName, stored);
        }

        if (store.Exists(storeName))
        {
            Logger.Warn("The Home Assistant pairing couldn't be read; making a new one (Home Assistant will see a new device)");
        }

        stored = new Stored { Key = NewKey(), DeviceId = NewDeviceId() };
        store.Save(storeName, stored);
        Logger.Info("Made a new Home Assistant pairing");
        return new EspHomePairing(store, storeName, stored);
    }

    /// <summary>
    /// A new encryption key for the same device: Home Assistant then asks for the new key, and keeps the device and
    /// its entities. Used when the user thinks the old key got out.
    /// </summary>
    public EspHomePairing WithNewKey()
    {
        var stored = new Stored { Key = NewKey(), DeviceId = DeviceId, Port = Port };
        _store.Save(_storeName, stored);
        Logger.Info("Made a new Home Assistant encryption key");
        return new EspHomePairing(_store, _storeName, stored);
    }

    /// <summary>The same pairing, now on <paramref name="port"/>, saved so the next start tries it first.</summary>
    public EspHomePairing WithPort(int port)
    {
        if (port == Port)
        {
            return this;
        }

        var stored = new Stored { Key = Key, DeviceId = DeviceId, Port = port };
        _store.Save(_storeName, stored);
        return new EspHomePairing(_store, _storeName, stored);
    }

    static bool IsValid(Stored stored)
    {
        try
        {
            return Convert.FromBase64String(stored.Key).Length == 32
                && stored.DeviceId.Length == 12
                && stored.DeviceId.All(Uri.IsHexDigit);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// Six random bytes with the "locally administered, unicast" bits set (0x02 in the first byte), so the id can
    /// never equal a real network adapter's address.
    /// </summary>
    static string NewDeviceId()
    {
        var bytes = RandomNumberGenerator.GetBytes(6);
        bytes[0] = (byte)((bytes[0] & 0xFC) | 0x02);
        return Convert.ToHexStringLower(bytes);
    }
}
