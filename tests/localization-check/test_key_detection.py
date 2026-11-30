"""
Unit tests for key detection in scripts/check-localization.py: which keys the check reads from C# and
XAML, how an app's extra_key_patterns apply to both, and how XAML attribute values are decoded.
Standard library only; the script is loaded by path, since its file name is not an importable module name.
"""
import contextlib
import importlib.util
import io
import json
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "check-localization.py"
spec = importlib.util.spec_from_file_location("check_localization", SCRIPT)
checker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checker)

# An app's own key property set in XAML, beside the kit's attached property and a bound value.
XAML = """<Page xmlns:l10n="using:WinUIAppKit.Localization">
    <StackPanel>
        <TextBlock l10n:Localize.Text="page.title" />
        <local:OptionRow LabelKey="settings.mute" HelpKey="settings.mute.help" />
        <local:OptionRow LabelKey="{x:Bind ViewModel.Key}" />
        <local:OptionRow LabelKey="{Binding Key}" />
        <local:OptionRow LabelKey="a &amp; b" />
        <local:OptionRow LabelKey="a &amp;lt; b" />
        <local:OptionRow LabelKey="{}{braced}" />
    </StackPanel>
</Page>
"""
CS = """class Page { void Load() { var row = new OptionRow { LabelKey = "settings.code" }; } }"""

# The shape apps already use (ChatMixr's windows-build.json): no brace exclusion of its own.
LABEL_PATTERN = r'LabelKey\s*=\s*"([^"]+)"'
HELP_PATTERN = r'HelpKey\s*=\s*"([^"]+)"'


class UsedKeys(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        root = Path(self.folder.name)
        (root / "Page.xaml").write_text(XAML, encoding="utf-8")
        (root / "Page.xaml.cs").write_text(CS, encoding="utf-8")
        self.dirs = [root]

    def tearDown(self):
        self.folder.cleanup()

    def test_extra_patterns_find_keys_in_xaml_and_csharp(self):
        certain, _ = checker.used_keys(self.dirs, [LABEL_PATTERN, HELP_PATTERN])
        self.assertIn("settings.mute", certain)
        self.assertIn("settings.mute.help", certain)
        self.assertIn("settings.code", certain)

    def test_attached_properties_are_still_read(self):
        certain, _ = checker.used_keys(self.dirs, [])
        self.assertEqual(certain, {"page.title"})

    def test_markup_extensions_are_skipped(self):
        certain, _ = checker.used_keys(self.dirs, [LABEL_PATTERN])
        self.assertFalse([key for key in certain if "Bind" in key or "Binding" in key])

    def test_xaml_matches_are_xml_decoded(self):
        certain, _ = checker.used_keys(self.dirs, [LABEL_PATTERN])
        self.assertIn("a & b", certain)
        # &amp; is decoded last, so an escaped entity stays literal text.
        self.assertIn("a &lt; b", certain)
        # {} escapes a literal value that starts with a brace.
        self.assertIn("{braced}", certain)


class AppConfig(unittest.TestCase):
    """check_app on a minimal English-only app whose keys are set on a control property in XAML."""

    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.root = Path(self.folder.name)
        catalogs = self.root / "App" / "Catalogs"
        catalogs.mkdir(parents=True)
        (catalogs / "en-US.json").write_text(json.dumps({"settings.mute": "Mute"}), encoding="utf-8")
        self.page = self.root / "App" / "Page.xaml"

    def tearDown(self):
        self.folder.cleanup()

    def check(self, xaml: str, localization: dict) -> list[str]:
        """Writes the page and windows-build.json, and returns check_app's errors."""
        self.page.write_text(xaml, encoding="utf-8")
        settings = {"catalog_dir": "App/Catalogs", "source_dirs": ["App"], **localization}
        (self.root / "windows-build.json").write_text(json.dumps({"localization": settings}), encoding="utf-8")
        with contextlib.redirect_stdout(io.StringIO()):
            return checker.check_app(self.root)

    def test_a_key_set_in_xaml_counts_as_used(self):
        xaml = '<Page><local:OptionRow LabelKey="settings.mute" /></Page>'
        self.assertEqual(self.check(xaml, {"extra_key_patterns": [LABEL_PATTERN]}), [])

    def test_without_a_pattern_the_key_is_reported_unused(self):
        xaml = '<Page><local:OptionRow LabelKey="settings.mute" /></Page>'
        errors = self.check(xaml, {})
        self.assertEqual(len(errors), 1)
        self.assertIn("'settings.mute' is never used", errors[0])

    def test_a_key_in_xaml_missing_from_the_catalog_fails(self):
        xaml = '<Page><local:OptionRow LabelKey="settings.mute" /><local:OptionRow LabelKey="settings.gone" /></Page>'
        errors = self.check(xaml, {"extra_key_patterns": [LABEL_PATTERN]})
        self.assertEqual(len(errors), 1)
        self.assertIn("settings.gone", errors[0])


if __name__ == "__main__":
    unittest.main()
