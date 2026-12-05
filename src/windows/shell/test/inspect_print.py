"""Compare the virtual printer's page geometry and ink against independent Poppler."""
from math import ceil, floor
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unicodedata
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from PIL import Image, ImageChops, ImageFilter


def raster(path, out):
    # Both synthetic sources have one page. -singlefile alone would silently
    # accept duplicates, or extra blank pages after the first printed page.
    metadata = subprocess.check_output(["pdfinfo", str(path)], text=True)
    if not any(line.split() == ["Pages:", "1"] for line in metadata.splitlines()):
        raise ValueError(f"Expected one fixture page in {path.name}")
    subprocess.run(["pdftoppm", "-singlefile", "-r", "96",
                    "-png", str(path), str(out)], check=True)
    with Image.open(out.with_suffix(".png")) as image:
        return image.convert("L")


def arabic_word_boxes(source):
    # The virtual driver rasterizes text. Use the native export's word locations
    # to check the corresponding printed glyphs independently of its text layer.
    xml = subprocess.check_output(["pdftotext", "-bbox", str(source), "-"])
    boxes = []
    for word in ET.fromstring(xml).iterfind(".//{*}word"):
        if any(unicodedata.bidirectional(c) == "AL" for c in word.text or ""):
            coords = [float(word.attrib[key]) * 96 / 72 for key in ("xMin", "yMin", "xMax", "yMax")]
            boxes.append((floor(coords[0]), floor(coords[1]), ceil(coords[2]), ceil(coords[3])))
    if not boxes:
        raise ValueError(f"No Arabic word bounds in {source}")
    return boxes


def verify(source, printed, temp, spreadsheet=False, word_boxes=(), scaled=False):
    reference = raster(source, temp / "source")
    actual = raster(printed, temp / "printed")
    # A virtual printer can select the nearest supported sheet. Compare the
    # physical ink bounds at equal DPI before allowing a translation.
    src_box = reference.point(lambda c: 255 if c < 150 else 0).getbbox()
    dst_box = actual.point(lambda c: 255 if c < 150 else 0).getbbox()
    if not src_box or not dst_box:
        raise ValueError("Missing printed glyphs")
    src = reference.crop(src_box)
    dst = actual.crop(dst_box)
    scale = dst.width / src.width if scaled else 1
    if any(abs(a*scale-b) > max(3, a * scale * .025) for a, b in zip(src.size, dst.size)):
        raise ValueError(f"Ink dimensions at 96 DPI: expected {src.size}, printed {dst.size}")
    # Match independent English/Arabic regions in both directions. Small driver
    # font-hinting differences are allowed, a missing word or blank page is not.
    dst = dst.resize(src.size)
    midpoint = src.height // 2
    regions = [(0,0,src.width,midpoint), (0,midpoint,src.width,src.height)]
    for left, top, right, bottom in word_boxes:
        regions.append((max(0, left - src_box[0]), max(0, top - src_box[1]),
                        min(src.width, right - src_box[0]), min(src.height, bottom - src_box[1])))
    for region in regions:
        for a,b in [(src,dst), (dst,src)]:
            ink = a.crop(region).point(lambda c: 255 if c < 150 else 0)
            near = b.filter(ImageFilter.MinFilter(5)).crop(region).point(lambda c: 255 if c < 200 else 0)
            matched = ImageChops.multiply(ink,near).histogram()[255]
            count = ink.histogram()[255]
            print(printed.parent.name, printed.name, src.size, actual.size, region, matched, count, flush=True)
            # The numeric Calc row contains only three short cell values. It can
            # have fewer than 100 dark pixels even in an identical source render.
            minimum = 1 if spreadsheet else 101
            if count < minimum or matched < .9 * count:
                raise ValueError("Print glyph coverage")


def verify_sheet_formats(root, temp):
    for distribution in ("installed", "portable"):
        folder = root / f"mixed-{distribution}" / "sheet-print"
        for ext in ("xlsx", "xltx", "ods", "ots", "xls", "csv", "tsv"):
            evidence = folder / ext
            exported = evidence / "export.pdf"
            if ext in ("csv", "tsv"):
                markers = ("Edited", "00123", "=1+2", "007", "بند،")
            else:
                markers = ("البند", "المبلغ", "خدمات", "Materials", "Total", "16.00" if ext in ("ods", "xls") else "13.00")
            snapshot = evidence / "calc-print-source.pdf"
            for source in (exported, snapshot):
                text = subprocess.check_output(["pdftotext", "-layout", str(source), "-"], text=True)
                text = "".join(c for c in unicodedata.normalize("NFKC", text) if unicodedata.category(c) != "Cf")
                for marker in markers:
                    if marker not in text:
                        raise ValueError(f"{distribution} {ext} {source.name} lost {marker}")
                fonts = subprocess.check_output(["pdffonts", str(source)], text=True).splitlines()[2:]
                if not fonts or not all(re.search(r"\byes\s+(?:yes|no)\s+yes\s+\d+\s+\d+\s*$", row) for row in fonts):
                    raise ValueError(f"Expected embedded fonts with Unicode maps in {source}")
            words = arabic_word_boxes(exported)
            verify(exported, snapshot, temp, spreadsheet=True, word_boxes=words)
            verify(exported, evidence / "calc-print-output.pdf", temp, spreadsheet=True, word_boxes=words)
            print("PASS export and virtual print", distribution, ext, flush=True)


def count_preview_changes(first, second):
    if first.size != second.size:
        raise ValueError("Preview window geometry changed while paging")
    width, height = first.size
    content = (width // 12, height // 9, width * 11 // 12, height * 9 // 10)
    difference = ImageChops.difference(first.crop(content), second.crop(content))
    return sum(difference.histogram()[80:])


def verify_writer_preview(folder):
    source = folder / "writer-two-preview-pages.pdf"
    metadata = subprocess.check_output(["pdfinfo", str(source)], text=True)
    if not any(line.split() == ["Pages:", "2"] for line in metadata.splitlines()):
        raise ValueError("Expected exactly two preview pages")
    for number, marker in ((1, "Mo Writer virtual print"), (2, "Mo Writer second preview page")):
        text = subprocess.check_output(["pdftotext", "-f", str(number), "-l", str(number), str(source), "-"], text=True)
        if marker not in text:
            raise ValueError(f"Missing distinct Writer preview source for page {number}")
    pages = []
    for name in ("one", "two", "one-return"):
        with Image.open(folder / f"writer-preview-page-{name}.png") as image:
            pages.append(image.convert("L"))
    forward = count_preview_changes(pages[0], pages[1])
    returned = count_preview_changes(pages[0], pages[2])
    if forward < 100 or returned * 2 >= forward:
        raise ValueError(f"Preview did not visibly switch pages and return: {forward}, {returned}")
    print("PASS distinct two-page preview, forward and return", forward, returned, flush=True)


def printed_page_markers(path, temp):
    # Each synthetic fixture page carries one bar, 80 pt lower per page.
    # Read the bar position from the driver output, not from its text layer.
    prefix = temp / path.stem
    subprocess.run(["pdftoppm", "-r", "36", "-gray", str(path), str(prefix)], check=True)
    numbers = []
    for image_path in sorted(temp.glob(path.stem + "-*.pgm"), key=lambda p: int(p.stem.rsplit("-", 1)[1])):
        with Image.open(image_path) as image:
            page = image.convert("L")
        points = 72 / 36
        column = page.width // 2
        rows = [y for y in range(page.height) if y * points > 64 and page.getpixel((column, y)) < 100]
        if not rows:
            raise ValueError(f"No page marker in {path.name} page {len(numbers) + 1}")
        top = min(rows) * points * 792 / (page.height * points)
        numbers.append(round((top - 72) / 80) + 1)
    return numbers


def verify_print_range(folder, temp):
    for name, expected in (("print-range-3-7.pdf", [3, 4, 5, 6, 7]), ("print-range-2.pdf", [2])):
        actual = printed_page_markers(folder / name, temp)
        if actual != expected:
            raise ValueError(f"{folder.parent.name} {name} printed pages {actual}, expected {expected}")
        print("PASS selected print pages", folder.parent.name, name, actual, flush=True)


def verify_writer(root, temp):
    for distribution in ("installed", "portable"):
        folder = root / f"writer-{distribution}" / "writer-print"
        source = folder / "writer-print-source.pdf"
        text = subprocess.check_output(["pdftotext", "-raw", str(source), "-"], text=True)
        text = "".join(character for character in text if unicodedata.category(character) != "Cf")
        if "Mo Writer virtual print" not in text or "عربي" not in text or "للطباعة" not in text:
            raise ValueError(f"Missing bilingual Writer source markers in {distribution}")
        verify(source, folder / "writer-print-output.pdf", temp)
        verify_writer_preview(folder)
        verify_print_range(folder, temp)
        print("PASS independent Writer virtual printing", distribution, flush=True)


def slide_has_arabic_marker(path):
    def base_letters(text):
        return "".join(c for c in unicodedata.normalize("NFKC", text)
                       if unicodedata.category(c) not in {"Cf", "Mn"})

    text = subprocess.check_output(["pdftotext", "-layout", str(path), "-"], text=True)
    letters = base_letters(text)
    if "مهندس" in letters:
        return True
    if not re.search(r"م[ \t]+هندس", letters):
        return False

    # Poppler can report the joined word as a separate rightmost meem when
    # the glyphs use different font runs. Require the two pieces to share a
    # line and meet at a gap narrower than the surrounding word spaces.
    xml = subprocess.check_output(["pdftotext", "-bbox-layout", str(path), "-"])
    for line in ET.fromstring(xml).iterfind(".//{*}line"):
        words = sorted(line.findall("{*}word"), key=lambda word: float(word.attrib["xMin"]))
        for left, right in zip(words, words[1:]):
            if base_letters(left.text or "").strip() not in {"هندس", "سدنه"}:
                continue
            if base_letters(right.text or "").strip() != "م":
                continue
            gap = float(right.attrib["xMin"]) - float(left.attrib["xMax"])
            height = min(float(word.attrib["yMax"]) - float(word.attrib["yMin"]) for word in (left, right))
            if gap <= height / 8:
                return True
    return False


def verify_slides(root, temp):
    for distribution in ("installed", "portable"):
        folder = root / f"mixed-{distribution}" / "slide-print"
        source, snapshot = folder / "export.pdf", folder / "calc-print-source.pdf"
        for page in (source, snapshot):
            if not slide_has_arabic_marker(page):
                raise ValueError(f"Missing Arabic text in {distribution} {page.name}")
        words = arabic_word_boxes(source)
        verify(source, snapshot, temp, spreadsheet=True, word_boxes=words)
        verify(source, folder / "calc-print-output.pdf", temp, spreadsheet=True, word_boxes=words, scaled=True)
        print("PASS independent slide PDF and virtual printing", distribution, flush=True)


def verify_writer_links(root):
    urls = {"http://www.iegy.net", "https://www.iegy.net"}
    failures = []
    for distribution in ("installed", "portable"):
        for ext in ("docx", "odt"):
            for kind in ("control", "link"):
                folder = root / f"web-{distribution}" / f"web-{ext}-{kind}"
                expected = kind == "link"
                try:
                    output = subprocess.check_output(["pdfinfo", "-url", str(folder / "before-save.pdf")], text=True)
                    pdf_link = any(line.split()[-1].rstrip("/") in urls for line in output.splitlines() if line.split())
                    if pdf_link != expected:
                        raise ValueError("unexpected PDF link annotation")
                    for name in ("saved", "restored"):
                        with ZipFile(folder / f"{name}.{ext}") as package:
                            if ext == "odt":
                                body = ET.fromstring(package.read("content.xml"))
                                targets = [node.get("{http://www.w3.org/1999/xlink}href", "")
                                           for node in body.iter("{urn:oasis:names:tc:opendocument:xmlns:text:1.0}a")]
                            else:
                                body = ET.fromstring(package.read("word/document.xml"))
                                rels = ET.fromstring(package.read("word/_rels/document.xml.rels"))
                                ns = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
                                ids = {node.get("{" + ns + "}id") for node in
                                       body.iter("{http://schemas.openxmlformats.org/wordprocessingml/2006/main}hyperlink")}
                                targets = [r.get("Target", "") for r in rels if r.get("Id") in ids
                                           and r.get("Type") == ns + "/hyperlink" and r.get("TargetMode") == "External"]
                            text = "".join(body.itertext())
                            if ("www.iegy.net" in text) != expected or ("آخر تعديل MoDocsLatest" in text) != (name == "restored"):
                                raise ValueError(f"unexpected text in {name}")
                            if any(t.rstrip("/") in urls for t in targets) != expected:
                                raise ValueError(f"unexpected hyperlink in {name}")
                    print("PASS", folder, flush=True)
                except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as exc:
                    failures.append(f"{folder}: {exc}")
    if failures:
        raise ValueError("\n".join(failures))


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as folder:
        if sys.argv[1] == "--writer-links":
            verify_writer_links(Path(sys.argv[2]))
            sys.exit(0)
        if sys.argv[1] == "--sheets":
            verify_sheet_formats(Path(sys.argv[2]), Path(folder))
            sys.exit(0)
        if sys.argv[1] == "--writer":
            verify_writer(Path(sys.argv[2]), Path(folder))
            sys.exit(0)
        if sys.argv[1] == "--slides":
            verify_slides(Path(sys.argv[2]), Path(folder))
            sys.exit(0)
        for package in ["mixed-installed", "mixed-portable"]:
            root = Path(sys.argv[2]) / package
            verify(Path(sys.argv[1]), root / "virtual-print.pdf", Path(folder))
            verify(root / "calc-print-source.pdf", root / "calc-print-output.pdf", Path(folder), spreadsheet=True)
