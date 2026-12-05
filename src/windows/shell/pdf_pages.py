"""Page organization, assembly and annotations for the private PDF worker.

Every operation works on the worker's in-memory document. Outputs are
published only through session_files.save_copy/update_owned_copy, so an
original PDF is never written in place.
"""
import ctypes
import io
import stat
from pathlib import Path

import pypdfium2 as pdfium
import pypdfium2.raw as raw

MAX_PAGES = 5000
MAX_SELECTION = 5000
MAX_RECTS = 2000
MAX_NOTE = 4000
MAX_HISTORY = 20
MAX_HISTORY_BYTES = 256 * 1024**2
MAX_INPUT = 100 * 1024**2
COLORS = {"yellow": (255, 230, 0), "green": (120, 220, 120), "blue": (120, 190, 255), "pink": (255, 150, 200)}


def check_pages(doc, pages, allow_all=True):
    if not isinstance(pages, list) or not 1 <= len(pages) <= MAX_SELECTION:
        raise ValueError("Invalid page selection")
    if any(type(p) is not int or not 0 <= p < len(doc) for p in pages) or len(set(pages)) != len(pages):
        raise ValueError("Invalid page selection")
    if not allow_all and len(pages) >= len(doc):
        raise ValueError("Keep at least one page")
    return pages


def describe(doc):
    pages = []
    for index in range(len(doc)):
        page = doc[index]
        try:
            width, height = page.get_size()
            pages.append(dict(width=round(width, 2), height=round(height, 2), rotation=page.get_rotation(),
                              annotations=raw.FPDFPage_GetAnnotCount(page.raw)))
        finally:
            page.close()
    return pages


def rotate(doc, pages, delta):
    if delta not in (90, 180, 270, -90):
        raise ValueError("Invalid rotation")
    for index in check_pages(doc, pages):
        page = doc[index]
        try:
            page.set_rotation((page.get_rotation() + delta) % 360)
        finally:
            page.close()


def delete(doc, pages):
    for index in sorted(check_pages(doc, pages, allow_all=False), reverse=True):
        doc.del_page(index)


def move(doc, pages, destination):
    """Move the selected pages, in ascending order, to start at destination.

    destination is the index of the first moved page in the resulting document.
    """
    pages = sorted(check_pages(doc, pages, allow_all=False))
    if type(destination) is not int or not 0 <= destination <= len(doc) - len(pages):
        raise ValueError("Invalid destination")
    indices = (ctypes.c_int * len(pages))(*pages)
    if not raw.FPDF_MovePages(doc.raw, indices, len(pages), destination):
        raise ValueError("Move failed")


def open_input(path):
    """Open another local PDF from a bounded in-memory copy (no file lock)."""
    from session_files import local_path
    source = local_path(path)
    if source.suffix.lower() != ".pdf":
        raise ValueError("Expected a PDF")
    info = source.lstat()
    if not stat.S_ISREG(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError("Expected a regular input")
    if not 0 < info.st_size <= MAX_INPUT:
        raise ValueError("Input outside size budget")
    data = source.read_bytes()
    if len(data) > MAX_INPUT or not data.startswith(b"%PDF-"):
        raise ValueError("Expected a PDF")
    other = pdfium.PdfDocument(data)
    if not 1 <= len(other) <= MAX_PAGES:
        other.close()
        raise ValueError("Input outside page budget")
    return other


def insert(doc, other, at):
    if type(at) is not int or not 0 <= at <= len(doc):
        raise ValueError("Invalid insertion point")
    if len(doc) + len(other) > MAX_PAGES:
        raise ValueError("Result exceeds page budget")
    doc.import_pages(other, index=at)


def extract(doc, pages):
    result = pdfium.PdfDocument.new()
    result.import_pages(doc, pages=check_pages(doc, pages))
    return result


def split_ranges(doc, ranges):
    if not isinstance(ranges, list) or not 1 <= len(ranges) <= 500:
        raise ValueError("Invalid ranges")
    out = []
    for item in ranges:
        if (not isinstance(item, list) or len(item) != 2 or any(type(v) is not int for v in item)
                or not 0 <= item[0] <= item[1] < len(doc)):
            raise ValueError("Invalid ranges")
        out.append(list(range(item[0], item[1] + 1)))
    return out


def load(data, password=None):
    """Open an editable document with the PDFium form environment ready."""
    doc = pdfium.PdfDocument(data, password=password)
    try:
        doc.init_forms()
    except Exception:
        doc.close()
        raise
    return doc


def to_bytes(doc):
    buffer = io.BytesIO()
    doc.save(buffer)
    data = buffer.getvalue()
    if len(data) > MAX_INPUT:
        raise ValueError("Output outside size budget")
    return data


def write(doc, target):
    with open(target, "wb") as stream:
        stream.write(to_bytes(doc))


def _widestring(text):
    return ctypes.create_string_buffer((text + "\0").encode("utf-16-le"))


def _text_rects(page, start, end):
    """Merge PDFium character boxes of native indices [start, end) into line rectangles."""
    text = page.get_textpage()
    try:
        count = text.count_chars()
        if not 0 <= start < end <= count or end - start > 20000:
            raise ValueError("Invalid text range")
        rects = []
        for index in range(start, end):
            left, bottom, right, top = text.get_charbox(index)
            if right <= left or top <= bottom:
                continue
            last = rects[-1] if rects else None
            overlap = min(last[3], top) - max(last[1], bottom) if last else 0
            span = max(last[3] - last[1], top - bottom) if last else 0
            # Same line: vertical overlap, and horizontally adjacent within a few glyph heights.
            if last and overlap > 0.4 * min(last[3] - last[1], top - bottom) \
                    and left <= last[2] + 3 * span and right >= last[0] - 3 * span:
                rects[-1] = [min(last[0], left), min(last[1], bottom), max(last[2], right), max(last[3], top)]
            else:
                rects.append([left, bottom, right, top])
        if not rects:
            raise ValueError("No visible text in range")
        return rects[:MAX_RECTS]
    finally:
        text.close()


def highlight(doc, index, start, end, color="yellow"):
    if type(index) is not int or not 0 <= index < len(doc) or color not in COLORS:
        raise ValueError("Invalid highlight")
    page = doc[index]
    try:
        rects = _text_rects(page, start, end)
        annot = raw.FPDFPage_CreateAnnot(page.raw, raw.FPDF_ANNOT_HIGHLIGHT)
        if not annot:
            raise ValueError("Highlight failed")
        try:
            r, g, b = COLORS[color]
            if not raw.FPDFAnnot_SetColor(annot, raw.FPDFANNOT_COLORTYPE_Color, r, g, b, 255):
                raise ValueError("Highlight failed")
            for left, bottom, right, top in rects:
                quad = raw.FS_QUADPOINTSF(left, top, right, top, left, bottom, right, bottom)
                if not raw.FPDFAnnot_AppendAttachmentPoints(annot, quad):
                    raise ValueError("Highlight failed")
            bounds = raw.FS_RECTF(min(r[0] for r in rects), max(r[3] for r in rects),
                                  max(r[2] for r in rects), min(r[1] for r in rects))
            raw.FPDFAnnot_SetRect(annot, bounds)
            raw.FPDFAnnot_SetFlags(annot, raw.FPDF_ANNOT_FLAG_PRINT)
        finally:
            raw.FPDFPage_CloseAnnot(annot)
        return len(rects)
    finally:
        page.close()


def note(doc, index, x, y, contents):
    """Add a sticky note at PDF point (x, y) of the unrotated page."""
    if type(index) is not int or not 0 <= index < len(doc):
        raise ValueError("Invalid note")
    if not isinstance(contents, str) or not contents.strip() or len(contents) > MAX_NOTE:
        raise ValueError("Invalid note")
    page = doc[index]
    try:
        x0, y0, width, height = page.get_mediabox()
        if not (isinstance(x, (int, float)) and isinstance(y, (int, float)) and x0 <= x <= width and y0 <= y <= height):
            raise ValueError("Invalid note position")
        annot = raw.FPDFPage_CreateAnnot(page.raw, raw.FPDF_ANNOT_TEXT)
        if not annot:
            raise ValueError("Note failed")
        try:
            left, top = min(x, width - 20), max(y, y0 + 20)
            raw.FPDFAnnot_SetRect(annot, raw.FS_RECTF(left, top, left + 20, top - 20))
            raw.FPDFAnnot_SetColor(annot, raw.FPDFANNOT_COLORTYPE_Color, 255, 210, 0, 255)
            if not raw.FPDFAnnot_SetStringValue(annot, b"Contents", ctypes.cast(_widestring(contents), raw.FPDF_WIDESTRING)):
                raise ValueError("Note failed")
            raw.FPDFAnnot_SetFlags(annot, raw.FPDF_ANNOT_FLAG_PRINT)
        finally:
            raw.FPDFPage_CloseAnnot(annot)
    finally:
        page.close()


def annotations(doc, index):
    page = doc[index]
    try:
        found = []
        for slot in range(raw.FPDFPage_GetAnnotCount(page.raw)):
            annot = raw.FPDFPage_GetAnnot(page.raw, slot)
            try:
                kind = raw.FPDFAnnot_GetSubtype(annot)
                size = raw.FPDFAnnot_GetStringValue(annot, b"Contents", None, 0)
                contents = ""
                if size > 2:
                    buffer = ctypes.create_string_buffer(size)
                    raw.FPDFAnnot_GetStringValue(annot, b"Contents", ctypes.cast(buffer, ctypes.POINTER(raw.FPDF_WCHAR)), size)
                    contents = buffer.raw[:size - 2].decode("utf-16-le")
                kinds = {raw.FPDF_ANNOT_HIGHLIGHT: "highlight", raw.FPDF_ANNOT_TEXT: "note"}
                found.append(dict(kind=kinds.get(kind, "other"), contents=contents))
            finally:
                raw.FPDFPage_CloseAnnot(annot)
        return found
    finally:
        page.close()


def remove_annotation(doc, index, slot):
    if type(index) is not int or not 0 <= index < len(doc):
        raise ValueError("Invalid annotation")
    page = doc[index]
    try:
        if type(slot) is not int or not 0 <= slot < raw.FPDFPage_GetAnnotCount(page.raw) \
                or not raw.FPDFPage_RemoveAnnot(page.raw, slot):
            raise ValueError("Invalid annotation")
    finally:
        page.close()


class History:
    """Bounded undo/redo of whole-document states kept in memory."""

    def __init__(self):
        self.undo, self.redo = [], []

    def checkpoint(self, doc):
        self.undo.append(to_bytes(doc))
        del self.undo[:-MAX_HISTORY]
        while len(self.undo) > 1 and sum(map(len, self.undo)) > MAX_HISTORY_BYTES:
            del self.undo[0]
        self.redo.clear()

    def step(self, doc, back):
        source, target = (self.undo, self.redo) if back else (self.redo, self.undo)
        if not source:
            return doc
        target.append(to_bytes(doc))
        data = source.pop()
        doc.close()
        return load(data)
