"""Mo Scan OCR: local Arabic/English text recognition through the bundled
Tesseract. Nothing leaves the computer. Images become searchable PDFs; PDF
pages without a text layer get an invisible, selectable text layer over the
original page, which is otherwise left exactly as it was.

The engine is a separate process with a time limit per page, one thread and a
bounded page size, so a hostile or huge input cannot hang or exhaust MoDocs.
"""
import ctypes
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unicodedata

LANGUAGES = ("ara", "eng")
DPI = 300
MAX_PAGES = 500
MAX_PIXELS = 60_000_000  # one rendered page (A3 at 300 DPI is about 17.5 M)
PAGE_SECONDS = 180
TEXT_CHARS = 20  # a page with at least this much text already has a text layer
IMAGE_INPUT = {".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp"}


class OcrError(Exception):
    """Stable code; the shell shows its localized text."""


def engine():
    """(tesseract executable, tessdata folder). The package ships them in
    runtime/ocr next to the controller folder."""
    exe = os.environ.get("MODOCS_TESSERACT")
    data = os.environ.get("MODOCS_TESSDATA")
    if not exe:
        bundled = Path(__file__).resolve().parent.parent / "runtime" / "ocr"
        if (bundled / "tesseract.exe").is_file():
            exe, data = str(bundled / "tesseract.exe"), str(bundled / "tessdata")
        else:
            exe = shutil.which("tesseract")
    if not exe or not Path(exe).is_file():
        raise OcrError("OcrMissing")
    # pdf.ttf is the glyphless font Tesseract's PDF output needs.
    if data and not all(Path(data, name).is_file() for name in [lang + ".traineddata" for lang in LANGUAGES] + ["pdf.ttf"]):
        raise OcrError("OcrMissing")
    return exe, data


def languages(choice):
    """"ara", "eng" or "ara+eng"; Arabic first so mixed lines keep Arabic words."""
    parts = [p for p in str(choice or "ara+eng").split("+") if p]
    if not parts or any(p not in LANGUAGES for p in parts) or len(set(parts)) != len(parts):
        raise OcrError("BadLanguage")
    return "+".join(sorted(parts, key=LANGUAGES.index))


# Output formats are switched on by parameter, not by Tesseract's named config
# files: MoDocs ships no tessdata/configs, and Tesseract ignores a config it
# cannot open and still exits 0.
OUTPUTS = {"pdf": "tessedit_create_pdf", "tsv": "tessedit_create_tsv", "txt": "tessedit_create_txt"}


def run(image, base, langs, outputs, cancelled=None, timeout=PAGE_SECONDS):
    """Recognize one image file into base.<output> for each requested output."""
    exe, data = engine()
    args = [exe, str(image), str(base), "-l", langs, "--psm", "3", "--dpi", str(DPI)]
    if data:
        args += ["--tessdata-dir", data]
    for output in outputs:
        args += ["-c", OUTPUTS[output] + "=1"]
    env = {key: value for key, value in os.environ.items() if key.upper() in ("SYSTEMROOT", "PATH", "TEMP", "TMP")}
    env["OMP_THREAD_LIMIT"] = "1"
    flags = 0x08000000 if os.name == "nt" else 0  # CREATE_NO_WINDOW
    process = subprocess.Popen(args, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                               env=env, creationflags=flags)
    waited = 0.0
    try:
        while True:
            try:
                _, err = process.communicate(timeout=0.25)
                break
            except subprocess.TimeoutExpired:
                waited += 0.25
                if cancelled is not None and cancelled():
                    raise OcrError("Cancelled")
                if waited >= timeout:
                    raise OcrError("OcrTimedOut")
    finally:
        if process.poll() is None:
            process.kill()
            process.wait()
    if process.returncode != 0 or not all(Path("%s.%s" % (base, output)).is_file() for output in outputs):
        raise OcrError("OcrFailed")
    return err


def _pgm(bitmap, target):
    """Write a PDFium grayscale bitmap as a binary PGM, which Tesseract reads
    without any image library in MoDocs."""
    width, height, stride = bitmap.width, bitmap.height, bitmap.stride
    data = ctypes.string_at(ctypes.addressof(bitmap.buffer), stride * height)
    with open(target, "wb") as out:
        out.write(b"P5\n%d %d\n255\n" % (width, height))
        if stride == width:
            out.write(data)
        else:
            for row in range(height):
                out.write(data[row * stride: row * stride + width])


def render(page, target):
    """Render a page as displayed (its rotation applied) at DPI, grayscale."""
    import pypdfium2.raw as raw
    width, height = page.get_size()
    scale = DPI / 72.0
    if width * scale * height * scale > MAX_PIXELS:
        raise OcrError("PageTooLarge")
    bitmap = page.render(scale=scale, grayscale=True, force_bitmap_format=raw.FPDFBitmap_Gray, may_draw_forms=True)
    try:
        _pgm(bitmap, target)
    finally:
        bitmap.close()


def has_text(page):
    text = page.get_textpage()
    try:
        return len(text.get_text_range().strip()) >= TEXT_CHARS
    finally:
        text.close()


BIDI_MARKS = dict.fromkeys(map(ord, "\u200e\u200f\u202a\u202b\u202c\u202d\u202e\u2066\u2067\u2068\u2069"))


def words(tsv_path, min_conf=0):
    """Recognized words from Tesseract TSV in reading order, with pixel boxes
    (left, top, width, height) in the displayed image."""
    found = []
    with open(tsv_path, encoding="utf-8") as reader:
        next(reader, None)
        for row in reader:
            cells = row.rstrip("\n").split("\t")
            if len(cells) < 12 or cells[0] != "5":
                continue
            text = cells[11].translate(BIDI_MARKS).strip()
            if not text or float(cells[10]) < min_conf:
                continue
            left, top, width, height = (int(v) for v in cells[6:10])
            found.append({"text": text, "box": (left, top, width, height),
                          "line": tuple(int(v) for v in cells[1:5])})
    return found


def _to_user(rotation, box, x, y):
    """A displayed point (points from the bottom-left of the page as shown)
    to unrotated user space."""
    x0, y0, x1, y1 = box
    w, h = x1 - x0, y1 - y0
    if rotation == 90:
        return x0 + w - y, y0 + x
    if rotation == 180:
        return x0 + w - x, y0 + h - y
    if rotation == 270:
        return x0 + y, y0 + h - x
    return x0 + x, y0 + y


def add_layer(doc, page, found, rotation, fonts):
    """Invisible, selectable text for each word, fitted to its box and turned
    with the page, in reading order so copied lines read as recognized."""
    import pypdfium2.raw as raw
    import pdf_advanced
    box = [float(v) for v in page.get_mediabox()]
    w, h = box[2] - box[0], box[3] - box[1]
    shown_h = w if rotation in (90, 270) else h
    scale = 72.0 / DPI
    angle = {0: (1, 0), 90: (0, 1), 180: (-1, 0), 270: (0, -1)}[rotation]  # (cos, sin) of the text direction
    for word in found:
        value = word["text"]
        left, top, width, height = word["box"]
        if all(ord(c) < 256 for c in value):
            obj = raw.FPDFPageObj_NewTextObj(doc.raw, b"Helvetica", ctypes.c_float(10))
        else:
            if not fonts:
                fonts.append(pdf_advanced._Font(doc))
            obj = raw.FPDFPageObj_CreateTextObj(doc.raw, fonts[0].handle, ctypes.c_float(10))
        if not obj:
            continue
        # PDFium reads right-to-left runs as stored visually, like other
        # readers, so Arabic words are stored in visual order.
        stored = value[::-1] if any(unicodedata.bidirectional(c) in ("AL", "R") for c in value) else value
        raw.FPDFText_SetText(obj, pdf_advanced.wide(stored))
        try:
            l0, b0, r0, t0 = pdf_advanced._bounds(obj)
        except ValueError:
            raw.FPDFPageObj_Destroy(obj)
            continue
        sx = width * scale / max(r0 - l0, 0.01)
        sy = height * scale / max(t0 - b0, 0.01)
        # Fit at the origin, then rotate with the page, then move into place.
        raw.FPDFPageObj_Transform(obj, sx, 0, 0, sy, -l0 * sx, -b0 * sy)
        c, s = angle
        ux, uy = _to_user(rotation, box, left * scale, shown_h - (top + height) * scale)
        raw.FPDFPageObj_Transform(obj, c, s, -s, c, ux, uy)
        raw.FPDFTextObj_SetTextRenderMode(obj, raw.FPDF_TEXTRENDERMODE_INVISIBLE)
        raw.FPDFPage_InsertObject(page.raw, obj)
    page.gen_content()


def _drop_text(page):
    """Remove Tesseract's own text layer from its image PDF; MoDocs writes a
    layer that keeps word spacing and reading order."""
    import pypdfium2.raw as raw
    for index in reversed(range(raw.FPDFPage_CountObjects(page.raw))):
        obj = raw.FPDFPage_GetObject(page.raw, index)
        if raw.FPDFPageObj_GetType(obj) == raw.FPDF_PAGEOBJ_TEXT:
            raw.FPDFPage_RemoveObject(page.raw, obj)
            raw.FPDFPageObj_Destroy(obj)


def _save(doc, target):
    """Write the result, keeping only the glyphs the text layer uses (the full
    font would add hundreds of kilobytes to every page set)."""
    import io
    import pdf_secure  # pikepdf and fontTools
    buffer = io.BytesIO()
    doc.save(buffer)
    data = pdf_secure.finalize(buffer.getvalue())
    with open(target, "xb") as writer:
        writer.write(data)
        writer.flush()
        os.fsync(writer.fileno())


def ocr_pdf(source, target, langs, progress=None, cancelled=None, force=False):
    """Copy source to target with a text layer on every page that has none.
    Returns {"pages", "recognized", "kept"}. The original is only read;
    encrypted PDFs are refused so their protection is never dropped."""
    import pypdfium2 as pdfium
    import pypdfium2.raw as raw
    langs = languages(langs)
    try:
        document = pdfium.PdfDocument(str(source))
    except pdfium.PdfiumError as error:
        raise OcrError("PasswordProtected" if "password" in str(error).casefold() else "UnreadablePdf") from None
    recognized = kept = 0
    fonts = []
    try:
        if raw.FPDF_GetSecurityHandlerRevision(document.raw) != -1:
            raise OcrError("PasswordProtected")
        count = len(document)
        if count > MAX_PAGES:
            raise OcrError("TooManyPages")
        with tempfile.TemporaryDirectory(prefix="mo-ocr-") as work:
            for index in range(count):
                if cancelled is not None and cancelled():
                    raise OcrError("Cancelled")
                page = document[index]
                try:
                    if not force and has_text(page):
                        kept += 1
                        continue
                    rotation = page.get_rotation() % 360
                    image = Path(work, "%d.pgm" % index)
                    render(page, image)
                    base = Path(work, "%d" % index)
                    run(image, base, langs, ["tsv"], cancelled=cancelled)
                    image.unlink()
                    add_layer(document, page, words(base.with_suffix(".tsv")), rotation, fonts)
                    recognized += 1
                finally:
                    page.close()
                if progress:
                    progress(index + 1, count)
        _save(document, target)
    finally:
        for font in fonts:
            font.close()
        document.close()
    return {"pages": count, "recognized": recognized, "kept": kept}


def ocr_image(source, target, langs, cancelled=None):
    """One image to a one-page searchable PDF that keeps the image as it is."""
    import pypdfium2 as pdfium
    langs = languages(langs)
    if Path(source).suffix.casefold() not in IMAGE_INPUT:
        raise OcrError("UnsupportedImage")
    fonts = []
    with tempfile.TemporaryDirectory(prefix="mo-ocr-") as work:
        base = Path(work, "page")
        run(source, base, langs, ["pdf", "tsv"], cancelled=cancelled)
        document = pdfium.PdfDocument(str(base.with_suffix(".pdf")))
        try:
            page = document[0]
            try:
                _drop_text(page)
                add_layer(document, page, words(base.with_suffix(".tsv")), page.get_rotation() % 360, fonts)
            finally:
                page.close()
            _save(document, target)
        finally:
            for font in fonts:
                font.close()
            document.close()
    return {"pages": 1, "recognized": 1, "kept": 0}


SCAN_PAGES = 500
SCAN_DPI = (50, 1200)


def scan_pdf(pages, target, langs=None, progress=None, cancelled=None):
    """Mo Scan: JPEG pages prepared by the shell (rotated, cropped, straightened,
    enhanced) become one PDF, each page sized from its resolution, then get a
    text layer when langs is given. Returns the page counts."""
    import pypdfium2 as pdfium
    if not pages:
        raise OcrError("NoPages")
    if len(pages) > SCAN_PAGES:
        raise OcrError("TooManyPages")
    if langs is not None:
        languages(langs)
    for page in pages:
        if Path(page["path"]).suffix.casefold() not in (".jpg", ".jpeg"):
            raise OcrError("UnsupportedImage")
        if not SCAN_DPI[0] <= float(page.get("dpi", 300)) <= SCAN_DPI[1]:
            raise OcrError("BadResolution")
    target = Path(target)
    images = target.with_name(target.name + ".pages.pdf") if langs is not None else target
    document = pdfium.PdfDocument.new()
    try:
        for index, item in enumerate(pages):
            if cancelled is not None and cancelled():
                raise OcrError("Cancelled")
            image = pdfium.PdfImage.new(document)
            try:
                image.load_jpeg(str(item["path"]), inline=False)
            except pdfium.PdfiumError:
                image.close()
                raise OcrError("UnreadableImage") from None
            width, height = image.get_px_size()
            scale = 72.0 / float(item.get("dpi", 300))
            image.set_matrix(pdfium.PdfMatrix(width * scale, 0, 0, height * scale, 0, 0))
            page = document.new_page(width * scale, height * scale)
            try:
                page.insert_obj(image)
                page.gen_content()
            finally:
                page.close()
            if progress and langs is None:
                progress(index + 1, len(pages))
        with open(images, "xb") as writer:
            document.save(writer)
            writer.flush()
            os.fsync(writer.fileno())
    except BaseException:
        document.close()
        if images.exists():
            images.unlink()
        raise
    document.close()
    if langs is None:
        return {"pages": len(pages), "recognized": 0, "kept": 0}
    try:
        return ocr_pdf(images, target, langs, progress=progress, cancelled=cancelled, force=True)
    except BaseException:
        if target.exists():
            target.unlink()
        raise
    finally:
        images.unlink()
