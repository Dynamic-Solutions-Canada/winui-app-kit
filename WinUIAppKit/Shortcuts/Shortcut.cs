namespace WinUIAppKit.Shortcuts;

/// <summary>Why a recorded shortcut can't be used.</summary>
public enum ShortcutProblem
{
    /// <summary>No Ctrl, Alt, Shift or Windows key: it would take a plain key from every app.</summary>
    NoModifier,

    /// <summary>Only modifier keys were pressed.</summary>
    NoKey,

    /// <summary>Another of the app's shortcuts already uses the combination.</summary>
    InUse,
}

/// <summary>
/// A global keyboard shortcut: modifier keys plus one key, as Windows' RegisterHotKey takes them. Apps store it in
/// their settings as is (it serializes as <c>{"Modifiers": n, "Key": n}</c>) and register it with
/// <see cref="GlobalShortcuts"/>. Self-contained (no WinUI, NLog or other kit types), so harnesses compile it on
/// Linux.
/// </summary>
/// <param name="Modifiers">Any of <see cref="Alt"/>, <see cref="Control"/>, <see cref="Shift"/> and <see cref="Win"/>.</param>
/// <param name="Key">The virtual-key code of the other key.</param>
public sealed record Shortcut(uint Modifiers, uint Key)
{
    /// <summary>RegisterHotKey's modifier flags.</summary>
    public const uint Alt = 0x1, Control = 0x2, Shift = 0x4, Win = 0x8;

    /// <summary>Virtual keys that are modifiers themselves (Shift, Ctrl, Alt, either Windows key) and can't be the main key.</summary>
    private static readonly HashSet<uint> ModifierKeys = [0x10, 0x11, 0x12, 0x5B, 0x5C, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5];

    /// <summary>True when the key is a modifier on its own, which a shortcut can't end with.</summary>
    public static bool IsModifierKey(uint key) => ModifierKeys.Contains(key);

    /// <summary>
    /// Why a recorded shortcut can't be used, or null when it can. It needs a modifier, so a plain key is never taken
    /// from every app; a real key after the modifiers; and a combination none of <paramref name="others"/> (the app's
    /// other shortcuts, nulls ignored) already uses.
    /// </summary>
    public static ShortcutProblem? Problem(Shortcut candidate, IEnumerable<Shortcut?> others)
    {
        if ((candidate.Modifiers & (Alt | Control | Shift | Win)) == 0)
        {
            return ShortcutProblem.NoModifier;
        }

        if (candidate.Key == 0 || IsModifierKey(candidate.Key))
        {
            return ShortcutProblem.NoKey;
        }

        return others.Any(o => o == candidate) ? ShortcutProblem.InUse : null;
    }

    /// <summary>The shortcut as people read it, "Ctrl+Alt+Shift+1", in Windows' usual order.</summary>
    /// <param name="keyName">The keyboard's name for a virtual key, which depends on the layout (<see cref="GlobalShortcuts.KeyName"/>).</param>
    public string Describe(Func<uint, string> keyName)
    {
        var parts = new List<string>();
        if ((Modifiers & Win) != 0)
        {
            parts.Add("Win");
        }

        if ((Modifiers & Control) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((Modifiers & Alt) != 0)
        {
            parts.Add("Alt");
        }

        if ((Modifiers & Shift) != 0)
        {
            parts.Add("Shift");
        }

        parts.Add(keyName(Key));
        return string.Join("+", parts);
    }
}
