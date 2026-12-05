from pathlib import Path
import re
import unittest


SHELL = Path(__file__).resolve().parents[1] / "src/windows/shell"
STRING = r'"(?:[^"\\]|\\.)*"'
STRINGS = re.compile(r"\{\s*(" + STRING + r")\s*,\s*(" + STRING + r")\s*\},")
TRANSLATION = re.compile(r"\b(?:L|WorkspaceText\.Get|Text_)\(\s*(" + STRING + r")|\bWorkspaceText\.AddCommand\(\s*\w+\s*,\s*(" + STRING + r")")
FORMAT_SLOT = re.compile(r"\{\d+\}")


class WorkspaceLocalizationTest(unittest.TestCase):
    def test_workspace_lookup_keys_have_one_arabic_translation(self):
        entries = STRINGS.findall((SHELL / "WorkspaceText.cs").read_text(encoding="utf-8"))
        catalog = dict(entries)
        self.assertEqual(len(entries), len(catalog), "Duplicate catalog keys")
        self.assertTrue(catalog)
        for name, translation in entries:
            self.assertTrue(name.strip('"').strip() and translation.strip('"').strip())
            self.assertCountEqual(FORMAT_SLOT.findall(name), FORMAT_SLOT.findall(translation), name)
        for path in SHELL.glob("*.cs"):
            source = path.read_text(encoding="utf-8")
            with self.subTest(path=path.name):
                missing = {first or second for first, second in TRANSLATION.findall(source)} - catalog.keys()
                self.assertFalse(missing, f"Untranslated workspace keys: {sorted(missing)}")
        for path in ("WorkspaceTabs.cs", "WorkspaceTheme.cs", "ArabicRibbon.cs"):
            source = (SHELL / path).read_text(encoding="utf-8")
            if path == "WorkspaceTabs.cs":
                source = source.split("TabLabels =", 1)[1].split("};", 1)[0]
                items = [label for _, label in STRINGS.findall(source)]
            elif path == "WorkspaceTheme.cs":
                items = re.findall(r"new WorkspaceTheme\(" + STRING + r", (" + STRING + r"),", source)
            else:
                group = source.split("ArabicGroups =", 1)[1].split("};", 1)[0]
                items = ['"' + item + '"' for item in re.findall(r'"[^"|]+\|([^"|]+)"', group)]
            with self.subTest(path=path):
                self.assertTrue(items)
                self.assertFalse(set(items) - catalog.keys())

    def test_installer_custom_messages_match(self):
        source = (SHELL / "installer.iss").read_text(encoding="utf-8-sig")
        languages = {}
        for language in ("english", "arabic"):
            languages[language] = set(re.findall(rf"^{language}\.([A-Za-z0-9]+)=.+$", source, re.M))
            self.assertTrue(languages[language])
        self.assertEqual(languages["english"], languages["arabic"])
