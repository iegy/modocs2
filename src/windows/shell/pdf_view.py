"""Private per-document PDFium worker. No form filling or action dispatch."""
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

import pdf_pages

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
    for line in value.splitlines(keepends=True):
        words = list(re.finditer(r"\S+", line))
        if len(words) > 1 and all(unicodedata.bidirectional(c) in ("AL", "NSM")
                                  for word in words for c in word.group()):
            positions = [text.get_charbox(native[offset + word.start()]) for word in words]
            if max(box[1] for box in positions) - min(box[1] for box in positions) < 8:
                # Reorder the word runs; keep every original whitespace scalar.
                last = 0
                indices = []
                for slot, (_, word) in zip(words, sorted(zip(positions, words), key=lambda pair: -pair[0][0])):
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
        image = page.render(scale=scale, force_bitmap_format=raw.FPDFBitmap_BGRA, may_draw_forms=False)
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
        image = page.render(scale=scale, force_bitmap_format=raw.FPDFBitmap_BGRA, may_draw_forms=False)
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


EDITS = {"rotate", "delete", "move", "insert", "highlight", "note", "remove_annotation"}


def publish(document, req, session):
    from session_files import save_copy, update_owned_copy
    writer = lambda output: pdf_pages.write(document, output)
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
    session = Path(sys.argv[2])
    doc = None
    history = pdf_pages.History()
    try:
        for line in sys.stdin.buffer:
            try:
                req = json.loads(line)
                if doc is None:
                    doc = pdfium.PdfDocument(snapshot(req["path"], session))
                    if len(doc) > pdf_pages.MAX_PAGES:
                        raise ValueError("Input outside page budget")
                cmd = req.get("cmd")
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
