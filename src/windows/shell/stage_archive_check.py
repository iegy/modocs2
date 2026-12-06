"""Build gate for Mo Archive, run with the bundled interpreter and the
bundled archive.dll: every writable kind round-trips an Arabic file name,
a ZIP is protected with AES-256, a failed write leaves nothing behind (the
private file must not stay locked) and RAR5 is read."""
import shutil
import sys
import tempfile
from pathlib import Path

# Check the packaged controller, not the source file beside this script.
sys.path = [entry for entry in sys.path if Path(entry or ".").resolve() != Path(__file__).resolve().parent]
import archive as a  # noqa: E402

assert Path(a.__file__).parent.name == "controller", a.__file__

rar = sys.argv[1]
root = Path(tempfile.mkdtemp(prefix="modocs-archive-check-"))
source = root / "تقارير"
source.mkdir()
(source / "ملف عربي.txt").write_text("نص MoDocs", encoding="utf-8")
(source / "English.txt").write_text("plain", encoding="utf-8")
expected = {"تقارير/ملف عربي.txt": "نص MoDocs", "تقارير/English.txt": "plain"}

for kind in ("zip", "7z", "tar", "tar.gz"):
    target = root / ("اختبار." + kind)
    a.create(target, [{"source": str(source)}], kind, passphrase="سر" if kind == "zip" else None)
    listing = a.describe(target, "سر" if kind == "zip" else None)
    names = sorted(e["name"].rstrip("/") for e in listing["entries"] if e["kind"] == "file")
    assert names == sorted(expected), (kind, names)
    assert listing["encrypted"] == (kind == "zip"), (kind, listing["encrypted"])
    out = root / ("out-" + kind.replace(".", "-"))
    out.mkdir()
    result = a.extract(target, out, passphrase="سر" if kind == "zip" else None)
    for name, text in expected.items():
        got = (Path(result["folder"]) / name).read_text(encoding="utf-8")
        assert got == text, (kind, name, got)
    assert a.test(target, "سر" if kind == "zip" else None)["files"] == 2

single = root / "مفرد.txt"
single.write_text("واحد", encoding="utf-8")
a.create(root / "مفرد.txt.gz", [{"source": str(single)}], "gz")
assert [e["name"] for e in a.describe(root / "مفرد.txt.gz")["entries"]] == ["مفرد.txt"]

try:
    a.extract(root / "اختبار.zip", root / "out-zip", passphrase="خطأ")
    raise AssertionError("a wrong password was accepted")
except a.ArchiveError as error:
    assert str(error) == "WrongPassword", str(error)

try:
    a.create(root / "bad.7z", [{"source": str(source)}], "7z", level=6, passphrase="سر")
    raise AssertionError("7Z accepted a password")
except a.ArchiveError as error:
    assert str(error) == "EncryptionUnsupported", str(error)
leftovers = [p.name for p in root.iterdir() if p.name.endswith(".mo-archive") or p.name.startswith(".mo-extract")]
assert not leftovers, leftovers

rar_result = a.test(rar)
print("Archive build check: ZIP (AES-256), 7Z, TAR, TAR.GZ and GZIP with Arabic names; RAR5", rar_result,
      "libarchive", a._lib()[1].version_number())
shutil.rmtree(root)
