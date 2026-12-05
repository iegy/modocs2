"""Inspect R11 PDF edit evidence with Poppler, independently of PDFium.

Usage: inspect_pdf_edits.py <artifact-root>

For each distribution folder (pdf-installed, pdf-portable) the Windows smoke
leaves pdf-edit/ with the opened source copy, the saved edit, the retained
previous version and an extracted pair of pages.
"""
import hashlib
import re
import subprocess
import sys
import zlib
from pathlib import Path

FIXTURE = Path(__file__).resolve().parents[4] / "tests" / "fixtures" / "windows-writer" / "print-range-eight-pages.pdf"
# Saved order after: move page 8 first, delete original page 4.
ORDER = [8, 1, 2, 3, 5, 6, 7]


def run(*args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout


def pages(pdf):
    return int(re.search(r"^Pages:\s+(\d+)", run("pdfinfo", str(pdf)), re.M).group(1))


def rotations(pdf, count):
    info = run("pdfinfo", "-f", "1", "-l", str(count), str(pdf))
    return [int(value) for value in re.findall(r"^Page\s+\d+\s+rot:\s+(\d+)", info, re.M)]


def markers(pdf, count):
    found = []
    for index in range(1, count + 1):
        text = run("pdftotext", "-f", str(index), "-l", str(index), "-layout", str(pdf), "-")
        match = re.search(r"Page\s+(\d+)", text)
        found.append(int(match.group(1)) if match else None)
    return found


def annotation_subtypes(pdf):
    data = pdf.read_bytes()
    streams = [data]
    for match in re.finditer(rb"stream\r?\n", data):
        start = match.end()
        end = data.find(b"endstream", start)
        try:
            streams.append(zlib.decompress(data[start:end].rstrip(b"\r\n")))
        except zlib.error:
            pass
    joined = b"\n".join(streams)
    return re.findall(rb"/Subtype\s*/(Highlight|Text)\b", joined)


def require(condition, message):
    if not condition:
        raise SystemExit("FAIL " + message)


def inspect(folder):
    name = folder.parent.name
    edited = folder / "pdf-edited.pdf"
    require(edited.is_file(), f"{name}: saved PDF missing")
    count = pages(edited)
    require(count == len(ORDER), f"{name}: expected {len(ORDER)} pages, found {count}")
    require(markers(edited, count) == ORDER, f"{name}: page order {markers(edited, count)}")
    require(rotations(edited, count) == [270, 0, 90, 0, 0, 0, 0], f"{name}: rotations {rotations(edited, count)}")
    kinds = annotation_subtypes(edited)
    require(kinds.count(b"Highlight") == 1 and kinds.count(b"Text") == 1, f"{name}: annotations {kinds}")

    previous = sorted(folder.glob("pdf-edited.previous-*.pdf"))
    require(len(previous) == 1, f"{name}: previous version not retained")
    require(rotations(previous[0], pages(previous[0]))[:3] == [0, 0, 90], f"{name}: previous version content")

    extracted = folder / "pdf-extract.pdf"
    require(pages(extracted) == 2 and markers(extracted, 2) == ORDER[:2], f"{name}: extracted pages")

    source = folder / "pdf-edit-source.pdf"
    digest = lambda path: hashlib.sha256(path.read_bytes()).hexdigest()
    require(digest(source) == digest(FIXTURE), f"{name}: opened original changed")
    print(f"PASS {name}: order, deletion, rotation, highlight, note, retained version, extract, original intact")


def main():
    root = Path(sys.argv[1])
    folders = sorted(root.glob("**/pdf-edit"))
    require({f.parent.name for f in folders} >= {"pdf-installed", "pdf-portable"},
            f"evidence for both distributions, found {[str(f) for f in folders]}")
    for folder in folders:
        inspect(folder)


if __name__ == "__main__":
    main()
