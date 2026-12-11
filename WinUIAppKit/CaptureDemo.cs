using System.IO;
using System.Text.Json;

namespace WinUIAppKit;

/// <summary>
/// Capture demo: lets a development build show fake hardware for its Store screenshots, from a fixture
/// file the capture script writes, so an app that reads a headset, a monitor or a dock can be captured
/// in a test VM that has none. The app's own screens and code paths above its device layer stay real;
/// only where the device data comes from changes (synthetic data, LIST-8).
/// <para>
/// It is off unless the file <see cref="FileName"/> exists in the app's data folder, and it is never
/// on in what users install: only a package signed with the shared development certificate
/// (<see cref="DevPublisher"/>, windows-build-tools' "Shared development signing") reads the file.
/// Store packages carry the app's Store publisher, and unpackaged runs are refused too, because some
/// apps once shipped unpackaged portable builds. This is the desktop form of the shared demo-mode rule
/// (SEC-14): off by default, impossible in production.
/// </para>
/// <para>
/// The kit only finds and reads the fixture; its shape, and which fake devices replace which real
/// ones, belong to the app. Load it once at start-up and choose the app's real or fake device classes
/// from the result.
/// </para>
/// </summary>
public static class CaptureDemo
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The fixture's file name in the app's data folder.</summary>
    public const string FileName = "capture-demo.json";

    /// <summary>
    /// The publisher of every package signed with the shared development certificate. Users never
    /// receive one: Store packages carry each app's Store publisher. Change it here if that certificate
    /// is ever replaced.
    /// </summary>
    public const string DevPublisher = "CN=C21E6CEF-D0D1-4497-93F9-3718D054DA0E";

    /// <summary>
    /// True when this build may use a capture demo: a package whose publisher is
    /// <see cref="DevPublisher"/>. Unpackaged runs, every other publisher, and a package whose publisher
    /// Windows can't report are refused.
    /// </summary>
    public static bool IsAllowed
    {
        get
        {
            if (!AppEnvironment.IsPackaged)
            {
                return false;
            }
            try
            {
                return global::Windows.ApplicationModel.Package.Current.Id.Publisher == DevPublisher;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Couldn't read the package's publisher; capture demo refused");
                return false;
            }
        }
    }

    /// <summary>
    /// Read the capture demo fixture, if this build allows one and the capture script wrote one.
    /// </summary>
    /// <typeparam name="T">The app's own fixture shape, read case-insensitively from JSON.</typeparam>
    /// <param name="dataFolderName">The app's data folder name, as for <see cref="AppEnvironment.DataDirectory"/>.</param>
    /// <param name="fixture">The fixture when this returns true; otherwise default.</param>
    /// <returns>
    /// True when the demo is on. False when there is no file (the usual case, logged at Debug), the build
    /// refuses demos (logged as a warning when a file is present, since that means a fixture reached a
    /// user's install), or the file doesn't parse (logged as an error; the app then uses its real devices).
    /// </returns>
    public static bool TryLoad<T>(string dataFolderName, out T? fixture)
        where T : class
    {
        fixture = null;
        string path = Path.Combine(AppEnvironment.DataDirectory(dataFolderName), FileName);
        if (!File.Exists(path))
        {
            Logger.Debug("No capture demo fixture at {Path}", path);
            return false;
        }
        if (!IsAllowed)
        {
            Logger.Warn("Ignored the capture demo fixture at {Path}: this build is not signed with the shared development certificate", path);
            return false;
        }

        try
        {
            fixture = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Couldn't read the capture demo fixture at {Path}; using the real devices", path);
            return false;
        }
        if (fixture is null)
        {
            Logger.Error("The capture demo fixture at {Path} is empty; using the real devices", path);
            return false;
        }

        Logger.Warn("Capture demo is on: devices come from {Path}, not from Windows", path);
        return true;
    }
}
