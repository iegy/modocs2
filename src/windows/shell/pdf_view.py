"""Private per-document PDFium worker. Forms are filled only through explicit commands; no action dispatch."""
import ctypes
import json
import math
import re
import unicodedata
from pathlib import Path
import struct
import sys

import pypdfium2 as pdfium
import pypdfium2.raw as raw

import pdf_advanced
import pdf_pages
import pdf_secure

from session_files import snapshot
from worker import contain_process_tree


def logical_text(text):
    value = text.get_text_range()
    count = text.count_chars()
    if count > 60000:
        raise ValueError("Page text exceeds budget")
    if len(value) != count:
        # PDFium may expose a different native character count for ligatures
        # or surrogate pairs. Keep each extracted scalar tied to its source.
        chunks = [text.get_text_range(i, 1) for i in range(count)]
        value = "".join(chunks)
        native = [i for i, chunk in enumerate(chunks) for _ in chunk]
    else:
        native = list(range(count))
    order = []
    offset = 0
    try:
        rotation = text.page.get_rotation() % 360
    except Exception:  # noqa: BLE001 - a bare text page reads as upright
        rotation = 0
    # Horizontal position as shown on screen (larger is further right), and
    # the line coordinate, for each page rotation.
    across, along = {0: (lambda b: b[0], lambda b: b[1]), 90: (lambda b: b[1], lambda b: b[0]),
                     180: (lambda b: -b[0], lambda b: b[1]), 270: (lambda b: -b[1], lambda b: b[0])}[rotation]
    for line in value.splitlines(keepends=True):
        words = list(re.finditer(r"\S+", line))
        arabic = [any(unicodedata.bidirectional(c) == "AL" for c in word.group()) for word in words]
        pure = all(unicodedata.bidirectional(c) in ("AL", "NSM") for word in words for c in word.group())
        # Right-to-left lines: all Arabic, or mostly Arabic with embedded
        # left-to-right words (OCR text layers store mixed lines this way).
        if len(words) > 1 and (pure or (any(arabic) and sum(arabic) * 2 >= len(words) and not all(arabic))):
            positions = [text.get_charbox(native[offset + word.start()]) for word in words]
            if max(along(box) for box in positions) - min(along(box) for box in positions) < 8:
                ordered = sorted(zip(positions, words, arabic), key=lambda item: -across(item[0]))
                if not pure:
                    # Embedded left-to-right runs read left to right.
                    runs, start = [], 0
                    for i in range(1, len(ordered) + 1):
                        if i == len(ordered) or ordered[i][2] != ordered[start][2]:
                            run = ordered[start:i]
                            runs.extend(run if run[0][2] else reversed(run))
                            start = i
                    ordered = runs
                # Reorder the word runs; keep every original whitespace scalar.
                last = 0
                indices = []
                for slot, (_, word, _) in zip(words, ordered):
                    indices.extend(range(last, slot.start()))
                    indices.extend(range(word.start(), word.end()))
                    last = slot.end()
                indices.extend(range(last, len(line)))
                order.extend(offset + i for i in indices)
                offset += len(line)
                continue
        order.extend(range(offset, offset + len(line)))
        offset += len(line)
    return "".join(value[i] for i in order), [native[i] for i in order]


def page_text(text):
    return logical_text(text)[0]


def glyph_layout(document, index, width, height, target):
    if not 0 <= index < len(document) or min(width, height) < 1 or width * height > 12000000:
        raise ValueError("Invalid glyph viewport")
    page = document[index]
    try:
        text = page.get_textpage()
        try:
            value, indices = logical_text(text)
            offset = 0
            with target.open("wb") as output:
                for char, native in zip(value, indices):
                    length = 2 if ord(char) > 0xffff else 1
                    if not char.isspace():
                        left, bottom, right, top = text.get_charbox(native)
                        x1, y1, x2, y2 = (ctypes.c_int() for _ in range(4))
                        if (raw.FPDF_PageToDevice(page, 0, 0, width, height, 0, left, top, x1, y1)
                            and raw.FPDF_PageToDevice(page, 0, 0, width, height, 0, right, bottom, x2, y2)):
                            output.write(struct.pack("<6i", offset, length, min(x1.value, x2.value), min(y1.value, y2.value),
                                                     max(x1.value, x2.value), max(y1.value, y2.value)))
                    offset += length
        finally:
            text.close()
    finally:
        page.close()


def read_text(page):
    text = page.get_textpage()
    try:
        if text.count_chars() > 60000:
            raise ValueError("Page text exceeds budget")
        return page_text(text)
    finally:
        text.close()


def find_page(document, start, count, query):
    if not 0 <= start < len(document) or not 1 <= count <= 8 or not 1 <= len(query) <= 256:
        raise ValueError("Invalid search")
    for offset in range(count):
        index = (start + offset) % len(document)
        page = document[index]
        try:
            if query.casefold() in read_text(page).casefold():
                return index
        finally:
            page.close()
    return -1


def render(document, index, zoom, target):
    if zoom not in (50, 75, 100, 125, 150, 200) or not 0 <= index < len(document):
        raise ValueError("Invalid view")
    page = document[index]
    try:
        scale = zoom / 75
        w, h = (math.ceil(size * scale) for size in page.get_size())
        if min(w, h) < 1 or max(w, h) > 16384 or w * h > 12000000:
            raise ValueError("Page exceeds rendering budget")
        image = page.render(scale=scale, force_bitmap_format=raw.FPDFBitmap_BGRA, may_draw_forms=True)
        try:
            width, height = image.width, image.height
            size = width * height * 4
            with target.open("wb") as stream:
                stream.write(struct.pack("<2sIHHI", b"BM", 54 + size, 0, 0, 54))
                stream.write(struct.pack("<IiiHHIIiiII", 40, width, -height, 1, 32, 0, size, 0, 0, 0, 0))
                for row in range(height):
                    stream.write(ctypes.string_at(ctypes.addressof(image.buffer) + row * image.stride, width * 4))
        finally:
            image.close()
        return dict(pages=len(document), text=read_text(page))
    finally:
        page.close()


def thumbnail(document, index, target):
    """Render a bounded page thumbnail (at most 160 px on its long edge)."""
    if not 0 <= index < len(document):
        raise ValueError("Invalid page")
    page = document[index]
    try:
        width, height = page.get_size()
        scale = min(1, 160 / max(width, height, 1))
        image = page.render(scale=scale, force_bitmap_format=raw.FPDFBitmap_BGRA, may_draw_forms=True)
        try:
            w, h = image.width, image.height
            size = w * h * 4
            with target.open("wb") as stream:
                stream.write(struct.pack("<2sIHHI", b"BM", 54 + size, 0, 0, 54))
                stream.write(struct.pack("<IiiHHIIiiII", 40, w, -h, 1, 32, 0, size, 0, 0, 0, 0))
                for row in range(h):
                    stream.write(ctypes.string_at(ctypes.addressof(image.buffer) + row * image.stride, w * 4))
        finally:
            image.close()
        return dict(pages=len(document))
    finally:
        page.close()


def native_range(document, index, start, end):
    """Map a logical (display-order) selection to native PDFium character indices."""
    page = document[index]
    try:
        text = page.get_textpage()
        try:
            value, native = logical_text(text)
        finally:
            text.close()
    finally:
        page.close()
    if not 0 <= start < end <= len(native):
        raise ValueError("Invalid text range")
    chosen = native[start:end]
    return min(chosen), max(chosen) + 1


def device_to_page(document, index, px, py, width, height):
    """Convert a point on the rendered page bitmap to unrotated PDF page space."""
    if not 0 <= index < len(document) or not (0 < width <= 16384 and 0 < height <= 16384) \
            or not (0 <= px <= width and 0 <= py <= height):
        raise ValueError("Invalid note position")
    page = document[index]
    try:
        x, y = ctypes.c_double(), ctypes.c_double()
        if not raw.FPDF_DeviceToPage(page.raw, 0, 0, int(width), int(height), 0, int(px), int(py),
                                     ctypes.byref(x), ctypes.byref(y)):
            raise ValueError("Invalid note position")
        return x.value, y.value
    finally:
        page.close()


def find_all(document, query, limit=2000):
    """All case-insensitive matches in logical (reading) order, as native ranges."""
    query = (query or "").strip()
    if not query or len(query) > 200:
        raise ValueError("Invalid search")
    folded = query.casefold()
    found = []
    for index in range(len(document)):
        page = document[index]
        try:
            text = page.get_textpage()
            try:
                value, native = logical_text(text)
            finally:
                text.close()
        finally:
            page.close()
        lowered = value.casefold()
        at = lowered.find(folded)
        while at >= 0 and len(found) < limit:
            chosen = native[at:at + len(query)]
            found.append((index, min(chosen), max(chosen) + 1))
            at = lowered.find(folded, at + 1)
    return found


def open_document(req, session, opened):
    # The snapshot is taken once; a password retry reuses it.
    if "data" not in opened:
        opened["data"] = Path(snapshot(req["path"], session)).read_bytes()
    data = opened["data"]
    plain, state = pdf_secure.unlock(data, req.get("password"))
    doc = pdf_pages.load(plain, password=None if state["editable"] else req.get("password"))
    return doc, state


def write_signatures(document, session):
    found = pdf_advanced.signatures(document)
    for slot, sig in enumerate(found):
        (session / ("signature-%d.der" % slot)).write_bytes(sig.pop("contents"))
    return found


def prepare_signing(document, req, session):
    x0, y0 = device_to_page(document, req["page"], req["px"], req["py"], req["width"], req["height"])
    rect = [x0, y0, x0, y0]
    if req.get("visible"):
        x1, y1 = device_to_page(document, req["page"], req["px2"], req["py2"], req["width"], req["height"])
        rect = [min(x0, x1), min(y0, y1), max(x0, x1), max(y0, y1)]
    plain = pdf_secure.finalize(pdf_pages.to_bytes(document))
    prepared, ranges, start, end = pdf_secure.prepare_signature(plain, req["page"], rect, reason=req.get("reason", ""))
    (session / "prepared.pdf").write_bytes(prepared)
    (session / "signed-content.bin").write_bytes(prepared[ranges[0]:ranges[0] + ranges[1]] +
                                                 prepared[ranges[2]:ranges[2] + ranges[3]])
    return dict(start=start, end=end)


def publish_signed(req, session):
    from session_files import save_copy
    prepared = (session / "prepared.pdf").read_bytes()
    der = (session / "signature.der").read_bytes()
    signed = pdf_secure.embed_signature(prepared, req["start"], req["end"], der)

    def writer(output):
        with open(output, "wb") as stream:
            stream.write(signed)
    return save_copy(req["path_out"], ".pdf", writer, track_digest=True)


EDITS = {"rotate", "delete", "move", "insert", "highlight", "note", "remove_annotation",
         "watermark", "number", "redact", "redact_text", "remove_comments", "set_field", "stamp_image"}
SESSION = None
# Writing a new file from a restricted PDF needs the owner's modification rights.
OWNER_ONLY = {"save", "extract", "split", "sign_prepare"}


SAVE_OPTIONS = ("password", "owner", "compress", "metadata", "attachments", "javascript")


def output_bytes(document, req):
    """Serialize through qpdf: drops unreferenced objects (e.g. redacted
    content) and applies the chosen protection and cleaning."""
    options = {key: req.get(key) for key in SAVE_OPTIONS if req.get(key) not in (None, "", False)}
    data = pdf_secure.finalize(pdf_pages.to_bytes(document), **options)
    if len(data) > pdf_pages.MAX_INPUT:
        raise ValueError("Output outside size budget")
    return data


def publish(document, req, session):
    from session_files import save_copy, update_owned_copy
    data = output_bytes(document, req)

    def writer(output):
        with open(output, "wb") as stream:
            stream.write(data)
    if req.get("expected_digest"):
        return update_owned_copy(req["path_out"], ".pdf", req["expected_digest"], writer)
    return save_copy(req["path_out"], ".pdf", writer, track_digest=True)


def edit(document, history, req):
    cmd = req["cmd"]
    if cmd == "insert":
        other = pdf_pages.open_input(req["source"])
    history.checkpoint(document)
    try:
        if cmd == "rotate":
            pdf_pages.rotate(document, req["pages"], req["delta"])
        elif cmd == "delete":
            pdf_pages.delete(document, req["pages"])
        elif cmd == "move":
            pdf_pages.move(document, req["pages"], req["to"])
        elif cmd == "insert":
            try:
                pdf_pages.insert(document, other, req["at"])
            finally:
                other.close()
        elif cmd == "highlight":
            start, end = native_range(document, req["page"], req["start"], req["end"])
            pdf_pages.highlight(document, req["page"], start, end, req.get("color", "yellow"))
        elif cmd == "note":
            x, y = device_to_page(document, req["page"], req["px"], req["py"], req["width"], req["height"])
            pdf_pages.note(document, req["page"], x, y, req["text"])
        elif cmd == "remove_annotation":
            pdf_pages.remove_annotation(document, req["page"], req["slot"])
        elif cmd == "watermark":
            pdf_advanced.watermark(document, req["pages"], req["text"], req.get("size", 48), req.get("color", "#C0392B"),
                                   req.get("opacity", 0.25), req.get("diagonal", True))
        elif cmd == "number":
            pdf_advanced.number_pages(document, req["pages"], req.get("style", "n-of"), req.get("digits", "latin"),
                                      req.get("position", "bottom-center"), req.get("start", 1), req.get("size", 11))
        elif cmd == "redact":
            rects = []
            if "start" in req:
                start, end = native_range(document, req["page"], req["start"], req["end"])
                rects = pdf_advanced.text_boxes(document, req["page"], start, end)
            for box in req.get("boxes", []):
                x0, y0 = device_to_page(document, req["page"], box[0], box[1], req["width"], req["height"])
                x1, y1 = device_to_page(document, req["page"], box[2], box[3], req["width"], req["height"])
                rects.append([min(x0, x1), min(y0, y1), max(x0, x1), max(y0, y1)])
            if not rects:
                raise ValueError("Nothing to redact")
            pdf_advanced.redact(document, req["page"], rects)
        elif cmd == "redact_text":
            matches = find_all(document, req["query"]) if "query" in req else \
                [(m["page"], m["start"], m["end"]) for m in req["matches"]]
            if not matches:
                raise ValueError("Nothing to redact")
            by_page = {}
            for page, start, end in matches:
                by_page.setdefault(page, []).extend(pdf_advanced.text_boxes(document, page, start, end))
            for page, rects in by_page.items():
                pdf_advanced.redact(document, page, rects)
        elif cmd == "remove_comments":
            pdf_advanced.remove_comments(document)
        elif cmd == "stamp_image":
            points = [device_to_page(document, req["page"], x, y, req["width"], req["height"])
                      for x, y in ((req["left"], req["bottom"]), (req["right"], req["bottom"]), (req["left"], req["top"]))]
            pdf_advanced.stamp_image(document, req["page"], points, SESSION / "stamp.raw")
        elif cmd == "set_field":
            pdf_advanced.set_field(document, req["page"], req["slot"], req["value"])
    except Exception as exc:
        # Restore the exact previous state; a failed edit must not leave partial changes.
        restored = history.step(document, True)
        history.redo.clear()
        raise PartialEdit(restored, exc)


class PartialEdit(Exception):
    def __init__(self, document, cause):
        super().__init__("Edit failed")
        self.document = document
        self.cause = cause


def main():
    contain_process_tree()
    global SESSION
    session = SESSION = Path(sys.argv[2])
    doc = None
    security = {}
    opened = {}
    history = pdf_pages.History()
    try:
        for line in sys.stdin.buffer:
            try:
                req = json.loads(line)
                if doc is None:
                    doc, security = open_document(req, session, opened)
                    opened.clear()
                    if len(doc) > pdf_pages.MAX_PAGES:
                        raise ValueError("Input outside page budget")
                cmd = req.get("cmd")
                if (cmd in EDITS or cmd in OWNER_ONLY) and not security["editable"]:
                    raise ValueError("Editing restricted by the document owner")
                if cmd == "export_text" and security.get("encrypted") and not (security.get("owner") or security.get("extractable")):
                    raise ValueError("Copying restricted by the document owner")
                if cmd == "find":
                    result = {"match": find_page(doc, req["page"], req["count"], req["query"])}
                elif cmd == "glyphs":
                    glyph_layout(doc, req["page"], req["width"], req["height"], session / "glyphs.bin")
                    result = {}
                elif cmd == "thumbnail":
                    result = thumbnail(doc, req["page"], session / "thumb.bmp")
                elif cmd == "describe":
                    result = dict(pages=pdf_pages.describe(doc), undo=len(history.undo), redo=len(history.redo))
                elif cmd == "annotations":
                    result = dict(annotations=pdf_pages.annotations(doc, req["page"]))
                elif cmd in EDITS:
                    try:
                        edit(doc, history, req)
                    except PartialEdit as failed:
                        doc = failed.document
                        raise failed.cause
                    result = dict(pages=len(doc), undo=len(history.undo), redo=len(history.redo))
                elif cmd in ("undo", "redo"):
                    doc = history.step(doc, cmd == "undo")
                    result = dict(pages=len(doc), undo=len(history.undo), redo=len(history.redo))
                elif cmd == "extract":
                    from session_files import save_copy
                    part = pdf_pages.extract(doc, req["pages"])
                    try:
                        save_copy(req["path_out"], ".pdf", lambda output: pdf_pages.write(part, output))
                    finally:
                        part.close()
                    result = {}
                elif cmd == "split":
                    from session_files import save_copy
                    groups = pdf_pages.split_ranges(doc, req["ranges"])
                    targets = req["paths_out"]
                    if not isinstance(targets, list) or len(targets) != len(groups) or len(set(targets)) != len(targets):
                        raise ValueError("Invalid split targets")
                    for pages, target in zip(groups, targets):
                        part = pdf_pages.extract(doc, pages)
                        try:
                            save_copy(target, ".pdf", lambda output: pdf_pages.write(part, output))
                        finally:
                            part.close()
                    result = dict(files=len(groups))
                elif cmd == "save":
                    result = dict(digest=publish(doc, req, session))
                elif cmd == "security":
                    result = dict(security)
                elif cmd == "fields":
                    result = dict(fields=pdf_advanced.fields(doc))
                elif cmd == "signatures":
                    result = dict(signatures=write_signatures(doc, session))
                elif cmd == "privacy":
                    hidden = pdf_secure.scan(pdf_pages.to_bytes(doc))
                    result = dict(hidden=hidden, comments=pdf_advanced.comment_count(doc),
                                  sensitive=pdf_advanced.sensitive(doc))
                elif cmd == "find_all":
                    result = dict(matches=len(find_all(doc, req["query"])))
                elif cmd == "compare":
                    other = pdf_pages.open_input(req["other"])
                    try:
                        result = pdf_advanced.compare(doc, other)
                    finally:
                        other.close()
                elif cmd == "export_text":
                    from session_files import save_copy
                    text = pdf_advanced.extract_text(doc)
                    save_copy(req["path_out"], ".txt", lambda output: Path(output).write_text(text, encoding="utf-8-sig"))
                    result = {}
                elif cmd == "sign_prepare":
                    result = prepare_signing(doc, req, session)
                elif cmd == "sign_publish":
                    result = dict(digest=publish_signed(req, session))
                else:
                    result = render(doc, req["page"], req["zoom"], session / "page.bmp")
                print(json.dumps(dict(ok=True, **result)), flush=True)
            except Exception as exc:
                print(json.dumps(dict(ok=False, error=type(exc).__name__,
                                      detail=str(exc)[:200] if isinstance(exc, ValueError) else "")), flush=True)
    finally:
        if doc:
            doc.close()


if __name__ == "__main__":
    main()
