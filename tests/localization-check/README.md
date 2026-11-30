# localization check

Checks which keys `scripts/check-localization.py`, the catalog check apps run as `check:l10n`, counts as used in their code and XAML. `npm test` runs `check.test.sh`, which runs `test_key_detection.py` with Python's standard `unittest`; it needs only Python 3.

## What it covers

- **`extra_key_patterns` in XAML and C#:** one pattern finds a key on an app's own control property whether it is set in XAML (`LabelKey="settings.mute"`) or in code-behind.
- **XAML values:** entities are decoded (`&amp;` last), a markup extension such as `{x:Bind ...}` or `{Binding ...}` is skipped even by a pattern that does not exclude braces, and `{}` escapes a literal brace.
- **`l10n:Localize` attributes** are still read alongside the extra patterns.
- **From `windows-build.json`:** on a minimal English-only app whose keys are set on a control property in XAML, the check passes with the pattern, reports the key as unused without it, and fails on a key the catalog lacks.

## What it does not prove

- **The rest of the check:** lookups in C#, catalog comparison, placeholders, plurals, languages and the manifest. The kit's own `check:l10n` and each app's `validate` run the whole script on real catalogs.
