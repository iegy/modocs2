"""Replay slide picker and undo lifetime checks against an isolated Impress UNO pipe."""
import argparse
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace

import uno
import unohelper
from com.sun.star.beans import PropertyValue
from com.sun.star.util import CloseVetoException, XCloseListener

from arabic_tools import cell_range
from slide_arabic import edit_slide_text, prepare_slide_text


class Veto(unohelper.Base, XCloseListener):
    def queryClosing(self, event, ownership):
        raise CloseVetoException("Keep this test document open", self)

    def notifyClosing(self, event):
        pass

    def disposing(self, event):
        pass


def color(shape, offset):
    return cell_range(shape, offset, offset + 1, shape.String.encode("utf-16-le")).CharColor


def verify(desktop, dispatcher, toolkit, source, output):
    initial = "A🟦 مُهندس ۖ سَ"
    cleared = "A🟦 مهندس ۖ سَ"
    final = "A🟦 مَهندس ۖ سَ"
    events = SimpleNamespace(generation=0)
    doc = desktop.loadComponentFromURL(source.as_uri(), "_blank", 0, ())
    page = doc.DrawPages[0]
    shape = next(s for s in page if s.String == initial)
    controller = doc.CurrentController

    def prepare():
        assert controller.select(shape)
        assert prepare_slide_text(doc, events)["text"] == shape.String

    def edit(action, **params):
        return edit_slide_text(doc, events, dict(action=action, **params), dispatcher, toolkit)

    try:
        for parent in (page, doc.DrawPages.insertNewByIndex(1)):
            twin = doc.createInstance("com.sun.star.drawing.TextShape")
            parent.add(twin)
            twin.String = initial
            prepare()
            assert controller.select(twin)
            assert edit("slide_preview", start=4, end=10)["state"] == "changed"
            assert shape.String == twin.String == initial
            assert prepare_slide_text(doc, events)["text"] == initial
            twin.String = "A مُهندس"
            assert edit("slide_preview", start=4, end=10)["state"] == "changed"
            assert prepare_slide_text(doc, events)["text"] == twin.String
            assert edit("slide_preview", start=2, end=8) == dict(state="ok", sample="مهندس", count=1)
            parent.remove(twin)
        doc.DrawPages.remove(doc.DrawPages[1])
        prepare()
        events.generation += 1
        assert edit("slide_preview", start=4, end=10)["state"] == "changed"
        prepare()
        preview = dict(state="ok", sample="مهندس", count=1)
        assert edit("slide_preview", start=4, end=10) == preview
        assert shape.String == initial
        # A cancelled preview cannot authorize the next picker.
        prepare()
        assert edit("slide_clear")["state"] == "changed"
        prepare()
        prefix_color, mark_color = color(shape, 0), color(shape, 5)
        doc.setModified(False)
        assert edit("slide_preview", start=4, end=10) == preview
        history = doc.UndoManager.AllUndoActionTitles
        assert edit("slide_clear")["state"] == "ok"
        assert doc.UndoManager.AllUndoActionTitles == ("Mo Arabic",) + history
        assert shape.String == cleared and doc.isModified()
        veto = Veto()
        doc.addCloseListener(veto)
        try:
            doc.close(False)
            raise AssertionError("Expected a close veto")
        except CloseVetoException:
            doc.removeCloseListener(veto)
        doc.UndoManager.undo()
        assert shape.String == initial and color(shape, 5) == mark_color
        doc.UndoManager.redo()
        assert shape.String == cleared
        prepare()
        history = doc.UndoManager.AllUndoActionTitles
        assert edit("slide_insert", start=5, end=5, character="َ")["state"] == "ok"
        assert doc.UndoManager.AllUndoActionTitles == ("Mo Arabic",) + history
        assert shape.String == final and color(shape, 0) == prefix_color
        filter_name = "impress8" if output.suffix == ".odp" else "Impress MS PowerPoint 2007 XML"
        doc.storeToURL(output.as_uri(), (PropertyValue("FilterName", 0, filter_name, 0),))
        doc.setModified(False)
        frame = controller.Frame
        dispatcher.executeDispatch(frame, ".uno:CloseFrame", "_self", 0,
                                   (PropertyValue("OnMainThread", 0, True, 0),))
        assert all(open_frame != frame for open_frame in desktop.Frames)
        doc = None
        doc = desktop.loadComponentFromURL(output.as_uri(), "_blank", 0, ())
        reopened = next(s for s in doc.DrawPages[0] if s.String == final)
        assert color(reopened, 0) == prefix_color
    finally:
        if doc is not None:
            doc.close(True)


def verify_empty_text_box(desktop, dispatcher, toolkit, source, folder):
    options = (PropertyValue("FilterName", 0, "impress8", 0),)
    empty = folder / "empty.odp"
    doc = desktop.loadComponentFromURL(source.as_uri(), "_blank", 0, ())
    try:
        shape = next(s for s in doc.DrawPages[0] if s.String.startswith("A🟦"))
        shape.String = ""
        doc.storeToURL(empty.as_uri(), options)
    finally:
        doc.close(True)
    doc = desktop.loadComponentFromURL(empty.as_uri(), "_blank", 0, ())
    try:
        shape = next(s for s in doc.DrawPages[0] if s.ShapeType == "com.sun.star.drawing.TextShape")
        assert doc.CurrentController.select(shape)
        events = SimpleNamespace(generation=0)
        assert prepare_slide_text(doc, events)["text"] == ""
        history = doc.UndoManager.AllUndoActionTitles
        assert edit_slide_text(doc, events, dict(action="slide_insert", start=0, end=0, character="أ"),
                               dispatcher, toolkit)["state"] == "ok"
        assert doc.UndoManager.AllUndoActionTitles == ("Mo Arabic",) + history
        doc.UndoManager.undo()
        assert shape.String == ""
        doc.UndoManager.redo()
        assert shape.String == "أ"
    finally:
        doc.close(True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pipe", help="name of an existing isolated UNO pipe")
    args = parser.parse_args()
    fixtures = Path(__file__).resolve().parents[5] / "tests/fixtures/windows-slides"
    local = uno.getComponentContext()
    resolver = local.ServiceManager.createInstanceWithContext("com.sun.star.bridge.UnoUrlResolver", local)
    ctx = resolver.resolve("uno:pipe,name=" + args.pipe + ";urp;StarOffice.ComponentContext")
    desktop = ctx.ServiceManager.createInstanceWithContext("com.sun.star.frame.Desktop", ctx)
    dispatcher = ctx.ServiceManager.createInstanceWithContext("com.sun.star.frame.DispatchHelper", ctx)
    toolkit = ctx.ServiceManager.createInstanceWithContext("com.sun.star.awt.Toolkit", ctx)
    with TemporaryDirectory() as folder:
        for ext in (".odp", ".pptx"):
            source = fixtures / ("arabic-input" + ext)
            digest = sha256(source.read_bytes()).digest()
            verify(desktop, dispatcher, toolkit, source, Path(folder) / ("edited" + ext))
            assert sha256(source.read_bytes()).digest() == digest
            print(f"PASS {ext}: stale selection, cancel, clear, native undo/redo, insert, close and reopen")
        verify_empty_text_box(desktop, dispatcher, toolkit, fixtures / "arabic-input.odp", Path(folder))
        print("PASS empty Impress text box: native insertion, undo to empty, and redo")
