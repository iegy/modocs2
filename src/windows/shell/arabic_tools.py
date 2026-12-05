"""Mo Arabic editing operations on the live UNO selection."""
from contextlib import contextmanager
from itertools import groupby

HARAKAT = "ًٌٍَُِّْٰ"
CHARACTERS = HARAKAT + "أإآؤئءٱىة،؛؟«»٪٫٬"
REMOVE = str.maketrans("", "", HARAKAT)


def clear_marks(value):
    return value.translate(REMOVE)


def selection(doc):
    selected = doc.CurrentSelection
    if hasattr(selected, "getCount") and hasattr(selected, "getByIndex"):
        if selected.Count != 1:
            return None
        selected = selected.getByIndex(0)
    # A selected cell or shape is a whole object. Its XTextRange would replace
    # its contents. Require an actual editing range, never infer a caret.
    if not all(hasattr(selected, name) for name in ("getStart", "getEnd", "getText", "getString")):
        return None
    if hasattr(selected, "getCellAddress") or hasattr(selected, "getShapeType"):
        return None
    return selected


@contextmanager
def grouped(doc, label="Mo Arabic"):
    manager = doc.UndoManager
    manager.enterUndoContext(label)
    try:
        yield
    finally:
        manager.leaveUndoContext()


def same_range(left, right):
    if left is None or right is None or left.Text != right.Text:
        return False
    return (left.Text.compareRegionStarts(left.Start, right.Start) == 0 and
            left.Text.compareRegionEnds(left.End, right.End) == 0)


def clearable_runs(selected, plain_only=False):
    # Writer enumerates text portions clipped to the selection, retaining run
    # formatting. Verify their complete correspondence before touching any run.
    if not hasattr(selected, "createEnumeration"):
        return None
    paragraphs, changes = [], []
    for paragraph in selected.createEnumeration():
        if not hasattr(paragraph, "createEnumeration"):
            return None
        pieces = []
        for portion in paragraph.createEnumeration():
            value = portion.String
            pieces.append(value)
            if plain_only and portion.TextPortionType != "Text":
                return None
            clean = clear_marks(value)
            if value != clean:
                if portion.TextPortionType != "Text":
                    return None
                changes.append((portion, clean))
        paragraphs.append("".join(pieces))
    if "\n".join(paragraphs) != selected.String.replace("\r\n", "\n"):
        return None
    return changes


def edit(doc, events, req):
    command = req["action"]
    if command in ("undo", "redo"):
        events.preview = None
        manager = doc.UndoManager
        possible = manager.isUndoPossible() if command == "undo" else manager.isRedoPossible()
        if possible:
            getattr(manager, command)()
        return {"state": "ok" if possible else "empty"}
    current = selection(doc)
    if current is None:
        return {"state": "context"}
    if command == "insert":
        char = req["character"]
        if len(char) != 1 or char not in CHARACTERS:
            raise ValueError("Unknown Arabic character")
        events.preview = None
        cursor = current.Text.createTextCursorByRange(current.End)
        with grouped(doc):
            current.Text.insertString(cursor, char, False)
        cursor.collapseToEnd()
        doc.CurrentController.select(cursor)
        return {"state": "ok"}
    if command == "preview":
        events.preview = None
        value = current.String
        if len(value) > 64000:
            return {"state": "limit"}
        clean = clear_marks(value)
        if value == clean:
            return {"state": "empty"}
        if clearable_runs(current) is None:
            return {"state": "context"}
        events.preview = (current, value)
        return {"state": "ok", "count": len(value) - len(clean), "sample": clean[:100]}
    if command == "clear":
        previous = getattr(events, "preview", None)
        events.preview = None
        if previous is None or not same_range(previous[0], current) or current.String != previous[1]:
            return {"state": "changed"}
        runs = clearable_runs(current)
        if runs is None:
            return {"state": "context"}
        with grouped(doc):
            for portion, clean in reversed(runs):
                portion.String = clean
        return {"state": "ok"}
    raise ValueError("Unknown Mo Arabic action")


def editable_cell(doc):
    cell = doc.CurrentSelection
    if (not hasattr(cell, "getCellAddress") or cell.Type.value not in ("TEXT", "EMPTY")
            or cell.Spreadsheet.isProtected() and cell.CellProtection.IsLocked
            or cell.TextFields.Count):
        return None
    return cell


def prepare_cell(doc, events):
    events.cell_edit = None
    events.preview = None
    cell = editable_cell(doc)
    if cell is None:
        return {"state": "context"}
    text = cell.String
    if len(text.encode("utf-16-le")) > 65534:
        return {"state": "limit"}
    address = cell.CellAddress
    events.cell_edit = (cell.Spreadsheet.DrawPage, address.Column, address.Row, text, events.generation)
    return {"state": "cell", "text": text, "address": cell.AbsoluteName}


def cell_range(cell, start, end, encoded):
    # WinForms selection offsets and Calc's text cursor use UTF-16 code units.
    prefix = encoded[:2 * start].decode("utf-16-le")
    selected = encoded[2 * start:2 * end].decode("utf-16-le")
    cursor = cell.createTextCursor()
    cursor.gotoStart(False)
    if start:
        cursor.goRight(start, True)
    if cursor.String != prefix:
        raise ValueError("Cell cursor position changed")
    cursor.collapseToEnd()
    if end > start:
        cursor.goRight(end - start, True)
    if cursor.String != selected:
        raise ValueError("Cell selection changed")
    return cursor


def edit_cell(doc, events, req):
    stored = getattr(events, "cell_edit", None)
    cell = editable_cell(doc)
    if cell is None or stored is None:
        return {"state": "context"}
    address = cell.CellAddress
    text = cell.String
    if stored != (cell.Spreadsheet.DrawPage, address.Column, address.Row, text, events.generation):
        events.cell_edit = None
        return {"state": "changed"}
    action = req["action"]
    if action == "cell_clear":
        selection = events.preview
        events.preview = None
        if selection is None:
            return {"state": "changed"}
        start, end = selection
    else:
        start, end = req["start"], req["end"]
        events.preview = None
    encoded = text.encode("utf-16-le")
    if not 0 <= start <= end <= len(encoded) // 2:
        return {"state": "changed"}
    try:
        cursor = cell_range(cell, start, end, encoded)
    except ValueError:
        return {"state": "changed"}
    if action == "cell_insert":
        char = req["character"]
        if char not in CHARACTERS or len(char) != 1 or start != end:
            return {"state": "context"}
        if len(encoded) >= 65534:
            return {"state": "limit"}
        with grouped(doc):
            cell.insertString(cursor, char, False)
    else:
        clean = clear_marks(cursor.String)
        if clean == cursor.String:
            return {"state": "empty"}
        if action == "cell_preview":
            events.preview = (start, end)
            return {"state": "ok", "sample": clean[:100], "count": len(cursor.String) - len(clean)}
        if action != "cell_clear":
            raise ValueError("Unknown cell edit")
        # Walk backwards so each deletion leaves the earlier offsets valid.
        # Keep unselected text and the formatting of every surviving run intact.
        selected = cursor.String
        cursor.collapseToEnd()
        applied = False
        try:
            with grouped(doc):
                for marked, characters in groupby(reversed(selected), key=lambda c: c in HARAKAT):
                    run = "".join(characters)[::-1]
                    cursor.goLeft(len(run.encode("utf-16-le")) // 2, True)
                    if cursor.String != run:
                        raise ValueError("Cell selection changed")
                    if marked:
                        cell.insertString(cursor, "", True)
                        applied = True
                    cursor.collapseToStart()
        except Exception:
            if applied:
                doc.UndoManager.undo()
            raise
    events.cell_edit = None
    return {"state": "ok"}
