using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using static WinUIAppKit.Interop.NativeMethods;

namespace WinUIAppKit.Shortcuts;

/// <summary>
/// Registers an app's global keyboard shortcuts with Windows and reports presses. Each shortcut has a name the app
/// chooses ("next", a setup id); <see cref="Apply"/> replaces the whole set at once and says which names another app
/// already holds. Registered on the resident host window (<see cref="Hosting.HostWindow.Hwnd"/>) and heard through
/// a subclass of it with its own fixed id (0x7AA4), next to the kit's own.
/// <para>
/// Shortcuts are an app setting that starts off: while registered, Windows gives these combinations to the app
/// instead of the app in front. Key repeat is ignored (MOD_NOREPEAT), so holding a shortcut is one press. Release
/// them with <see cref="Suspend"/> while one is being recorded, so its keys reach the recorder, and
/// <see cref="Resume"/> afterwards.
/// </para>
/// </summary>
public sealed class GlobalShortcuts : IDisposable
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>This subclass's id on the host window (0x7AA1 tray, 0x7AA2 flyout, 0x7AA3 host).</summary>
    private static readonly UIntPtr SubclassId = 0x7AA4;

    /// <summary>The first RegisterHotKey id used; ids are per window, and apps may register their own below it.</summary>
    private const int FirstId = 0x7A00;

    private const uint WM_HOTKEY = 0x0312, MOD_NOREPEAT = 0x4000, MAPVK_VK_TO_VSC = 0;

    private readonly IntPtr _hwnd;
    private readonly SUBCLASSPROC _wndProc;
    private readonly DispatcherQueue _dispatcher;
    private readonly Dictionary<int, string> _namesById = [];
    private IReadOnlyDictionary<string, Shortcut> _wanted = new Dictionary<string, Shortcut>();
    private bool _suspended;

    /// <summary>Raised on the UI thread, after the window procedure returns, with the name of the shortcut pressed.</summary>
    public event Action<string>? Pressed;

    /// <param name="hwnd">The resident host window, which lives as long as the app. Create this on its UI thread.</param>
    public GlobalShortcuts(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _wndProc = WndProc;   // kept in a field so the delegate isn't collected while Windows holds it
        SetWindowSubclass(_hwnd, _wndProc, SubclassId, 0);
    }

    /// <summary>
    /// Registers exactly <paramref name="shortcuts"/> (name to shortcut), replacing everything registered before;
    /// an empty set registers none. Returns the names another app already holds, which Windows won't give this app;
    /// the rest stay registered. While suspended, the set is remembered and registered on <see cref="Resume"/>.
    /// </summary>
    public IReadOnlyList<string> Apply(IReadOnlyDictionary<string, Shortcut> shortcuts)
    {
        _wanted = new Dictionary<string, Shortcut>(shortcuts);
        return _suspended ? [] : RegisterWanted();
    }

    /// <summary>Releases every shortcut until <see cref="Resume"/>, for example while one is being recorded.</summary>
    public void Suspend()
    {
        _suspended = true;
        UnregisterAll();
    }

    /// <summary>Registers the last set again after <see cref="Suspend"/>. Returns the names another app holds.</summary>
    public IReadOnlyList<string> Resume()
    {
        _suspended = false;
        return RegisterWanted();
    }

    /// <summary>The keyboard's own name for a key, in the current layout ("=", "F6", "Num +").</summary>
    public static string KeyName(uint key)
    {
        uint scan = MapVirtualKey(key, MAPVK_VK_TO_VSC);
        bool extended = key is >= 0x21 and <= 0x2E or 0x6F or >= 0x5B and <= 0x5D;   // navigation keys, numpad /, Windows keys
        int lParam = (int)(scan << 16) | (extended ? 1 << 24 : 0);
        var name = new System.Text.StringBuilder(64);
        return GetKeyNameText(lParam, name, name.Capacity) > 0 ? name.ToString() : $"0x{key:X2}";
    }

    /// <summary>Releases every shortcut and removes the subclass. Safe as an exit step.</summary>
    public void Dispose()
    {
        UnregisterAll();
        RemoveWindowSubclass(_hwnd, _wndProc, SubclassId);
    }

    private List<string> RegisterWanted()
    {
        UnregisterAll();
        var taken = new List<string>();
        int id = FirstId;
        foreach (var (name, shortcut) in _wanted)
        {
            string text = shortcut.Describe(KeyName);
            if (RegisterHotKey(_hwnd, id, shortcut.Modifiers | MOD_NOREPEAT, shortcut.Key))
            {
                _namesById[id] = name;
                Logger.Info("Shortcut {Shortcut} registered for {Name}", text, name);
            }
            else
            {
                taken.Add(name);
                Logger.Warn("Shortcut {Shortcut} for {Name} is taken by another app", text, name);
            }

            id++;
        }

        return taken;
    }

    private void UnregisterAll()
    {
        foreach (int id in _namesById.Keys)
        {
            UnregisterHotKey(_hwnd, id);
        }

        _namesById.Clear();
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == WM_HOTKEY && _namesById.TryGetValue(wParam.ToInt32(), out var name))
        {
            Logger.Info("Shortcut pressed: {Name}", name);

            // Never run app code inside the window procedure (see the README's Gotchas).
            _dispatcher.TryEnqueue(() => Pressed?.Invoke(name));
            return IntPtr.Zero;
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    // Private, so apps that declare these in their own NativeMethods (and import both with `using static`) still compile.
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetKeyNameText(int lParam, System.Text.StringBuilder name, int size);
}
