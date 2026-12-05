"""Advanced PDFium operations: stamps, page numbers, true redaction, forms,
signature inspection, comment removal, comparison and sensitive-text discovery."""
import ctypes
import difflib
import math
import os
import re
import unicodedata
from pathlib import Path

import pypdfium2 as pdfium
import pypdfium2.raw as raw

import pdf_pages

MAX_STAMP = 200
MAX_FIELD = 4000
MAX_FIELDS = 2000
REDACTION_SCALE = 150 / 72
COMMENT_TYPES = {getattr(raw, "FPDF_ANNOT_" + name) for name in (
    "TEXT", "FREETEXT", "LINE", "SQUARE", "CIRCLE", "POLYGON", "POLYLINE", "HIGHLIGHT", "UNDERLINE",
    "SQUIGGLY", "STRIKEOUT", "STAMP", "CARET", "INK", "POPUP", "FILEATTACHMENT", "SOUND")}

# --- Arabic shaping for stamped text (presentation forms + visual order) ---
_FOUR = {0x0626: 0xFE89, 0x0628: 0xFE8F, 0x062A: 0xFE95, 0x062B: 0xFE99, 0x062C: 0xFE9D, 0x062D: 0xFEA1,
         0x062E: 0xFEA5, 0x0633: 0xFEB1, 0x0634: 0xFEB5, 0x0635: 0xFEB9, 0x0636: 0xFEBD, 0x0637: 0xFEC1,
         0x0638: 0xFEC5, 0x0639: 0xFEC9, 0x063A: 0xFECD, 0x0641: 0xFED1, 0x0642: 0xFED5, 0x0643: 0xFED9,
         0x0644: 0xFEDD, 0x0645: 0xFEE1, 0x0646: 0xFEE5, 0x0647: 0xFEE9, 0x064A: 0xFEF1}
_TWO = {0x0622: 0xFE81, 0x0623: 0xFE83, 0x0624: 0xFE85, 0x0625: 0xFE87, 0x0627: 0xFE8D, 0x0629: 0xFE93,
        0x062F: 0xFEA9, 0x0630: 0xFEAB, 0x0631: 0xFEAD, 0x0632: 0xFEAF, 0x0648: 0xFEED, 0x0649: 0xFEEF}
_LAM_ALEF = {0x0622: 0xFEF5, 0x0623: 0xFEF7, 0x0625: 0xFEF9, 0x0627: 0xFEFB}
_MIRROR = {"(": ")", ")": "(", "[": "]", "]": "[", "{": "}", "}": "{", "<": ">", ">": "<", "«": "»", "»": "«"}


def _joins_next(code):
    return code in _FOUR or code == 0x0640


def _joins(code):
    return code in _FOUR or code in _TWO or code == 0x0640


def _transparent(ch):
    return unicodedata.category(ch) == "Mn"


def _shape(text):
    chars = list(text)
    out = []
    i = 0
    while i < len(chars):
        code = ord(chars[i])
        if not _joins(code) and code != 0x0621:
            out.append(chars[i]); i += 1; continue
        prev = next((ord(c) for c in reversed(chars[:i]) if not _transparent(c)), None)
        nxt_index = next((j for j in range(i + 1, len(chars)) if not _transparent(chars[j])), None)
        nxt = ord(chars[nxt_index]) if nxt_index is not None else None
        joined_before = prev is not None and _joins_next(prev)
        if code == 0x0621:
            out.append("ﺀ"); i += 1; continue
        if code == 0x0644 and nxt in _LAM_ALEF and nxt_index == i + 1:
            out.append(chr(_LAM_ALEF[nxt] + (1 if joined_before else 0))); i += 2; continue
        if code == 0x0640:
            out.append(chars[i]); i += 1; continue
        joined_after = nxt is not None and _joins(nxt) and code in _FOUR
        if code in _TWO:
            out.append(chr(_TWO[code] + (1 if joined_before else 0)))
        else:
            base = _FOUR[code]
            form = 3 if joined_before and joined_after else 1 if joined_before else 2 if joined_after else 0
            out.append(chr(base + form))
        i += 1
    return "".join(out)


def visual(text):
    """Shape Arabic and return display order for a single-line string."""
    if not any(unicodedata.bidirectional(c) in ("R", "AL") for c in text):
        return text
    shaped = _shape(text)
    runs, current, ltr = [], [], None
    for ch in shaped:
        kind = unicodedata.bidirectional(ch)
        strong = True if kind in ("L", "EN", "AN") else False if kind in ("R", "AL") else None
        if strong is None or strong == ltr or ltr is None and strong is None:
            current.append(ch)
            continue
        if current:
            runs.append((ltr, current))
        current, ltr = [ch], strong
    if current:
        runs.append((ltr, current))
    # Neutrals at an LTR run's edges belong to the surrounding RTL text.
    fixed = []
    for is_ltr, run in runs:
        if is_ltr:
            text_run = "".join(run)
            core = text_run.strip(" .,:;-_/()[]")
            lead = text_run[:len(text_run) - len(text_run.lstrip(" .,:;-_/()[]"))]
            tail = text_run[len(lead) + len(core):]
            if lead:
                fixed.append((False, list(lead)))
            fixed.append((True, list(core)))
            if tail:
                fixed.append((False, list(tail)))
        else:
            fixed.append((False, run))
    out = []
    for is_ltr, run in reversed(fixed):
        out.append("".join(run) if is_ltr else "".join(_MIRROR.get(c, c) for c in reversed(run)))
    return "".join(out)


def wide(text):
    """FPDF_WIDESTRING argument; the cast keeps the buffer alive."""
    return ctypes.cast(pdf_pages._widestring(text), ctypes.POINTER(raw.FPDF_WCHAR))


ARABIC_DIGITS = str.maketrans("0123456789", "٠١٢٣٤٥٦٧٨٩")


def find_font():
    candidates = []
    windir = os.environ.get("WINDIR")
    if windir:
        candidates += [Path(windir, "Fonts", name) for name in ("tahoma.ttf", "arial.ttf", "segoeui.ttf")]
    here = Path(__file__).resolve()
    for parent in here.parents:
        candidates.append(parent / "runtime" / "share" / "fonts" / "truetype" / "DejaVuSans.ttf")
    candidates += [Path("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf")]
    for path in candidates:
        if path.is_file() and path.stat().st_size < 30 * 1024 * 1024:
            return path
    raise ValueError("No font for stamping")


class _Font:
    def __init__(self, doc):
        data = find_font().read_bytes()
        self.buffer = (ctypes.c_ubyte * len(data)).from_buffer_copy(data)
        self.handle = raw.FPDFText_LoadFont(doc.raw, self.buffer, len(data), raw.FPDF_FONT_TRUETYPE, 1)
        if not self.handle:
            raise ValueError("Font could not be loaded")

    def close(self):
        raw.FPDFFont_Close(self.handle)


def _bounds(obj):
    l, b, r, t = (ctypes.c_float() for _ in range(4))
    if not raw.FPDFPageObj_GetBounds(obj, l, b, r, t):
        raise ValueError("Object has no bounds")
    return l.value, b.value, r.value, t.value


def _display_box(page):
    l, b, r, t = page.get_cropbox()
    rotation = page.get_rotation() % 360
    w, h = r - l, t - b
    return (l, b, w, h, rotation, (h, w) if rotation in (90, 270) else (w, h))


def _to_user(box, x, y):
    l, b, w, h, rotation, _ = box
    if rotation == 90:
        u, v = w - y, x
    elif rotation == 180:
        u, v = w - x, h - y
    elif rotation == 270:
        u, v = y, h - x
    else:
        u, v = x, y
    return l + u, b + v


def _place_text(doc, page, font, text, size, rgba, x, y, angle):
    """Insert visual-order text centered at display point (x, y)."""
    obj = raw.FPDFPageObj_CreateTextObj(doc.raw, font.handle, ctypes.c_float(size))
    if not obj:
        raise ValueError("Text object failed")
    raw.FPDFText_SetText(obj, wide(visual(text)))
    raw.FPDFPageObj_SetFillColor(obj, *rgba)
    l0, b0, r0, t0 = _bounds(obj)
    box = _display_box(page)
    ux, uy = _to_user(box, x, y)
    theta = math.radians(angle + box[4])
    c, s = math.cos(theta), math.sin(theta)
    raw.FPDFPageObj_Transform(obj, 1, 0, 0, 1, -(l0 + r0) / 2, -(b0 + t0) / 2)
    raw.FPDFPageObj_Transform(obj, c, s, -s, c, ux, uy)
    raw.FPDFPage_InsertObject(page.raw, obj)


def _rgba(color, opacity):
    if not isinstance(color, str) or not re.fullmatch(r"#[0-9a-fA-F]{6}", color):
        raise ValueError("Invalid color")
    alpha = int(round(255 * float(opacity)))
    if not 10 <= alpha <= 255:
        raise ValueError("Invalid opacity")
    return int(color[1:3], 16), int(color[3:5], 16), int(color[5:7], 16), alpha


def watermark(doc, pages, text, size=48, color="#C0392B", opacity=0.25, diagonal=True):
    text = (text or "").strip()
    if not text or len(text) > MAX_STAMP or "\n" in text:
        raise ValueError("Invalid watermark text")
    if not 6 <= float(size) <= 200:
        raise ValueError("Invalid size")
    rgba = _rgba(color, opacity)
    pages = pdf_pages.check_pages(doc, pages)
    font = _Font(doc)
    try:
        for index in pages:
            page = doc[index]
            try:
                width, height = _display_box(page)[5]
                fitted = min(float(size), 1.6 * min(width, height) / max(1, len(text)) * (1.4 if diagonal else 1))
                _place_text(doc, page, font, text, fitted, rgba, width / 2, height / 2, 45 if diagonal else 0)
                if not raw.FPDFPage_GenerateContent(page.raw):
                    raise ValueError("Content generation failed")
            finally:
                page.close()
    finally:
        font.close()


POSITIONS = ("bottom-center", "bottom-left", "bottom-right", "top-center", "top-left", "top-right")
FORMATS = {"n": "{n}", "n-of": "{n} / {total}", "dash": "- {n} -", "page-n": "Page {n}", "page-n-ar": "صفحة {n}",
           "page-n-of-ar": "صفحة {n} من {total}"}


def number_pages(doc, pages, style="n-of", digits="latin", position="bottom-center", start=1, size=11):
    if style not in FORMATS or digits not in ("latin", "arabic") or position not in POSITIONS:
        raise ValueError("Invalid numbering")
    start = int(start)
    if not 1 <= start <= 100000 or not 6 <= float(size) <= 48:
        raise ValueError("Invalid numbering")
    pages = pdf_pages.check_pages(doc, pages)
    total = start + len(pages) - 1
    font = _Font(doc)
    try:
        for offset, index in enumerate(pages):
            page = doc[index]
            try:
                width, height = _display_box(page)[5]
                label = FORMATS[style].format(n=start + offset, total=total)
                if digits == "arabic":
                    label = label.translate(ARABIC_DIGITS)
                margin = max(18.0, float(size) * 2)
                vertical, horizontal = position.split("-")
                y = margin if vertical == "bottom" else height - margin
                x = {"center": width / 2, "left": margin * 2, "right": width - margin * 2}[horizontal]
                _place_text(doc, page, font, label, float(size), (0, 0, 0, 255), x, y, 0)
                if not raw.FPDFPage_GenerateContent(page.raw):
                    raise ValueError("Content generation failed")
            finally:
                page.close()
    finally:
        font.close()


MAX_STAMP_PIXELS = 4096 * 4096


def read_stamp(path):
    """Read a MoDocs raw BGRA stamp: b'MOIMG1', uint32 width, uint32 height, rows."""
    data = Path(path).read_bytes()
    if len(data) < 14 or data[:6] != b"MOIMG1":
        raise ValueError("Invalid stamp image")
    width, height = int.from_bytes(data[6:10], "little"), int.from_bytes(data[10:14], "little")
    if not (0 < width <= 4096 and 0 < height <= 4096) or len(data) != 14 + width * height * 4:
        raise ValueError("Invalid stamp image")
    return width, height, data[14:]


def stamp_image(doc, index, corners, path):
    """Place a transparent BGRA image so it appears upright in the given
    user-space corners (bottom-left, bottom-right, top-left)."""
    width, height, pixels = read_stamp(path)
    (x0, y0), (x1, y1), (x2, y2) = corners
    if abs((x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0)) < 4:
        raise ValueError("Stamp area too small")
    pdf_pages.check_pages(doc, [index])
    page = doc[index]
    buffer = (ctypes.c_ubyte * len(pixels)).from_buffer_copy(pixels)
    bitmap = raw.FPDFBitmap_CreateEx(width, height, raw.FPDFBitmap_BGRA, buffer, width * 4)
    try:
        image = raw.FPDFPageObj_NewImageObj(doc.raw)
        pages = (raw.FPDF_PAGE * 1)(page.raw)
        if not bitmap or not image or not raw.FPDFImageObj_SetBitmap(pages, 1, image, bitmap):
            raise ValueError("Stamp could not be placed")
        raw.FPDFImageObj_SetMatrix(image, x1 - x0, y1 - y0, x2 - x0, y2 - y0, x0, y0)
        raw.FPDFPage_InsertObject(page.raw, image)
        if not raw.FPDFPage_GenerateContent(page.raw):
            raise ValueError("Content generation failed")
    finally:
        if bitmap:
            raw.FPDFBitmap_Destroy(bitmap)
        page.close()


# --- True redaction ---

def _intersects(a, b):
    return a[0] < b[2] and b[0] < a[2] and a[1] < b[3] and b[1] < a[3]


def text_boxes(doc, index, start, end):
    """User-space rectangles covering logical characters [start, end)."""
    page = doc[index]
    try:
        return [list(r) for r in pdf_pages._text_rects(page, start, end)]
    finally:
        page.close()


def _address(handle):
    return ctypes.cast(handle, ctypes.c_void_p).value


def _surviving_runs(page, areas, removed):
    """Characters of removed text objects that lie outside every area, grouped
    into runs (same object, consecutive) with their union box."""
    text = raw.FPDFText_LoadPage(page.raw)
    runs = []
    try:
        current = None
        l, r, b, t = (ctypes.c_double() for _ in range(4))
        for i in range(min(raw.FPDFText_CountChars(text), 60000)):
            owner = _address(raw.FPDFText_GetTextObject(text, i))
            if owner not in removed or raw.FPDFText_IsGenerated(text, i) == 1:
                current = None
                continue
            code = raw.FPDFText_GetUnicode(text, i)
            if not raw.FPDFText_GetCharBox(text, i, l, r, b, t):
                current = None
                continue
            box = (l.value, b.value, r.value, t.value)
            if any(_intersects(box, a) for a in areas):
                current = None
                continue
            if current is None or current["owner"] != owner:
                current = dict(owner=owner, chars=[], box=None)
                runs.append(current)
            current["chars"].append(chr(code) if 0 < code < 0x110000 else " ")
            if not chr(code).isspace() and box[2] > box[0] and box[3] > box[1]:
                old = current["box"]
                current["box"] = box if old is None else (min(old[0], box[0]), min(old[1], box[1]),
                                                          max(old[2], box[2]), max(old[3], box[3]))
    finally:
        raw.FPDFText_ClosePage(text)
    return [("".join(run["chars"]).strip(), run["box"]) for run in runs if run["box"] and "".join(run["chars"]).strip()]


def _invisible_text(doc, page, fonts, value, box):
    """Searchable, invisible text fitted to box; visible pixels come from the raster."""
    if all(ord(c) < 256 for c in value):
        obj = raw.FPDFPageObj_NewTextObj(doc.raw, b"Helvetica", ctypes.c_float(10))
    else:
        if not fonts:
            fonts.append(_Font(doc))
        obj = raw.FPDFPageObj_CreateTextObj(doc.raw, fonts[0].handle, ctypes.c_float(10))
    if not obj:
        return
    raw.FPDFText_SetText(obj, wide(value))
    try:
        l0, b0, r0, t0 = _bounds(obj)
    except ValueError:
        raw.FPDFPageObj_Destroy(obj)
        return
    left, bottom, right, top = box
    sx, sy = (right - left) / max(r0 - l0, 0.01), (top - bottom) / max(t0 - b0, 0.01)
    raw.FPDFPageObj_Transform(obj, sx, 0, 0, sy, left - l0 * sx, bottom - b0 * sy)
    raw.FPDFTextObj_SetTextRenderMode(obj, raw.FPDF_TEXTRENDERMODE_INVISIBLE)
    raw.FPDFPage_InsertObject(page.raw, obj)


def redact(doc, index, rects):
    """Irreversibly remove content under rects (user space [l, b, r, t]).

    The page is rebuilt from a raster with the areas painted black. Text that
    does not touch any area stays as invisible, searchable text. Text objects
    touching an area are removed; their characters outside every area are
    re-added as invisible text so the rest of the line stays searchable. All
    vector paths, images and form XObjects are removed (they survive only as
    raster pixels). Annotations touching an area are removed."""
    if not isinstance(rects, list) or not 1 <= len(rects) <= 500:
        raise ValueError("Invalid redaction areas")
    areas = []
    for rect in rects:
        l, b, r, t = (float(v) for v in rect)
        if not (r > l and t > b):
            raise ValueError("Invalid redaction area")
        areas.append((l, b, r, t))
    pdf_pages.check_pages(doc, [index])
    page = doc[index]
    try:
        rotation = page.get_rotation()
        page.set_rotation(0)
        cl, cb, cr, ct = page.get_cropbox()
        bitmap = page.render(scale=REDACTION_SCALE, force_bitmap_format=raw.FPDFBitmap_BGR, may_draw_forms=False,
                             draw_annots=False, fill_color=(255, 255, 255, 255))
        try:
            for l, b, r, t in areas:
                x0 = max(0, int(math.floor((l - cl) * REDACTION_SCALE)) - 1)
                y0 = max(0, int(math.floor((ct - t) * REDACTION_SCALE)) - 1)
                x1 = min(bitmap.width, int(math.ceil((r - cl) * REDACTION_SCALE)) + 1)
                y1 = min(bitmap.height, int(math.ceil((ct - b) * REDACTION_SCALE)) + 1)
                if x1 > x0 and y1 > y0:
                    raw.FPDFBitmap_FillRect(bitmap.raw, x0, y0, x1 - x0, y1 - y0, 0xFF000000)
            removed = set()
            for slot in range(raw.FPDFPage_CountObjects(page.raw)):
                obj = raw.FPDFPage_GetObject(page.raw, slot)
                if raw.FPDFPageObj_GetType(obj) == raw.FPDF_PAGEOBJ_TEXT:
                    try:
                        if any(_intersects(_bounds(obj), a) for a in areas):
                            removed.add(_address(obj))
                    except ValueError:
                        removed.add(_address(obj))
            survivors = _surviving_runs(page, areas, removed)
            for slot in reversed(range(raw.FPDFPage_CountObjects(page.raw))):
                obj = raw.FPDFPage_GetObject(page.raw, slot)
                keep = raw.FPDFPageObj_GetType(obj) == raw.FPDF_PAGEOBJ_TEXT and _address(obj) not in removed
                if keep:
                    raw.FPDFTextObj_SetTextRenderMode(obj, raw.FPDF_TEXTRENDERMODE_INVISIBLE)
                elif raw.FPDFPage_RemoveObject(page.raw, obj):
                    raw.FPDFPageObj_Destroy(obj)
            image = raw.FPDFPageObj_NewImageObj(doc.raw)
            pages = (raw.FPDF_PAGE * 1)(page.raw)
            if not image or not raw.FPDFImageObj_SetBitmap(pages, 1, image, bitmap.raw):
                raise ValueError("Raster could not be placed")
            raw.FPDFImageObj_SetMatrix(image, ctypes.c_double(cr - cl), ctypes.c_double(0), ctypes.c_double(0),
                                       ctypes.c_double(ct - cb), ctypes.c_double(cl), ctypes.c_double(cb))
            raw.FPDFPage_InsertObject(page.raw, image)
            fonts = []
            try:
                for value, box in survivors:
                    _invisible_text(doc, page, fonts, value, box)
            finally:
                for font in fonts:
                    font.close()
        finally:
            bitmap.close()
        for slot in reversed(range(raw.FPDFPage_GetAnnotCount(page.raw))):
            annot = raw.FPDFPage_GetAnnot(page.raw, slot)
            try:
                rect = raw.FS_RECTF()
                hit = raw.FPDFAnnot_GetRect(annot, rect) and any(
                    _intersects((min(rect.left, rect.right), min(rect.bottom, rect.top),
                                 max(rect.left, rect.right), max(rect.bottom, rect.top)), a) for a in areas)
            finally:
                raw.FPDFPage_CloseAnnot(annot)
            if hit:
                raw.FPDFPage_RemoveAnnot(page.raw, slot)
        if not raw.FPDFPage_GenerateContent(page.raw):
            raise ValueError("Content generation failed")
        page.set_rotation(rotation)
    finally:
        page.close()


def find_all(doc, query, limit=2000):
    """Logical-text matches as (page, start, end); case-insensitive."""
    query = (query or "").strip()
    if not query or len(query) > 200:
        raise ValueError("Invalid search")
    folded = query.casefold()
    found = []
    for index in range(len(doc)):
        page = doc[index]
        try:
            text = page.get_textpage()
            try:
                value = text.get_text_range()
            finally:
                text.close()
        finally:
            page.close()
        at = value.casefold().find(folded)
        while at >= 0 and len(found) < limit:
            found.append((index, at, at + len(query)))
            at = value.casefold().find(folded, at + 1)
    return found


# --- Sensitive-text discovery (Mo Privacy Shield) ---
_NORMALIZE = str.maketrans("٠١٢٣٤٥٦٧٨٩۰۱۲۳۴۵۶۷۸۹", "01234567890123456789")
PATTERNS = {
    "email": re.compile(r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}"),
    "phone": re.compile(r"(?<![\d])(?:\+?20[\s-]?)?0?1[0125][\s-]?\d{4}[\s-]?\d{4}(?![\d])|(?<![\d])\+\d{1,3}[\s-]?\d{2,4}[\s-]?\d{3,4}[\s-]?\d{3,4}(?![\d])"),
    "national-id": re.compile(r"(?<![\d])[23]\d{13}(?![\d])"),
    "card": re.compile(r"(?<![\d])(?:\d[ -]?){12,18}\d(?![\d])"),
    "iban": re.compile(r"\b[A-Z]{2}\d{2}(?:\s?[A-Z0-9]{4}){3,7}(?:\s?[A-Z0-9]{1,4})?\b"),
}


def _luhn(digits):
    total = 0
    for position, digit in enumerate(reversed(digits)):
        value = int(digit) * (2 if position % 2 else 1)
        total += value - 9 if value > 9 else value
    return total % 10 == 0


def sensitive(doc, limit=500):
    found = []
    for index in range(len(doc)):
        page = doc[index]
        try:
            text = page.get_textpage()
            try:
                value = text.get_text_range().translate(_NORMALIZE)
            finally:
                text.close()
        finally:
            page.close()
        for kind, pattern in PATTERNS.items():
            for match in pattern.finditer(value):
                if kind == "card" and not _luhn(re.sub(r"\D", "", match.group())):
                    continue
                if any(f["page"] == index and f["start"] <= match.start() < f["end"] for f in found):
                    continue
                found.append(dict(page=index, kind=kind, start=match.start(), end=match.end(),
                                  sample=_mask(match.group())))
                if len(found) >= limit:
                    return found
    return found


def _mask(value):
    keep = re.sub(r"\s", "", value)
    return keep[:2] + "•" * max(0, len(keep) - 4) + keep[-2:] if len(keep) > 4 else "•" * len(keep)


def comment_count(doc):
    total = 0
    for index in range(len(doc)):
        page = doc[index]
        try:
            for slot in range(raw.FPDFPage_GetAnnotCount(page.raw)):
                annot = raw.FPDFPage_GetAnnot(page.raw, slot)
                try:
                    total += raw.FPDFAnnot_GetSubtype(annot) in COMMENT_TYPES
                finally:
                    raw.FPDFPage_CloseAnnot(annot)
        finally:
            page.close()
    return total


def remove_comments(doc):
    removed = 0
    for index in range(len(doc)):
        page = doc[index]
        try:
            for slot in reversed(range(raw.FPDFPage_GetAnnotCount(page.raw))):
                annot = raw.FPDFPage_GetAnnot(page.raw, slot)
                try:
                    hit = raw.FPDFAnnot_GetSubtype(annot) in COMMENT_TYPES
                finally:
                    raw.FPDFPage_CloseAnnot(annot)
                if hit and raw.FPDFPage_RemoveAnnot(page.raw, slot):
                    removed += 1
        finally:
            page.close()
    return removed


# --- Forms (PDFium form environment must be initialized at load) ---

def _annot_string(getter, *args):
    size = getter(*args, None, 0)
    if size <= 2:
        return ""
    buffer = ctypes.create_string_buffer(size)
    getter(*args, ctypes.cast(buffer, ctypes.POINTER(raw.FPDF_WCHAR)), size)
    return buffer.raw[:size - 2].decode("utf-16-le", "replace")


KINDS = {raw.FPDF_FORMFIELD_TEXTFIELD: "text", raw.FPDF_FORMFIELD_CHECKBOX: "checkbox",
         raw.FPDF_FORMFIELD_RADIOBUTTON: "radio", raw.FPDF_FORMFIELD_COMBOBOX: "combo",
         raw.FPDF_FORMFIELD_LISTBOX: "list", raw.FPDF_FORMFIELD_PUSHBUTTON: "button",
         raw.FPDF_FORMFIELD_SIGNATURE: "signature"}


def _form(doc):
    if not doc.formenv:
        raise ValueError("Forms not initialized")
    return doc.formenv.raw


def fields(doc):
    form = _form(doc)
    found = []
    for index in range(len(doc)):
        page = doc[index]
        try:
            for slot in range(raw.FPDFPage_GetAnnotCount(page.raw)):
                annot = raw.FPDFPage_GetAnnot(page.raw, slot)
                try:
                    if raw.FPDFAnnot_GetSubtype(annot) != raw.FPDF_ANNOT_WIDGET:
                        continue
                    kind = KINDS.get(raw.FPDFAnnot_GetFormFieldType(form, annot), "other")
                    entry = dict(page=index, slot=slot, kind=kind,
                                 name=_annot_string(raw.FPDFAnnot_GetFormFieldName, form, annot),
                                 value=_annot_string(raw.FPDFAnnot_GetFormFieldValue, form, annot),
                                 readonly=bool(raw.FPDFAnnot_GetFormFieldFlags(form, annot) & 1))
                    if kind in ("checkbox", "radio"):
                        entry["checked"] = bool(raw.FPDFAnnot_IsChecked(form, annot))
                        entry["export"] = _annot_string(raw.FPDFAnnot_GetFormFieldExportValue, form, annot)
                    if kind in ("combo", "list"):
                        entry["options"] = [_annot_string(raw.FPDFAnnot_GetOptionLabel, form, annot, i)
                                            for i in range(min(200, raw.FPDFAnnot_GetOptionCount(form, annot)))]
                    found.append(entry)
                    if len(found) >= MAX_FIELDS:
                        return found
                finally:
                    raw.FPDFPage_CloseAnnot(annot)
        finally:
            page.close()
    return found


def set_field(doc, index, slot, value):
    form = _form(doc)
    pdf_pages.check_pages(doc, [index])
    page = doc[index]
    try:
        if not 0 <= slot < raw.FPDFPage_GetAnnotCount(page.raw):
            raise ValueError("Invalid field")
        annot = raw.FPDFPage_GetAnnot(page.raw, slot)
        try:
            if raw.FPDFAnnot_GetSubtype(annot) != raw.FPDF_ANNOT_WIDGET:
                raise ValueError("Invalid field")
            if raw.FPDFAnnot_GetFormFieldFlags(form, annot) & 1:
                raise ValueError("Field is read-only")
            kind = KINDS.get(raw.FPDFAnnot_GetFormFieldType(form, annot))
            if not raw.FORM_SetFocusedAnnot(form, annot):
                raise ValueError("Field cannot be focused")
            try:
                if kind == "text":
                    if not isinstance(value, str) or len(value) > MAX_FIELD:
                        raise ValueError("Invalid value")
                    raw.FORM_SelectAllText(form, page.raw)
                    raw.FORM_ReplaceSelection(form, page.raw, wide(value))
                elif kind in ("checkbox", "radio"):
                    if bool(value) != bool(raw.FPDFAnnot_IsChecked(form, annot)):
                        raw.FORM_OnChar(form, page.raw, 0x20, 0)
                elif kind in ("combo", "list"):
                    count = raw.FPDFAnnot_GetOptionCount(form, annot)
                    if not isinstance(value, int) or not 0 <= value < count:
                        raise ValueError("Invalid option")
                    if not raw.FORM_SetIndexSelected(form, page.raw, value, True):
                        raise ValueError("Option not selected")
                else:
                    raise ValueError("Unsupported field")
            finally:
                raw.FORM_ForceToKillFocus(form)
        finally:
            raw.FPDFPage_CloseAnnot(annot)
    finally:
        page.close()


# --- Signatures ---

def _der(data):
    """Trim placeholder padding using the DER length of the outer SEQUENCE."""
    if len(data) < 2 or data[0] != 0x30:
        return b""
    first = data[1]
    if first < 0x80:
        total = 2 + first
    else:
        count = first & 0x7F
        if not 1 <= count <= 4 or len(data) < 2 + count:
            return b""
        total = 2 + count + int.from_bytes(data[2:2 + count], "big")
    return data[:total] if total <= len(data) else b""

def signatures(doc):
    found = []
    for slot in range(raw.FPDF_GetSignatureCount(doc.raw)):
        sig = raw.FPDF_GetSignatureObject(doc.raw, slot)
        size = raw.FPDFSignatureObj_GetContents(sig, None, 0)
        contents = ctypes.create_string_buffer(size)
        raw.FPDFSignatureObj_GetContents(sig, contents, size)
        count = raw.FPDFSignatureObj_GetByteRange(sig, None, 0)
        ranges = (ctypes.c_int * count)()
        raw.FPDFSignatureObj_GetByteRange(sig, ranges, count)
        size = raw.FPDFSignatureObj_GetSubFilter(sig, None, 0)
        subfilter = ctypes.create_string_buffer(size)
        raw.FPDFSignatureObj_GetSubFilter(sig, subfilter, size)
        size = raw.FPDFSignatureObj_GetTime(sig, None, 0)
        when = ctypes.create_string_buffer(max(size, 1))
        raw.FPDFSignatureObj_GetTime(sig, when, size)
        reason = _annot_string(raw.FPDFSignatureObj_GetReason, sig)
        found.append(dict(contents=_der(contents.raw), ranges=list(ranges),
                          subfilter=subfilter.value.decode("ascii", "replace"),
                          time=when.value.decode("ascii", "replace"), reason=reason))
    return found


# --- Comparison (Mo Smart Compare) ---

def _page_text(doc, index):
    page = doc[index]
    try:
        text = page.get_textpage()
        try:
            return text.get_text_range()
        finally:
            text.close()
    finally:
        page.close()


def _thumbnail(doc, index, size=(96, 128)):
    page = doc[index]
    try:
        w, h = page.get_size()
        scale = min(size[0] / w, size[1] / h)
        bitmap = page.render(scale=scale, grayscale=True, force_bitmap_format=raw.FPDFBitmap_Gray, may_draw_forms=True)
        try:
            data = bytes(ctypes.string_at(ctypes.addressof(bitmap.buffer), bitmap.stride * bitmap.height))
            return bitmap.width, bitmap.height, bitmap.stride, data
        finally:
            bitmap.close()
    finally:
        page.close()


def _visual_difference(a, b):
    if a[0] != b[0] or a[1] != b[1]:
        return 1.0
    width, height, stride_a, data_a = a
    stride_b, data_b = b[2], b[3]
    changed = 0
    for row in range(height):
        ra, rb = data_a[row * stride_a: row * stride_a + width], data_b[row * stride_b: row * stride_b + width]
        changed += sum(1 for x, y in zip(ra, rb) if abs(x - y) > 48)
    return changed / float(width * height)


def compare(doc, other, max_changes=400):
    pages = []
    changes = []
    for index in range(max(len(doc), len(other))):
        if index >= len(doc) or index >= len(other):
            pages.append(dict(page=index, status="added" if index >= len(doc) else "removed", visual=1.0))
            continue
        left, right = _page_text(doc, index), _page_text(other, index)
        words_a, words_b = left.split(), right.split()
        matcher = difflib.SequenceMatcher(None, words_a, words_b, autojunk=False)
        page_changes = 0
        for tag, a0, a1, b0, b1 in matcher.get_opcodes():
            if tag == "equal":
                continue
            page_changes += 1
            if len(changes) < max_changes:
                changes.append(dict(page=index, kind=tag, before=" ".join(words_a[a0:a1])[:300],
                                    after=" ".join(words_b[b0:b1])[:300]))
        difference = _visual_difference(_thumbnail(doc, index), _thumbnail(other, index))
        status = "same" if page_changes == 0 and difference < 0.002 else "changed"
        pages.append(dict(page=index, status=status, text_changes=page_changes, visual=round(difference, 4)))
    return dict(pages=pages, changes=changes)


def extract_text(doc):
    parts = []
    for index in range(len(doc)):
        parts.append("--- %d ---\n%s" % (index + 1, _page_text(doc, index).replace("\r\n", "\n")))
    return "\n\n".join(parts) + "\n"
