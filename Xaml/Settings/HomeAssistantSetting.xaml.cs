using System.Net.NetworkInformation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIAppKit.EspHome;
using WinUIAppKit.Localization;
using WinUIAppKit.Windowing;

namespace WinUIAppKit.Controls;

/// <summary>
/// The shared Home Assistant row for a Settings page. Set <see cref="Host"/>, <see cref="Window"/>,
/// <see cref="Header"/> and <see cref="IsOn"/> before it loads, and save <see cref="EnabledChanged"/>'s value in the
/// app's settings. Turning the switch on or off applies at once (<see cref="EspHomeHost.SetEnabled"/>). While on, the
/// row shows where the connection stands, the port (for a user adding the device by hand), the key with Copy key
/// and New key (which asks first), and a warning while Windows treats a network Home Assistant could use as public.
/// </summary>
public sealed partial class HomeAssistantSetting : UserControl
{
    /// <summary>The Public networks found by the last check; the warning shows while there are any.</summary>
    private IReadOnlyList<PublicNetwork> _publicNetworks = [];

    /// <summary>The window watched so the network check reruns when the user comes back from Windows Settings.</summary>
    private Window? _watched;

    private bool _updating = true;

    /// <summary>Create the row. It reads <see cref="Host"/> when it loads.</summary>
    public HomeAssistantSetting()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    /// <summary>The app's Home Assistant host, the one its exit steps dispose.</summary>
    public EspHomeHost? Host { get; set; }

    /// <summary>The settings window, which the New key question is shown on.</summary>
    public Window? Window { get; set; }

    /// <summary>
    /// The switch's label, in the app's words ("Let Home Assistant control ChatMixr"). Read when the row loads and on
    /// every language change, so pass <c>() =&gt; UiText.Get("...")</c>.
    /// </summary>
    public Func<string>? Header { get; set; }

    /// <summary>The app's saved setting, shown when the row loads.</summary>
    public bool IsOn { get; set; }

    /// <summary>Raised when the user turns the switch on or off, after the host has applied it, so the app can save it.</summary>
    public event Action<bool>? EnabledChanged;

    private EspHomeHost HostOrThrow() =>
        Host ?? throw new InvalidOperationException("Set HomeAssistantSetting.Host before the control loads.");

    /// <summary>Show the saved state and start following the host, the language and the networks.</summary>
    private void Attach()
    {
        _updating = true;
        Switch.IsOn = IsOn;
        _updating = false;

        HostOrThrow().StatusChanged += Show;
        UiText.Changed += Show;

        // A network's category changes in Windows Settings with no event the app can cheaply watch, so check again
        // whenever the user comes back to this window, and when the PC's networks change.
        _watched = Window;
        if (_watched != null)
        {
            _watched.Activated += Window_Activated;
        }

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        Show();
        _ = CheckNetworksAsync();
    }

    private void Detach()
    {
        if (Host != null)
        {
            Host.StatusChanged -= Show;
        }

        UiText.Changed -= Show;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        if (_watched != null)
        {
            _watched.Activated -= Window_Activated;
            _watched = null;
        }
    }

    private void Switch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updating)
        {
            return;
        }

        IsOn = Switch.IsOn;
        HostOrThrow().SetEnabled(IsOn);
        EnabledChanged?.Invoke(IsOn);
        Show();
        _ = CheckNetworksAsync();
    }

    /// <summary>Shows the label, and while on, the status, the port and the key. Built in code, so a language change re-runs it.</summary>
    private void Show()
    {
        var host = HostOrThrow();
        Switch.Header = Header?.Invoke() ?? "";
        Details.Visibility = IsOn ? Visibility.Visible : Visibility.Collapsed;
        ShowPublicNetworks();

        KeyBox.Text = host.Key;
        ShowStatus(host.Status);

        bool listening = host.Status is EspHomeStatus.Waiting or EspHomeStatus.Connected;
        PortText.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
        PortText.Text = UiText.Format("kit.home-assistant.port", ("port", host.Port));
    }

    /// <summary>
    /// Shows where the connection stands as a status line: a green check once Home Assistant is connected, a grey
    /// clock while waiting for it, and a red cross when the connection couldn't start, each with its headline and,
    /// where there is something to do, a detail saying what.
    /// </summary>
    /// <param name="status">The host's status; Off never shows, because the details are hidden then.</param>
    private void ShowStatus(EspHomeStatus status)
    {
        var (glyphStyle, headline, detail) = status switch
        {
            EspHomeStatus.Connected => ("StatusGlyphSuccessStyle", "kit.home-assistant.connected", null),
            EspHomeStatus.Failed => ("StatusGlyphErrorStyle", "kit.home-assistant.failed", "kit.home-assistant.failed-detail"),
            _ => ("StatusGlyphPendingStyle", "kit.home-assistant.waiting", "kit.home-assistant.waiting-detail"),
        };

        StatusGlyph.Style = (Style)Application.Current.Resources[glyphStyle];
        StatusText.Text = UiText.Get(headline);
        StatusDetail.Text = detail == null ? "" : UiText.Get(detail);
        StatusDetail.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Warns while the row is on and a network Home Assistant could use is Public: the package's firewall rule opens
    /// the port on Private and Domain networks only, so Home Assistant may discover the PC there but can't connect.
    /// </summary>
    private void ShowPublicNetworks()
    {
        bool show = IsOn && _publicNetworks.Count > 0;
        PublicNetworkBar.IsOpen = show;
        if (show)
        {
            PublicNetworkBar.Title = UiText.Get("kit.home-assistant.public-title");
            PublicNetworkBar.Message = UiText.Format(
                "kit.home-assistant.public-message",
                ("networks", string.Join(", ", _publicNetworks.Select(n => n.Name))));
        }
    }

    /// <summary>Asks Windows which networks are Public (blocking COM calls, so off the UI thread), then updates the warning.</summary>
    private async Task CheckNetworksAsync()
    {
        if (!IsOn)
        {
            _publicNetworks = [];
            ShowPublicNetworks();
            return;
        }

        _publicNetworks = await Task.Run(PublicNetworks.Find);
        ShowPublicNetworks();
    }

    private void Window_Activated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState != WindowActivationState.Deactivated)
        {
            _ = CheckNetworksAsync();
        }
    }

    /// <summary>Raised on a network thread; the check runs from the UI thread.</summary>
    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() => _ = CheckNetworksAsync());

    /// <summary>Opens the Windows Settings page (Wi-Fi or Ethernet) where the first Public network can be made Private.</summary>
    private async void OpenNetworkSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_publicNetworks.FirstOrDefault() is { } network)
        {
            await global::Windows.System.Launcher.LaunchUriAsync(network.SettingsPage);
        }
    }

    private void CopyKey_Click(object sender, RoutedEventArgs e)
    {
        var package = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(HostOrThrow().Key);
        global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    /// <summary>Replaces the encryption key after asking (<see cref="ConfirmDialog"/>, which defaults to Cancel).</summary>
    private async void NewKey_Click(object sender, RoutedEventArgs e)
    {
        if (Window is null)
        {
            return;
        }

        bool confirmed = await ConfirmDialog.ConfirmAsync(
            Window,
            UiText.Get("kit.home-assistant.new-key-question"),
            UiText.Get("kit.home-assistant.new-key-body"),
            UiText.Get("kit.home-assistant.new-key"));
        if (confirmed)
        {
            HostOrThrow().NewKey();
            Show();
        }
    }
}
