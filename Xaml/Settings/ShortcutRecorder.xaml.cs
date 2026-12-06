using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinUIAppKit.Localization;
using WinUIAppKit.Shortcuts;
using VirtualKey = global::Windows.System.VirtualKey;

namespace WinUIAppKit.Controls;

/// <summary>
/// Shows one global shortcut and records a new one: the button reads "Ctrl+Alt+Shift+1" (or "None"); clicked, it
/// asks for keys, and the next key pressed with Ctrl, Alt, Shift or Windows held becomes the shortcut if
/// <see cref="Shortcut.Problem"/> allows it. Esc or clicking away cancels. The arrow restores <see cref="Default"/>
/// and the cross removes the shortcut (<see cref="AllowClear"/>). Problems and the recording prompt show under it.
/// <para>
/// The app owns the rest: the label beside it, saving <see cref="Changed"/>, which other shortcuts count as taken
/// (<see cref="OthersInUse"/>), and suspending its <see cref="GlobalShortcuts"/> between
/// <see cref="RecordingStarted"/> and <see cref="RecordingEnded"/> so the keys reach the recorder.
/// </para>
/// </summary>
public sealed partial class ShortcutRecorder : UserControl
{
    private Shortcut? _value;
    private Shortcut? _default;
    private bool _allowClear;
    private bool _recording;

    /// <summary>Create the recorder; set <see cref="Label"/>, <see cref="Default"/> and <see cref="Value"/> next.</summary>
    public ShortcutRecorder()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UiText.Changed += Show;
            Show();
        };
        Unloaded += (_, _) => UiText.Changed -= Show;
    }

    /// <summary>Raised when the user records, restores or removes the shortcut, with the new value (null: none).</summary>
    public event Action<Shortcut?>? Changed;

    /// <summary>Raised when recording starts: release the app's shortcuts (<see cref="GlobalShortcuts.Suspend"/>).</summary>
    public event Action? RecordingStarted;

    /// <summary>Raised when recording ends, recorded or cancelled: register them again (<see cref="GlobalShortcuts.Resume"/>).</summary>
    public event Action? RecordingEnded;

    /// <summary>What the shortcut does, already translated ("Next setup"); screen readers hear it with the value.</summary>
    public string Label { get; set; } = "";

    /// <summary>The app's other shortcuts, which a recorded or restored one must not repeat. Read at each attempt.</summary>
    public Func<IEnumerable<Shortcut?>> OthersInUse { get; set; } = () => [];

    /// <summary>The shortcut shown; null shows "None". Setting it doesn't raise <see cref="Changed"/>.</summary>
    public Shortcut? Value
    {
        get => _value;
        set
        {
            _value = value;
            Show();
        }
    }

    /// <summary>The shortcut the arrow restores; null hides the arrow.</summary>
    public Shortcut? Default
    {
        get => _default;
        set
        {
            _default = value;
            Show();
        }
    }

    /// <summary>True to offer the cross that removes the shortcut, for shortcuts that are optional one by one.</summary>
    public bool AllowClear
    {
        get => _allowClear;
        set
        {
            _allowClear = value;
            Show();
        }
    }

    /// <summary>Shows the value, the buttons that apply to it, and the screen-reader name.</summary>
    private void Show()
    {
        string text = _recording ? UiText.Get("kit.shortcut.recording")
            : _value?.Describe(GlobalShortcuts.KeyName) ?? UiText.Get("kit.shortcut.none");
        ValueButton.Content = text;
        AutomationProperties.SetName(ValueButton, UiText.Format("kit.shortcut.name", ("label", Label), ("shortcut", text)));
        ResetButton.Visibility = _default != null && _default != _value ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.Visibility = _allowClear && _value != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowMessage(string? key)
    {
        Message.Text = key == null ? "" : UiText.Get(key);
        Message.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Start recording: the button asks for keys, and the app releases its shortcuts so they reach it.</summary>
    private void ValueButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recording)
        {
            return;
        }

        _recording = true;
        RecordingStarted?.Invoke();
        Show();
        ShowMessage("kit.shortcut.recording-note");
    }

    /// <summary>
    /// While recording: Esc cancels; a modifier alone waits for more; any other key with the modifiers held becomes
    /// the shortcut if it passes the rules, and otherwise the problem shows and recording goes on.
    /// </summary>
    private void ValueButton_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_recording)
        {
            return;
        }

        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            StopRecording();
            return;
        }

        uint key = (uint)e.Key;
        if (Shortcut.IsModifierKey(key))
        {
            return;
        }

        var recorded = new Shortcut(HeldModifiers(), key);
        if (Shortcut.Problem(recorded, OthersInUse()) is ShortcutProblem problem)
        {
            ShowMessage(MessageKey(problem));
            return;
        }

        StopRecording();
        Set(recorded);
    }

    /// <summary>Clicking away cancels recording.</summary>
    private void ValueButton_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_recording)
        {
            StopRecording();
        }
    }

    /// <summary>Restore the default, unless another shortcut has taken it meanwhile.</summary>
    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        StopRecording();
        if (_default == null)
        {
            return;
        }

        if (OthersInUse().Any(o => o == _default))
        {
            ShowMessage(MessageKey(ShortcutProblem.InUse));
            return;
        }

        Set(_default);
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        StopRecording();
        Set(null);
    }

    private void Set(Shortcut? value)
    {
        _value = value;
        Show();
        Changed?.Invoke(value);
    }

    private void StopRecording()
    {
        ShowMessage(null);
        if (!_recording)
        {
            return;
        }

        _recording = false;
        Show();
        RecordingEnded?.Invoke();
    }

    private static string MessageKey(ShortcutProblem problem) => problem switch
    {
        ShortcutProblem.NoModifier => "kit.shortcut.no-modifier",
        ShortcutProblem.NoKey => "kit.shortcut.no-key",
        _ => "kit.shortcut.in-use",
    };

    /// <summary>The modifier keys held now, as <see cref="Shortcut"/> flags.</summary>
    private static uint HeldModifiers()
    {
        static bool Down(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);

        uint modifiers = 0;
        if (Down(VirtualKey.Control))
        {
            modifiers |= Shortcut.Control;
        }

        if (Down(VirtualKey.Menu))
        {
            modifiers |= Shortcut.Alt;
        }

        if (Down(VirtualKey.Shift))
        {
            modifiers |= Shortcut.Shift;
        }

        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows))
        {
            modifiers |= Shortcut.Win;
        }

        return modifiers;
    }
}
