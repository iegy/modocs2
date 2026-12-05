"""Inspect R12 advanced PDF evidence with qpdf and Poppler, independently of
PDFium and pikepdf.

Usage: inspect_pdf_advanced.py <artifact-root>

For each distribution folder (pdf-installed, pdf-portable) the Windows smoke
leaves in pdf-edit/: an AES-256 protected copy, a protected copy that was
watermarked, numbered, redacted and stamped with a handwritten signature, its
exported text, a filled form and a digitally signed copy.
"""
import hashlib
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

FIXTURES = Path(__file__).resolve().parents[4] / "tests" / "fixtures"
SOURCE = FIXTURES / "windows-writer" / "print-range-eight-pages.pdf"
SECRET = "سر-MoDocs-2026"


def run(*args, check=True):
    result = subprocess.run([str(a) for a in args], capture_output=True, text=True)
    if check and result.returncode not in (0, 3):  # qpdf exits 3 for warnings
        raise SystemExit(f"FAIL {' '.join(map(str, args[:2]))}: {result.stderr.strip()[:300]}")
    return result


def require(condition, message):
    if not condition:
        raise SystemExit("FAIL " + message)


def page_text(pdf, index):
    return run("pdftotext", "-f", index, "-l", index, "-layout", pdf, "-").stdout


def check_protected(name, pdf, work):
    require(pdf.is_file(), f"{name}: {pdf.name} missing")
    require(run("qpdf", "--check", pdf, check=False).returncode == 2, f"{name}: {pdf.name} opens without its password")
    shown = run("qpdf", f"--password={SECRET}", "--show-encryption", pdf).stdout
    require(re.search(r"\bR = 6\b", shown) and "AESv3" in shown, f"{name}: {pdf.name} is not AES-256 (R6): {shown[:200]}")
    plain = work / (pdf.stem + "-plain.pdf")
    run("qpdf", f"--password={SECRET}", "--decrypt", pdf, plain)
    return plain


def inspect(folder):
    name = folder.parent.name
    work = Path(tempfile.mkdtemp(prefix="r12-"))
    digest = lambda path: hashlib.sha256(path.read_bytes()).hexdigest()
    require(digest(folder / "pdf-advanced-source.pdf") == digest(SOURCE), f"{name}: opened original changed")

    plain = check_protected(name, folder / "pdf-protected.pdf", work)
    info = run("pdfinfo", plain).stdout
    require(not re.search(r"^(Title|Author|Creator|Producer|Subject|Keywords):", info, re.M), f"{name}: document properties kept:\n{info}")
    require(re.search(r"^Metadata Stream:\s+no", info, re.M), f"{name}: XMP metadata kept")
    require([page_text(plain, i).count("MoDocs") for i in range(1, 9)] == [1] * 8, f"{name}: protected copy lost text")

    plain = check_protected(name, folder / "pdf-advanced.pdf", work)
    texts = [page_text(plain, i) for i in range(1, 9)]
    require("MoDocs" not in texts[0] and "Page 1" in texts[0], f"{name}: selected word not redacted on page 1: {texts[0]!r}")
    require(texts[1].strip() == "", f"{name}: page 2 still has text after full-page redaction: {texts[1]!r}")
    require("Page 3" not in texts[2] and "MoDocs" in texts[2], f"{name}: every-match redaction on page 3: {texts[2]!r}")
    for index in range(3, 8):
        require(f"Page {index + 1}" in texts[index], f"{name}: page {index + 1} lost unredacted text")
    numbered = [i + 1 for i, text in enumerate(texts) if "٨" in text]
    require(numbered == [1, 3, 4, 5, 6, 7, 8], f"{name}: Arabic page numbers on pages {numbered}")
    images = run("pdfimages", "-list", "-f", "4", "-l", "4", plain).stdout
    require(re.search(r"^\s*4\s+\d+\s+image\b", images, re.M) and re.search(r"^\s*4\s+\d+\s+smask\b", images, re.M),
            f"{name}: handwritten signature is not a transparent image on page 4:\n{images}")
    raster = run("pdfimages", "-list", "-f", "2", "-l", "2", plain).stdout
    require(re.search(r"^\s*2\s+\d+\s+image\b", raster, re.M), f"{name}: redacted page 2 was not flattened")

    exported = (folder / "pdf-advanced.txt").read_text(encoding="utf-8-sig")
    require("Page 2" not in exported and "Page 3" not in exported and exported.count("MoDocs") == 6,
            f"{name}: exported text contains redacted words")

    form = run("qpdf", "--json=2", "--json-key=acroform", folder / "pdf-form.pdf").stdout
    fields = {f.get("fullname", "").removeprefix("u:"): str(f.get("value", "")).removeprefix("u:")
              for f in json.loads(form)["acroform"]["fields"]}
    require(fields.get("name") == "محمد حسين" and fields.get("agree") == "/Yes", f"{name}: form values {fields}")

    signed = folder / "pdf-signed.pdf"
    report = run("pdfsig", signed, check=False).stdout
    require("Signature is Valid" in report and "Total document signed" in report and "MoDocs Test Signer" in report,
            f"{name}: Poppler does not validate the digital signature:\n{report}")
    require([page_text(signed, i).count("MoDocs") for i in range(1, 9)] == [1] * 8, f"{name}: signing changed the pages")
    print(f"PASS {name}: AES-256 protection, cleaning, Arabic numbering, true redaction, signature image, form, digital signature")


def main():
    root = Path(sys.argv[1])
    folders = sorted(f for f in root.glob("**/pdf-edit") if (f / "pdf-advanced.pdf").exists())
    require({f.parent.name for f in folders} >= {"pdf-installed", "pdf-portable"},
            f"R12 evidence for both distributions, found {[str(f) for f in folders]}")
    for folder in folders:
        inspect(folder)


if __name__ == "__main__":
    main()
