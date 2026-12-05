"""Mo Arabic for a selected Impress text or notes shape."""
from bisect import bisect_right

import uno
from com.sun.star.beans import PropertyValue

from editor_trace import trace
from arabic_tools import CHARACTERS, HARAKAT, cell_range, clearable_runs, clear_marks, grouped


def selected_shape(doc):
    shape = doc.CurrentSelection
    if hasattr(shape, "getByIndex"):
        if shape.Count != 1:
            return None
        shape = shape.getByIndex(0)
    if not hasattr(shape, "getShapeType") or shape.getShapeType() not in {
            "com.sun.star.drawing.TextShape", "com.sun.star.drawing.CustomShape",
            "com.sun.star.presentation.TitleTextShape",
            "com.sun.star.presentation.SubtitleShape", "com.sun.star.presentation.OutlinerShape",
            "com.sun.star.presentation.NotesShape"}:
        return None
    return shape


def shape_address(shape):
    # ZOrder is local to a group or page. Include every containing group,
    # and distinguish the slide, its notes page and master pages.
    path = []
    while hasattr(shape, "getShapeType"):
        path.append(shape.ZOrder)
        shape = shape.getParent()
    if shape is None:
        return None
    return (shape.ImplementationName, shape.Number, shape.LinkDisplayName, tuple(path))


def prepare_slide_text(doc, events):
    events.slide_edit = None
    events.preview = None
    shape = selected_shape(doc)
    if shape is None:
        return {"state": "context"}
    text = shape.String
    if len(text.encode("utf-16-le")) > 65534:
        return {"state": "limit"}
    if clearable_runs(shape, plain_only=True) is None:
        return {"state": "context"}
    address = shape_address(shape)
    if address is None:
        return {"state": "context"}
    events.slide_edit = (address, text, events.generation)
    return {"state": "text", "text": text, "address": shape.Name or ""}


def accessible_children(node):
    for index in range(node.AccessibleChildCount):
        yield node.getAccessibleChild(index).AccessibleContext


def accessible_descendants(node):
    yield node
    for child in accessible_children(node):
        yield from accessible_descendants(child)


def apply_native_changes(frame, before, after, changes):
    root = frame.ComponentWindow.getProperty("XAccessible").AccessibleContext
    presentation = uno.getConstantByName("com.sun.star.accessibility.AccessibleRole.DOCUMENT_PRESENTATION")
    paragraph = uno.getConstantByName("com.sun.star.accessibility.AccessibleRole.PARAGRAPH")
    selected = uno.getConstantByName("com.sun.star.accessibility.AccessibleStateType.SELECTED")
    lines = before.split("\n")
    matches = []
    for canvas in accessible_descendants(root):
        if canvas.AccessibleRole != presentation:
            continue
        for node in accessible_descendants(canvas):
            if not node.AccessibleStateSet & selected:
                continue
            paragraphs = [child for child in accessible_children(node) if child.AccessibleRole == paragraph]
            if [child.Text for child in paragraphs] == lines:
                matches.append(paragraphs)
    if len(matches) != 1:
        return False

    paragraphs = matches[0]
    starts, offset = [], 0
    for line in lines:
        starts.append(offset)
        offset += len(line.encode("utf-16-le")) // 2 + 1
    ranges = []
    for offset, removed, inserted in changes:
        index = bisect_right(starts, offset) - 1
        start = offset - starts[index]
        end = start + len(removed)
        text = paragraphs[index]
        if text.getTextRange(start, end) != removed:
            return False
        ranges.append((text, start, end, inserted))

    # Outliner offsets are UTF-16. Editing from the end keeps earlier
    # offsets and leaves the formatting of every unedited character intact.
    for text, start, end, inserted in reversed(ranges):
        applied = text.deleteText(start, end) if start != end else text.insertText(inserted, start)
        if not applied:
            raise RuntimeError("Impress did not apply the selected text edit")
    # Read the native text view before it closes. Reading the UNO shape
    # here or after commit can leave stale shape text when undo restores
    # an empty Outliner.
    if "\n".join(text.Text for text in paragraphs) != after:
        raise RuntimeError("Impress did not apply the expected text")
    return True


def edit_native_text(doc, before, after, changes, dispatcher, toolkit):
    frame = doc.CurrentController.Frame
    manager = doc.UndoManager
    title = "Mo Arabic"
    history = manager.AllUndoActionTitles

    def dispatch(command):
        dispatcher.executeDispatch(frame, ".uno:" + command, "_self", 0,
                                   (PropertyValue("OnMainThread", 0, True, 0),))
        toolkit.reschedule()
        toolkit.waitUntilAllIdlesDispatched()

    try:
        with grouped(doc, title):
            dispatch("Text")
            try:
                applied = apply_native_changes(frame, before, after, changes)
            finally:
                # Leaving text edit commits the Outliner's native undo action.
                dispatch("SelectObject")
        if not applied:
            return False
        if not manager.isUndoPossible() or manager.CurrentUndoActionTitle != title:
            raise RuntimeError("Impress did not commit the selected text edit with native undo")
    except Exception:
        if manager.AllUndoActionTitles != history and manager.CurrentUndoActionTitle == title:
            manager.undo()
        raise
    return True


def notes_shape(page):
    if not hasattr(page, "getNotesPage"):
        return None
    shapes = [shape for shape in page.getNotesPage()
              if shape.getShapeType() == "com.sun.star.presentation.NotesShape"]
    return shapes[0] if len(shapes) == 1 else None


def copy_notes_format(source, target):
    # Keep template overrides as well as the inherited notes style. Text is
    # initially blank, so its single insertion point supplies the run format.
    metadata = {"Name", "Title", "Description", "Decorative", "Visible", "Printable",
                "RotateAngle", "MoveProtect", "SizeProtect", "LayerName", "IsPlaceholderDependent"}
    original_text, inserted = source.createTextCursor(), target.createTextCursor()
    inserted.gotoEnd(True)
    for original, copy, prefixes in ((source, target, ("Fill", "Line", "Shadow", "Text", "Char", "Para")),
                                     (original_text, inserted, ("Char", "Para"))):
        names = tuple(p.Name for p in original.PropertySetInfo.Properties
                      if not p.Attributes & 16 and (p.Name in metadata or p.Name.startswith(prefixes)))
        direct = tuple(name for name, state in zip(names, original.getPropertyStates(names))
                       if state.value == "DIRECT_VALUE")
        changes = [(name, value) for name, value, current in
                   zip(direct, original.getPropertyValues(direct), copy.getPropertyValues(direct))
                   if value is not None and value != current]
        if changes:
            properties, values = zip(*changes)
            copy.setPropertyValues(properties, values)
    # The PPTX notes exporter omits inherited complex-script and Asian faces
    # from the run. Preserve the source faces when publishing the new text.
    faces = ("CharFontNameComplex", "CharFontNameAsian")
    inserted.setPropertyValues(faces, original_text.getPropertyValues(faces))


def edit_slide_text(doc, events, req, dispatcher, toolkit):
    shape = selected_shape(doc)
    stored = getattr(events, "slide_edit", None)
    if shape is None or stored is None:
        trace("slide-edit-context", action=req["action"], selected=shape is not None, prepared=stored is not None)
        return {"state": "context"}
    before = shape.String
    address = shape_address(shape)
    if stored != (address, before, events.generation):
        trace("slide-edit-stale", action=req["action"], same_shape=stored[0] == address,
              same_text=stored[1] == before, prepared_generation=stored[2], generation=events.generation)
        events.slide_edit = None
        return {"state": "changed"}
    action = req["action"]
    previous = getattr(events, "preview", None)
    events.preview = None
    if action == "slide_clear":
        if previous is None:
            return {"state": "changed"}
        start, end = previous
    else:
        start, end = req["start"], req["end"]
    encoded = before.encode("utf-16-le")
    if not 0 <= start <= end <= len(encoded) // 2:
        return {"state": "changed"}
    try:
        selected = cell_range(shape, start, end, encoded).String
    except ValueError as exc:
        trace("slide-edit-offset", action=action, start=start, end=end, units=len(encoded)//2,
              reason=type(exc).__name__, prefix_mismatch=str(exc) == "Cell cursor position changed")
        return {"state": "changed"}
    if action == "slide_insert":
        character = req["character"]
        if len(character) != 1 or character not in CHARACTERS or start != end:
            return {"state": "context"}
        if len(encoded) >= 65534:
            return {"state": "limit"}
        updated = character
        changes = [(start, "", character)]
    else:
        updated = clear_marks(selected)
        count = len(selected) - len(updated)
        if not count:
            return {"state": "empty"}
        if count > 128:
            return {"state": "limit"}
        if action == "slide_preview":
            events.preview = (start, end)
            return {"state": "ok", "sample": updated[:100], "count": count}
        if action != "slide_clear":
            raise ValueError("Unknown slide text operation")
        changes, offset = [], start
        for character in selected:
            if character in HARAKAT:
                changes.append((offset, character, ""))
            offset += len(character.encode("utf-16-le")) // 2
    after = (encoded[:start * 2] + updated.encode("utf-16-le") + encoded[end * 2:]).decode("utf-16-le")
    events.slide_edit = None
    if not edit_native_text(doc, before, after, changes, dispatcher, toolkit):
        trace("slide-edit-native-context", action=action)
        return {"state": "changed"}
    if not doc.isModified():
        doc.setModified(True)
    trace("slide-edit-native-commit", action=action, undo_depth=len(doc.UndoManager.AllUndoActionTitles))
    return {"state": "ok"}
