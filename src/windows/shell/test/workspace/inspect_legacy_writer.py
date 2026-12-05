"""Independently read Windows legacy Writer files with LibreOffice on Linux."""
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory

EXPECTED = {
    "rtf": ("Mo Writer RTF\nمُستند عربي", "تعديل محفوظ"),
    "doc": ("Mo Writer DOC\nمُستند وورد عربي", "تعديل وورد محفوظ"),
}


def main(root):
    version = subprocess.check_output(["soffice", "--version"], text=True).strip()
    print(version)
    failed = []
    cases = [("rtf", "rtf"), ("doc", "doc"), ("rtf-repeat-2", "rtf"), ("rtf-repeat-3", "rtf"),
             ("after-mixed", "rtf"), ("after-mixed", "doc")]
    for distribution in ("installed", "portable"):
        for phase, fmt in cases:
            initial, edit = EXPECTED[fmt]
            case = root / f"legacy-{distribution}" / f"writer-legacy-{phase}" / fmt
            paths = [case / f"writer-{name}.{fmt}" for name in ("ar", "edited")]
            with TemporaryDirectory() as directory:
                temp = Path(directory).resolve()
                sources = [str(path.resolve()) for path in paths if path.is_file()]
                if sources:
                    subprocess.run([
                        "soffice", f"-env:UserInstallation={(temp / 'profile').as_uri()}",
                        "--headless", "--convert-to", "txt:Text (encoded):UTF8",
                        "--outdir", directory, *sources,
                    ], check=True, timeout=45)
                for path, expected in zip(paths, (initial, f"{initial}\n{edit}")):
                    output = temp / (path.stem + ".txt")
                    actual = output.read_text(encoding="utf-8-sig").removesuffix("\n") if output.is_file() else None
                    print(f"{distribution} {phase} {path.name}: {ascii(actual)}", flush=True)
                    if actual != expected:
                        failed.append(f"{distribution}/{phase}/{path.name}")
    if failed:
        raise SystemExit("Missing file or differing Unicode text: " + ", ".join(failed))


if __name__ == "__main__":
    main(Path(sys.argv[1]))
