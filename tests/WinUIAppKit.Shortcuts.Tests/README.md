# Keyboard shortcut harness

Checks `WinUIAppKit/Shortcuts/Shortcut.cs`, linked unchanged: the rules a recorded shortcut must pass (a modifier, a real key, not already used by another of the app's shortcuts), how it reads ("Ctrl+Alt+Shift+1"), and the `{Modifiers, Key}` form apps save in settings.

Does not prove registration with Windows, key names on a real keyboard layout, or the recorder control; those need Windows and an installed app.

Run with `npm test`, or alone with `scripts/dotnet run --project tests/WinUIAppKit.Shortcuts.Tests`.
