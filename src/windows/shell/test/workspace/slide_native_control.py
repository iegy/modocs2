"""Case C only: edit the fixture's selected shape in the packaged Impress text view."""
import sys

import uno
from com.sun.star.beans import PropertyValue

ORIGINAL = "A🟦 مُهندس ۖ سَ"
CLEARED = "A🟦 مهندس ۖ سَ"
FINAL = "A🟦 مَهندس ۖ سَ"


def descendants(root):
    yield root
    for index in range(root.AccessibleChildCount):
        yield from descendants(root.getAccessibleChild(index).AccessibleContext)


def apply(ctx, frame, operation):
    doc = frame.Controller.Model
    selection = doc.CurrentSelection
    assert selection.Count == 1
    shape = selection.getByIndex(0)
    before, after = (ORIGINAL, CLEARED) if operation == "clear" else (CLEARED, FINAL)
    assert shape.ShapeType == "com.sun.star.drawing.TextShape" and shape.String == before
    manager = doc.UndoManager
    history = manager.AllUndoActionTitles
    dispatcher = ctx.ServiceManager.createInstanceWithContext("com.sun.star.frame.DispatchHelper", ctx)
    toolkit = ctx.ServiceManager.createInstanceWithContext("com.sun.star.awt.Toolkit", ctx)

    def dispatch(command):
        dispatcher.executeDispatch(frame, ".uno:" + command, "_self", 0,
                                   (PropertyValue("OnMainThread", 0, True, 0),))
        toolkit.reschedule()
        toolkit.waitUntilAllIdlesDispatched()

    dispatch("Text")
    try:
        root = frame.ComponentWindow.getProperty("XAccessible").AccessibleContext
        role = uno.getConstantByName("com.sun.star.accessibility.AccessibleRole.DOCUMENT_PRESENTATION")
        canvas = next(node for node in descendants(root) if node.AccessibleRole == role)
        paragraph = uno.getConstantByName("com.sun.star.accessibility.AccessibleRole.PARAGRAPH")
        selected = uno.getConstantByName("com.sun.star.accessibility.AccessibleStateType.SELECTED")
        matches = [node for node in descendants(canvas) if node.AccessibleRole == paragraph
                   and node.AccessibleParent.AccessibleContext.AccessibleStateSet & selected
                   and node.Text == before]
        assert len(matches) == 1
        text = matches[0]
        assert text.getTextRange(5, 6) == ("ُ" if operation == "clear" else "ه")
        ok = text.deleteText(5, 6) if operation == "clear" else text.insertText("َ", 5)
        assert ok and text.Text == after
    finally:
        dispatch("SelectObject")
    titles = manager.AllUndoActionTitles
    assert shape.String == after and manager.isUndoPossible()
    assert len(titles) == len(history) + 1 and titles[1:] == history and titles[0] != "Mo Arabic"
    print("Native Impress %s committed one undo action (%s), depth %d -> %d" %
          (operation, titles[0], len(history), len(titles)), flush=True)


if __name__ == "__main__":
    pipe, tab, operation = sys.argv[1:]
    assert operation in ("clear", "insert")
    local = uno.getComponentContext()
    resolver = local.ServiceManager.createInstanceWithContext("com.sun.star.bridge.UnoUrlResolver", local)
    ctx = resolver.resolve("uno:pipe,name=" + pipe + ";urp;StarOffice.ComponentContext")
    desktop = ctx.ServiceManager.createInstanceWithContext("com.sun.star.frame.Desktop", ctx)
    frame, = [f for f in desktop.Frames if f.Name == "MoDocsTab" + str(int(tab))]
    apply(ctx, frame, operation)
