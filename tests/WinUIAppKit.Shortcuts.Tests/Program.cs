using System.Text.Json;
using WinUIAppKit.Shortcuts;

// Portable checks for the keyboard shortcut rules and their saved form. Exits non-zero when any check fails.

var failures = new List<string>();
int passed = 0;

void Check(bool condition, string description)
{
    if (condition)
    {
        passed++;
    }
    else
    {
        failures.Add(description);
    }
}

const uint KeyOne = 0x31, KeyA = 0x41, ShiftKey = 0x10, LeftWin = 0x5B;
var ctrlAltShiftOne = new Shortcut(Shortcut.Control | Shortcut.Alt | Shortcut.Shift, KeyOne);

// The rules a recorded shortcut must pass.
Check(Shortcut.Problem(new Shortcut(0, KeyA), []) == ShortcutProblem.NoModifier, "a plain key is refused: it would take the key from every app");
Check(Shortcut.Problem(new Shortcut(Shortcut.Shift, ShiftKey), []) == ShortcutProblem.NoKey, "modifiers alone are refused");
Check(Shortcut.Problem(new Shortcut(Shortcut.Win, LeftWin), []) == ShortcutProblem.NoKey, "a Windows key can't be the main key");
Check(Shortcut.Problem(new Shortcut(Shortcut.Control, 0), []) == ShortcutProblem.NoKey, "no key at all is refused");
Check(Shortcut.Problem(ctrlAltShiftOne, [null, new Shortcut(Shortcut.Control, KeyA)]) == null, "a new combination with a modifier is allowed; nulls among the others are ignored");
Check(Shortcut.Problem(ctrlAltShiftOne, [ctrlAltShiftOne with { }]) == ShortcutProblem.InUse, "a combination another shortcut uses is refused");

// How it reads, in Windows' order whatever the flags' order.
Check(ctrlAltShiftOne.Describe(k => ((char)k).ToString()) == "Ctrl+Alt+Shift+1", "reads Ctrl+Alt+Shift+1");
Check(new Shortcut(Shortcut.Shift | Shortcut.Win, KeyA).Describe(k => ((char)k).ToString()) == "Win+Shift+A", "Win comes first, Shift last");

// The saved form apps keep in settings (and ChatMixr's existing settings use).
string json = JsonSerializer.Serialize(ctrlAltShiftOne);
Check(json == """{"Modifiers":7,"Key":49}""", "it saves as {Modifiers, Key}: " + json);
Check(JsonSerializer.Deserialize<Shortcut>(json) == ctrlAltShiftOne, "and loads back equal");

foreach (var failure in failures)
{
    Console.WriteLine("FAIL: " + failure);
}

Console.WriteLine(failures.Count == 0 ? $"All {passed} shortcut checks passed." : $"{failures.Count} of {passed + failures.Count} shortcut checks failed.");
return failures.Count == 0 ? 0 : 1;
