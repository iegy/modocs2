"""Interactive UNO controller. One isolated GUI engine serves a shell's tabs."""
import time

IMPORT_START = time.monotonic()
import ctypes
import json
from itertools import chain
from pathlib import Path
import shutil
import sys
import threading
from tempfile import TemporaryDirectory
import unicodedata
import uuid

from office_profile import launch_office
from worker import contain_process_tree


def launch_private_office(program, session, language):
    started = time.monotonic()
    pipe = "modocs_edit_" + uuid.uuid4().hex
    return pipe, launch_office(program, session, pipe, language), started


def begin_interactive():
    contain_process_tree()
    program, session = map(Path, sys.argv[1:])
    first_line = sys.stdin.buffer.readline()
    if not first_line:
        return program, session, (), None, None
    request = json.loads(first_line)
    office = error = None
    try:
        if not request.get("shared_pipe"):
            # The protected Office process can start loading while this controller imports
            # UNO and its editing modules. It still belongs to this controller's job.
            office = launch_private_office(program, session, request.get("ui_language", "en-US"))
    except OSError as exc:
        error = exc
    return program, session, chain((request,), map(json.loads, sys.stdin.buffer)), office, error


bootstrap_time = time.monotonic()
startup = begin_interactive() if __name__ == "__main__" else ()
bootstrap_seconds = time.monotonic() - bootstrap_time

import uno
import unohelper
from com.sun.star.awt import XKeyHandler
from com.sun.star.connection import NoConnectException
from com.sun.star.frame import XStatusListener
from com.sun.star.lang import DisposedException
from com.sun.star.util import XModifyListener

from editor_trace import ENABLED, trace
from delimited import SEPARATORS, copy_display_values, import_rows
from calc_table import (edit_table, insert_column_chart, insert_sum_pivot, pivot_source, selected_data,
                        table_selection, table_states)
from calc_pivot import load_captions, save_captions
from arabic_tools import edit_cell, prepare_cell, edit as edit_arabic
from arabic_tools import grouped as text_undo, selection as text_selection
from slide_arabic import copy_notes_format, edit_slide_text, notes_shape, prepare_slide_text, selected_shape
from session_files import MAX_BYTES, FORMATS, VIEW_ONLY, OFFICE_TEMPLATES, local_path, save_copy, snapshot, update_owned_copy

PRINT_LOCK = threading.Lock()
WRITER_FORMATS = {".docx", ".odt", ".rtf", ".doc"}
WRITER_PACKAGE_FORMATS = {".docx", ".odt"}
PRESENTATION_FORMATS = {".pptx", ".odp", ".ppt"}
WRITER_FORMAT_COMMANDS = {
    "cut": ".uno:Cut", "copy": ".uno:Copy", "paste": ".uno:Paste",
    "bold": ".uno:Bold", "italic": ".uno:Italic", "underline": ".uno:Underline",
    "undo": ".uno:Undo", "redo": ".uno:Redo",
}


CALC_FORMAT_COMMANDS = {
    "wrap": ".uno:WrapText", "currency": ".uno:NumberFormatCurrency",
    "percent": ".uno:NumberFormatPercent", "freeze": ".uno:FreezePanes",
    "sheet_rtl": ".uno:SheetRightToLeft", "refresh_pivot": ".uno:RecalcPivotTable",
    "undo": ".uno:Undo", "redo": ".uno:Redo",
}

SLIDE_FORMAT_COMMANDS = {
    "insert_slide": ".uno:InsertPage", "duplicate_slide": ".uno:DuplicatePage",
    "delete_slide": ".uno:DeletePage", "move_slide_up": ".uno:MovePageUp",
    "move_slide_down": ".uno:MovePageDown", "slide_sorter": ".uno:SlideSorterMultiPaneGUI",
    "normal_slides": ".uno:NormalMultiPaneGUI", "slide_notes": ".uno:NotesMode",
    "slide_show": ".uno:Presentation", "show_from_slide": ".uno:PresentationCurrentSlide",
    "slide_text_box": ".uno:Text", "slide_rectangle": ".uno:Rect",
    "slide_ellipse": ".uno:Ellipse", "slide_table": ".uno:InsertTable",
    "slide_title_layout": ".uno:AssignLayout?WhatLayout:long=19",
    "slide_blank_layout": ".uno:AssignLayout?WhatLayout:long=20",
    "slide_themes": ".uno:SidebarDeck.SdMasterPagesDeck",
    "slide_transitions": ".uno:SidebarDeck.SdSlideTransitionDeck",
    "undo": ".uno:Undo", "redo": ".uno:Redo",
}


def send(**fields):
    with PRINT_LOCK:
        print(json.dumps(fields), flush=True)


def prop(name, value):
    item = uno.createUnoStruct("com.sun.star.beans.PropertyValue")
    item.Name, item.Value = name, value
    return item


def writer_search(doc, request):
    query, replacement = request["query"], request.get("replacement")
    if not 0 < len(query) <= 512 or replacement is not None and len(replacement) > 1024:
        raise ValueError("Writer search input exceeds limits")
    controller = doc.CurrentController
    cursor = controller.getViewCursor()
    match_case = request["match_case"]
    if replacement is not None:
        selected = text_selection(doc)
        if selected is None:
            return {"state": "changed"}
        value = selected.String
        if (value if match_case else value.casefold()) != (query if match_case else query.casefold()):
            return {"state": "changed"}
        with text_undo(doc, request["undo_label"]):
            cursor.String = replacement
            cursor.collapseToEnd()
        return {"state": "replaced"}
    descriptor = doc.createSearchDescriptor()
    descriptor.SearchString = query
    descriptor.SearchCaseSensitive = match_case
    descriptor.SearchRegularExpression = False
    match = doc.findNext(cursor.getEnd(), descriptor)
    if match is None:
        match = doc.findFirst(descriptor)
    return {"state": "found" if match is not None and controller.select(match) else "missing"}


def writer_insert(doc, request):
    kind = request["kind"]
    if kind == "table":
        rows, columns = request["rows"], request["columns"]
        if not 1 <= rows <= 100 or not 1 <= columns <= 20:
            raise ValueError("Writer table outside its size budget")
        content = doc.createInstance("com.sun.star.text.TextTable")
        content.initialize(rows, columns)
    elif kind == "comment":
        text = request["value"]
        if not text.strip() or len(text) > 2048:
            raise ValueError("Expected a bounded Writer comment")
        content = doc.createInstance("com.sun.star.text.TextField.Annotation")
        content.Author = "MoDocs"
        content.Content = text
    elif kind == "contents":
        content = doc.createInstance("com.sun.star.text.ContentIndex")
        content.CreateFromOutline = True
        content.Level = 3
        content.Title = request["title"]
    else:
        raise ValueError("Unknown Writer insertion")
    return insert_writer_content(doc, content, request["undo_label"], kind == "contents")


def insert_writer_content(doc, content, undo_label, update_index=False):
    selected = text_selection(doc)
    if selected is None:
        raise ValueError("Expected a Writer text position")
    anchor = selected.getEnd()
    with text_undo(doc, undo_label):
        anchor.getText().insertTextContent(anchor, content, False)
        if update_index:
            content.update()
    return {}


def writer_contents_update(doc):
    indexes = doc.getDocumentIndexes()
    for index in range(indexes.getCount()):
        toc = indexes.getByIndex(index)
        if toc.supportsService("com.sun.star.text.ContentIndex"):
            toc.update()
    return {}


def staged_picture(request, provider):
    path = local_path(request["path"])
    if path.suffix != ".png":
        raise ValueError("Expected a staged PNG image")
    graphic = provider.queryGraphic((prop("URL", path.as_uri()),))
    if graphic is None:
        raise ValueError("Could not decode the staged image")
    pixels = graphic.SizePixel
    if pixels.Width <= 0 or pixels.Height <= 0:
        raise ValueError("Image has no raster dimensions")
    return graphic, pixels


def writer_picture(doc, request, provider):
    graphic, pixels = staged_picture(request, provider)
    style = writer_page_style(doc)
    max_width = style.Width - style.LeftMargin - style.RightMargin
    max_height = style.Height - style.TopMargin - style.BottomMargin
    if max_width <= 0 or max_height <= 0:
        raise ValueError("Writer page has no picture area")
    scale = min(2540.0 / 96, max_width / pixels.Width, max_height / pixels.Height)
    picture = doc.createInstance("com.sun.star.text.TextGraphicObject")
    picture.AnchorType = uno.Enum("com.sun.star.text.TextContentAnchorType", "AS_CHARACTER")
    picture.Graphic = graphic
    picture.Width = max(1, round(pixels.Width * scale))
    picture.Height = max(1, round(pixels.Height * scale))
    return insert_writer_content(doc, picture, request["undo_label"])


def slide_picture(doc, request, provider):
    graphic, pixels = staged_picture(request, provider)
    page = doc.CurrentController.CurrentPage
    if page.Width <= 0 or page.Height <= 0:
        raise ValueError("Slide has no picture area")
    scale = min(2540.0 / 96, page.Width * .8 / pixels.Width, page.Height * .8 / pixels.Height)
    size = uno.createUnoStruct("com.sun.star.awt.Size", max(1, round(pixels.Width * scale)),
                              max(1, round(pixels.Height * scale)))
    position = uno.createUnoStruct("com.sun.star.awt.Point", (page.Width - size.Width) // 2,
                                  (page.Height - size.Height) // 2)
    picture = doc.createInstance("com.sun.star.drawing.GraphicObjectShape")
    picture.setSize(size)
    picture.setPosition(position)
    picture.Graphic = graphic
    with text_undo(doc, request["undo_label"]):
        page.add(picture)
    doc.CurrentController.select(picture)
    return {}


def writer_track(doc, enabled):
    if doc.RecordChanges != enabled:
        doc.RecordChanges = enabled
        doc.setModified(True)
    return {"enabled": bool(doc.RecordChanges)}


def writer_review(doc, action, dispatcher):
    commands = {
        "next": ".uno:NextTrackedChange",
        "previous": ".uno:PreviousTrackedChange",
        "accept": ".uno:AcceptTrackedChange",
        "reject": ".uno:RejectTrackedChange",
    }
    if not doc.Redlines.createEnumeration().hasMoreElements():
        return {"applied": False}
    result = dispatcher.executeDispatch(doc.CurrentController.Frame, commands[action], "", 0, ())
    success = uno.getConstantByName("com.sun.star.frame.DispatchResultState.SUCCESS")
    return {"applied": result is not None and result.State == success}


class WriterCommandStatus(unohelper.Base, XStatusListener):
    def __init__(self):
        self.state = {"enabled": False, "checked": None}

    def statusChanged(self, event):
        self.state = {"enabled": event.IsEnabled,
                      "checked": event.State if isinstance(event.State, bool) else None}

    def disposing(self, event):
        self.state = {"enabled": False, "checked": None}


def writer_command_state(frame, transformer, command):
    url = uno.createUnoStruct("com.sun.star.util.URL")
    url.Complete = command
    parsed, url = transformer.parseStrict(url)
    dispatch = frame.queryDispatch(url, "_self", 0) if parsed else None
    listener = WriterCommandStatus()
    if dispatch is not None:
        dispatch.addStatusListener(listener, url)
        try:
            return listener.state
        finally:
            dispatch.removeStatusListener(listener, url)
    return listener.state


def writer_format(frame, transformer, dispatcher, action=None):
    return format_selection(frame, transformer, dispatcher, WRITER_FORMAT_COMMANDS, action)


def format_selection(frame, transformer, dispatcher, commands, action=None):
    if action is None:
        return {"states": {key: writer_command_state(frame, transformer, command)
                           for key, command in commands.items()}}
    command = commands[action]
    if not writer_command_state(frame, transformer, command)["enabled"]:
        return {"dispatched": False}
    # UNO Undo and Redo can return an empty result after a successful mutation.
    dispatcher.executeDispatch(frame, command, "_self", 0, (prop("OnMainThread", True),))
    return {"dispatched": True}


def add_notes(doc, text, title, dispatcher, toolkit):
    controller = doc.CurrentController
    page = controller.CurrentPage
    notes = notes_shape(page)
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    if notes is None or notes.String or not text.strip() or len(text) > 4096:
        raise ValueError("Expected an empty notes placeholder and bounded note text")

    def dispatch(command):
        dispatcher.executeDispatch(controller.Frame, ".uno:" + command, "_self", 0, (prop("OnMainThread", True),))
        toolkit.reschedule()
        toolkit.waitUntilAllIdlesDispatched()

    notes_page = page.getNotesPage()
    old_order = notes.ZOrder
    added = False
    dispatch("NotesMode")
    try:
        with text_undo(doc, title):
            replacement = doc.createInstance("com.sun.star.presentation.NotesShape")
            notes_page.add(replacement)
            added = True
            replacement.Style = notes.Style
            replacement.Position, replacement.Size = notes.Position, notes.Size
            replacement.String = text
            copy_notes_format(notes, replacement)
            # SdDrawPage.remove() unregisters the presentation role before
            # recording undo. Impress Delete retains that role on restoration.
            if not controller.select(notes) or selected_shape(doc) != notes:
                raise RuntimeError("Cannot select the original presenter notes placeholder")
            dispatch("Delete")
            if notes_shape(page) != replacement:
                raise RuntimeError("Impress did not replace the selected notes placeholder")
            if replacement.ZOrder != old_order:
                replacement.ZOrder = old_order
            if replacement.String != text:
                raise RuntimeError("Impress did not commit the presenter note")
    except Exception:
        # Undo only the group created by this call if a native edit failed.
        if added and doc.UndoManager.isUndoPossible() and doc.UndoManager.CurrentUndoActionTitle == title:
            doc.UndoManager.undo()
        raise
    finally:
        dispatch("NormalMultiPaneGUI")
    return {}


def writer_style(doc, request):
    names = {"body": "Text body", "title": "Title", "h1": "Heading 1", "h2": "Heading 2", "h3": "Heading 3"}
    style = names[request["style"]]
    if text_selection(doc) is None:
        raise ValueError("Expected a Writer text position")
    cursor = doc.CurrentController.getViewCursor()
    if cursor.ParaStyleName != style:
        with text_undo(doc, request["undo_label"]):
            cursor.ParaStyleName = style
    return {}


def writer_spell(doc, checker):
    controller = doc.CurrentController
    if text_selection(doc) is None:
        return {"state": "empty"}
    view = controller.getViewCursor()
    word_range = view
    if view.isCollapsed():
        start = view.getStart()
        word_range = start.getText().createTextCursorByRange(start)
        if not word_range.isStartOfWord() and not word_range.gotoStartOfWord(False):
            return {"state": "empty"}
        if not word_range.gotoEndOfWord(True):
            return {"state": "empty"}
    word = word_range.String
    if not word or len(word) > 64 or any(character.isspace() for character in word):
        return {"state": "empty"}
    arabic = any(unicodedata.bidirectional(character) == "AL" for character in word)
    locale = view.CharLocaleComplex if arabic else view.CharLocale
    preferred = "ar" if arabic else "en"
    if not locale or locale.Language != preferred or not checker.hasLocale(locale):
        locale = uno.createUnoStruct("com.sun.star.lang.Locale")
        locale.Language, locale.Country = ("ar", "EG") if arabic else ("en", "US")
    if not checker.hasLocale(locale):
        return {"state": "dictionary"}
    if checker.isValid(word, locale, ()):
        return {"state": "valid"}
    alternatives = checker.spell(word, locale, ())
    suggestions = alternatives.getAlternatives()[:10] if alternatives else ()
    if not suggestions or (word_range is not view and not controller.select(word_range)):
        return {"state": "missing"}
    return {"state": "suggestions", "word": word, "suggestions": suggestions}


def writer_page_style(doc):
    name = doc.CurrentController.getViewCursor().PageStyleName
    return doc.getStyleFamilies().getByName("PageStyles").getByName(name)


def writer_rtl_defaults(doc):
    mode = uno.getConstantByName("com.sun.star.text.WritingMode2.RL_TB")
    undo = doc.UndoManager
    undo.lock()
    try:
        writer_page_style(doc).WritingMode = mode
        standard = doc.StyleFamilies.getByName("ParagraphStyles").getByName("Standard")
        standard.WritingMode = mode
    finally:
        undo.unlock()
    doc.setModified(False)


def writer_page(doc, request):
    mode = request["mode"]
    cursor = doc.CurrentController.getViewCursor()
    style = writer_page_style(doc)
    if mode == "measure":
        return {"style": cursor.PageStyleName, "width": style.Width, "height": style.Height,
                "left": style.LeftMargin, "right": style.RightMargin, "top": style.TopMargin, "bottom": style.BottomMargin}
    with text_undo(doc, request["undo_label"]):
        if mode in ("portrait", "landscape"):
            landscape = mode == "landscape"
            if style.IsLandscape != landscape:
                style.setPropertyValues(("IsLandscape", "Width", "Height"), (landscape, style.Height, style.Width))
        elif mode == "header":
            style.HeaderIsOn = True
            cursor.gotoRange(style.HeaderText.getEnd(), False)
        elif mode == "footer":
            style.FooterIsOn = True
            cursor.gotoRange(style.FooterText.getEnd(), False)
        elif mode == "margins":
            left, right, top, bottom = (request[name] for name in ("left", "right", "top", "bottom"))
            if (request["style"] != cursor.PageStyleName or min(left, right, top, bottom) < 0
                    or left + right >= style.Width or top + bottom >= style.Height):
                raise ValueError("Writer margins exceed the current page style")
            style.setPropertyValues(("LeftMargin", "RightMargin", "TopMargin", "BottomMargin"), (left, right, top, bottom))
        else:
            raise ValueError("Unknown Writer page action")
    return {}


class TabEvents(unohelper.Base, XModifyListener, XKeyHandler):
    def __init__(self, tab, extension):
        self.tab = tab
        self.generation = 0
        self.saved = 0
        self.published = None
        self.shortcuts = {
            uno.getConstantByName("com.sun.star.awt.Key." + key): command
            for key, command in [("O", "open"), ("N", "new"), ("S", "save"),
                                 ("W", "close"), ("P", "print"), ("TAB", "next"), ("K", "search")]
        }
        if extension in WRITER_FORMATS:
            self.shortcuts[uno.getConstantByName("com.sun.star.awt.Key.H")] = "writerSearch"
            self.shortcuts[uno.getConstantByName("com.sun.star.awt.Key.F7")] = "writerSpell"
        self.shift_shortcuts = {
            uno.getConstantByName("com.sun.star.awt.Key." + key): command
            for key, command in [("S", "saveAs"), ("TAB", "previous"), ("A", "findTab"), ("T", "reopenTab")]
        }
        if extension in WRITER_PACKAGE_FORMATS:
            self.shift_shortcuts[uno.getConstantByName("com.sun.star.awt.Key.E")] = "writerTrack"
        self.view_shortcuts = {
            uno.getConstantByName("com.sun.star.awt.Key.F11"): "fullScreen",
            uno.getConstantByName("com.sun.star.awt.Key.F12"): "distractionFree",
        }

    def modified(self, event):
        was_clean = self.generation == self.saved
        self.generation += 1
        if was_clean:
            send(event="changed", tab=self.tab)

    def disposing(self, event):
        pass

    def command(self, event):
        if event.Modifiers == 7:
            return self.view_shortcuts.get(event.KeyCode)
        if event.Modifiers == 3:
            return self.shift_shortcuts.get(event.KeyCode)
        if event.Modifiers == 2:
            return self.shortcuts.get(event.KeyCode)
        return None

    def keyPressed(self, event):
        command = self.command(event)
        if command:
            send(event=command, tab=self.tab)
            return True
        return False

    def keyReleased(self, event):
        return self.command(event) is not None


class Editor:
    def __init__(self, program, session, shared_pipe=None, ui_language="en-US", started_office=None):
        self.session = session
        self.tabs = {}
        if shared_pipe:
            pipe, self.office, started = shared_pipe, None, time.monotonic()
        else:
            pipe, self.office, started = started_office or launch_private_office(program, session, ui_language)
        address = "pipe,name=" + pipe + ";urp"
        local = uno.getComponentContext()
        resolver = local.ServiceManager.createInstanceWithContext("com.sun.star.bridge.UnoUrlResolver", local)
        deadline = time.monotonic() + 35
        while True:
            try:
                self.context = resolver.resolve("uno:" + address + ";StarOffice.ComponentContext")
                break
            except NoConnectException:
                if time.monotonic() >= deadline or (self.office is not None and self.office.poll() not in (None, 0)):
                    raise RuntimeError("startup")
                time.sleep(0.1)
        self.desktop = self.service("com.sun.star.frame.Desktop")
        trace("engine-connected", shared=bool(shared_pipe))
        self.toolkit = self.service("com.sun.star.awt.Toolkit")
        self.connection_ms = int((time.monotonic() - started) * 1000)

    def service(self, name):
        return self.context.ServiceManager.createInstanceWithContext(name, self.context)

    def open(self, req):
        opened = time.monotonic()
        tab = req["tab"]
        folder = self.session / str(int(tab))
        folder.mkdir()
        frame = peer = None
        try:
            ext = ".docx"
            template_filter = None
            delimited = None
            url = "private:factory/swriter"
            if req.get("path"):
                copy = snapshot(req["path"], folder)
                url, ext = copy.as_uri(), copy.suffix
                if ext in SEPARATORS:
                    delimited = copy
                    url, ext = "private:factory/scalc", ".xlsx"
                elif ext in OFFICE_TEMPLATES:
                    template_filter, ext = OFFICE_TEMPLATES[ext]
            else:
                template = req.get("template", "blank")
                if template in ("sheet", "budget", "ods", "xls"):
                    url = "private:factory/scalc"
                    ext = {"ods": ".ods", "xls": ".xls"}.get(template, ".xlsx")
                elif template in ("presentation", "slides", "odp", "ppt"):
                    url, ext = "private:factory/simpress", {"odp": ".odp", "ppt": ".ppt"}.get(template, ".pptx")
                elif template == "text":
                    ext = ".txt"
                elif template == "odt":
                    ext = ".odt"
                elif template == "rtf":
                    ext = ".rtf"
                elif template == "doc":
                    ext = ".doc"
                elif template not in ("blank", "minutes"):
                    raise ValueError("Unknown template")
            peer_start = time.monotonic()
            snapshot_ms = int((peer_start - opened) * 1000)
            parent = int(req["host"])
            system = uno.getConstantByName("com.sun.star.lang.SystemDependent.SYSTEM_WIN32")
            peer = uno.invoke(self.toolkit, "createSystemChild",
                              (uno.Any("hyper", parent), uno.ByteSequence(b""), system))
            if peer is None:
                raise RuntimeError("embed")
            frame = self.service("com.sun.star.frame.Frame")
            frame.initialize(peer)
            frame.setName("MoDocsTab" + str(tab))
            self.desktop.getFrames().append(frame)
            peer.setPosSize(0, 0, req["width"], req["height"], 15)
            peer.setVisible(True)
            options = (prop("MacroExecutionMode", uno.getConstantByName("com.sun.star.document.MacroExecMode.NEVER_EXECUTE")),
                       prop("UpdateDocMode", uno.getConstantByName("com.sun.star.document.UpdateDocMode.NO_UPDATE")),
                       prop("PickListEntry", False), prop("Silent", True), prop("ReadOnly", ext in VIEW_ONLY))
            if template_filter:
                options += (prop("FilterName", template_filter), prop("AsTemplate", True))
            elif ext == ".txt" and req.get("path"):
                options += (prop("FilterName", FORMATS[ext]), prop("FilterOptions", "UTF8"),)
            elif ext in (".xls", ".ods", ".odt", ".rtf", ".doc", ".odp", ".ppt") and req.get("path"):
                options += (prop("FilterName", FORMATS[ext]),)
            load_start = time.monotonic()
            doc = frame.loadComponentFromURL(url, "_self", 0, options)
            prepare_start = time.monotonic()
            if doc is None or doc.CurrentController.Frame != frame:
                raise RuntimeError("embed")
            hwnd = int(peer.getWindowHandle(uno.ByteSequence(b""), system))
            if not ctypes.windll.user32.IsChild(ctypes.c_void_p(parent), ctypes.c_void_p(hwnd)):
                raise RuntimeError("embed")
            frame.LayoutManager.hideElement("private:resource/menubar/menubar")
            frame.LayoutManager.hideElement("private:resource/toolbar/standardbar")
            if not req.get("path"):
                arabic = req.get("arabic", False)
                if arabic and ext in WRITER_FORMATS:
                    writer_rtl_defaults(doc)
                if template == "minutes":
                    doc.Text.String = ("محضر اجتماع\n\nجدول الأعمال\n\nالقرارات\n\nالإجراءات التالية" if arabic
                                       else "Meeting notes\n\nAgenda\n\nDecisions\n\nNext actions")
                elif template == "budget":
                    sheet = doc.Sheets.getByIndex(0)
                    sheet.getCellRangeByName("A1:B1").setDataArray((("البند", "المبلغ") if arabic else ("Item", "Amount"),))
                    sheet.getCellRangeByName("A12").String = "المجموع" if arabic else "Total"
                    sheet.getCellRangeByName("B12").Formula = "=SUM(B2:B11)"
                elif template == "slides":
                    page = doc.DrawPages.getByIndex(0)
                    shape = doc.createInstance("com.sun.star.drawing.TextShape")
                    position = uno.createUnoStruct("com.sun.star.awt.Point")
                    position.X, position.Y = 2000, 2000
                    size = uno.createUnoStruct("com.sun.star.awt.Size")
                    size.Width, size.Height = 19000, 3500
                    shape.Size, shape.Position = size, position
                    page.add(shape)
                    shape.String = "عنوان العرض" if arabic else "Presentation title"
                    shape.CharHeight = 32
            if req.get("path") and ext == ".xlsx" and delimited is None:
                load_captions(copy, doc)
            events = TabEvents(tab, ext)
            events.delimited_page = None
            events.delimited_widths = ()
            if delimited is not None:
                sheet = doc.Sheets.getByIndex(0)
                # Calc returns different SheetCell wrappers for the same sheet. The drawing
                # page retains its UNO identity through rename and move, and dies on deletion.
                events.delimited_page = sheet.DrawPage
                doc.lockControllers()
                try:
                    undo = doc.UndoManager
                    undo.lock()
                    try:
                        events.delimited_widths = import_rows(delimited, sheet)
                    finally:
                        undo.unlock()
                finally:
                    doc.unlockControllers()
                doc.setModified(False)
            doc.addModifyListener(events)
            doc.CurrentController.addKeyHandler(events)
            self.tabs[tab] = (doc, frame, events, ext, folder, hwnd)
            completed = time.monotonic()
            return {"hwnd": hwnd, "tracking_changes": ext in WRITER_PACKAGE_FORMATS and bool(doc.RecordChanges),
                    "snapshot_ms": snapshot_ms, "model_ms": int((completed - load_start) * 1000),
                    "peer_ms": int((load_start - peer_start) * 1000),
                    "load_ms": int((prepare_start - load_start) * 1000),
                    "prepare_ms": int((completed - prepare_start) * 1000),
                    "uno_connect_ms": self.connection_ms, "import_ms": IMPORT_MS}
        except Exception:
            try:
                if frame is not None:
                    frame.dispose()
                elif peer is not None:
                    peer.dispose()
            except DisposedException:
                pass
            finally:
                shutil.rmtree(folder, ignore_errors=True)
            raise

    def dispatch(self, req):
        cmd, tab = req["cmd"], req["tab"]
        if cmd == "open":
            return self.open(req)
        doc, frame, events, ext, folder, hwnd = self.tabs[tab]
        def model(stage):
            if ENABLED:
                trace(stage, tab=tab, generation=events.generation, saved=events.saved,
                      modified=bool(doc.isModified()))
        def preserve_dirty_state(was_dirty):
            # The interactive surface is disabled for an explicit copy/export.
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            doc.setModified(bool(was_dirty))
            if not was_dirty:
                events.saved = events.generation
                send(event="clean", tab=tab)

        def write_document(staged, options):
            chart_counts = []
            if staged.suffix == ".xls":
                for sheet in doc.Sheets:
                    cursor = sheet.createCursor()
                    cursor.gotoEndOfUsedArea(False)
                    area = cursor.RangeAddress
                    if area.EndRow >= 65536 or area.EndColumn >= 256:
                        raise ValueError("Worksheet exceeds Excel 97–2003 dimensions")
                    charts = sheet.Charts
                    chart_counts.append(charts.Count)
                    if (sheet.getDataPilotTables().Count or sheet.DrawPage.Count != charts.Count or
                            any(shape.ShapeType != "com.sun.star.drawing.OLE2Shape" or
                                shape.CLSID.lower() != "12dcae26-281f-416f-a234-c3086127382e" for shape in sheet.DrawPage) or
                            any(chart.EmbeddedObject.Diagram.DiagramType != "com.sun.star.chart.BarDiagram" for chart in charts)):
                        raise ValueError("Binary workbook objects need a rich workbook copy")
            doc.storeToURL(staged.as_uri(), options)
            if any(chart_counts):
                from binary_sheet import check_xls
                if check_xls(staged) != chart_counts:
                    raise ValueError("Binary export omitted a worksheet chart")
            if staged.suffix == ".xlsx":
                save_captions(staged, doc)

        if cmd == "focus":
            frame.activate()
            frame.getComponentWindow().setFocus()
        elif cmd == "ui_locale":
            provider = self.service("com.sun.star.configuration.ConfigurationProvider")
            config = provider.createInstanceWithArguments("com.sun.star.configuration.ConfigurationAccess",
                                                          (prop("nodepath", "/org.openoffice.Setup/L10N"),))
            descriptions = self.service("com.sun.star.frame.UICommandDescription")
            writer_commands = descriptions.getByName("com.sun.star.text.TextDocument")
            spacing = writer_commands.getByName(".uno:LineSpacing")
            tooltip = next(value.Value for value in spacing if value.Name == "TooltipLabel")
            return {"locale": config.getPropertyValue("ooLocale"), "line_spacing_tooltip": tooltip}
        elif cmd == "arabic":
            if ext in VIEW_ONLY:
                raise ValueError("Read-only")
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            if req["action"].startswith("cell_") and ext in (".xls", ".xlsx", ".ods"):
                if req["action"] == "cell_prepare":
                    return prepare_cell(doc, events)
                return edit_cell(doc, events, req)
            if req["action"].startswith("slide_") and ext in PRESENTATION_FORMATS:
                if req["action"] == "slide_prepare":
                    result = prepare_slide_text(doc, events)
                    if ENABLED:
                        selection = doc.CurrentSelection
                        count = selection.Count if hasattr(selection, "getByIndex") else int(selection is not None)
                        obj = selection.getByIndex(0) if count == 1 and hasattr(selection, "getByIndex") else selection
                        kind = obj.getShapeType() if hasattr(obj, "getShapeType") else "other"
                        trace("slide-prepare", tab=tab, selection_count=count, kind=kind, state=result["state"])
                    return result
                return edit_slide_text(doc, events, req,
                                       self.service("com.sun.star.frame.DispatchHelper"), self.toolkit)
            result = edit_arabic(doc, events, req)
            trace("arabic-" + req["action"], tab=tab, state=result["state"])
            return result
        elif cmd in ("writer_search", "writer_insert", "writer_page", "writer_style"):
            if ext not in WRITER_FORMATS:
                raise ValueError("Expected an editable Writer format")
            if cmd == "writer_insert" and req["kind"] == "contents" and ext not in WRITER_PACKAGE_FORMATS:
                raise ValueError("Expected a Writer format with table of contents support")
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            operations = {"writer_search": writer_search, "writer_insert": writer_insert,
                          "writer_page": writer_page, "writer_style": writer_style}
            return operations[cmd](doc, req)
        elif cmd == "writer_track":
            if ext not in WRITER_PACKAGE_FORMATS:
                raise ValueError("Expected a Writer format with tracked changes")
            return writer_track(doc, bool(req["enabled"]))
        elif cmd == "writer_review":
            if ext not in WRITER_PACKAGE_FORMATS:
                raise ValueError("Expected a Writer format with tracked changes")
            return writer_review(doc, req["action"], self.service("com.sun.star.frame.DispatchHelper"))
        elif cmd == "calc_address_box" and ENABLED and ext in (".xlsx", ".ods", ".xls"):
            # Read the visible Calc name box while the desktop harness operates it.
            self.toolkit.reschedule()
            window = self.service("com.sun.star.ui.test.UITest").getTopFocusWindow()
            box = window.getChild("pos_window")
            state = {item.Name: item.Value for item in box.getState()}
            return {"focused": state["HasFocus"] == "true", "text": state["Text"]}
        elif cmd == "calc_selection" and ext in (".xlsx", ".ods", ".xls"):
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            selected = doc.CurrentSelection
            if hasattr(selected, "getRangeAddress"):
                area = selected.RangeAddress
                return {"sheet": selected.Spreadsheet.Name, "column": area.StartColumn, "row": area.StartRow,
                        "endColumn": area.EndColumn, "endRow": area.EndRow}
            return {"column": -1, "row": -1, "endColumn": -1, "endRow": -1}
        elif cmd == "writer_web_state" and ENABLED and ext in {".docx", ".odt"}:
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            cursor = doc.Text.createTextCursor()
            cursor.gotoEnd(False)
            cursor.gotoStartOfParagraph(True)
            text = cursor.String
            cursor.collapseToEnd()
            cursor.goLeft(1, False)
            cursor.goLeft(1, True)
            return {"space": text.endswith(" "), "linked": cursor.HyperLinkURL in {
                "http://www.iegy.net", "http://www.iegy.net/", "https://www.iegy.net", "https://www.iegy.net/"}}
        elif cmd == "slide_pages" and ENABLED and ext in PRESENTATION_FORMATS:
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            notes = [notes_shape(page) for page in doc.DrawPages]
            return {"texts": ["\n".join(shape.String for shape in page if hasattr(shape, "getString"))
                              for page in doc.DrawPages],
                    "notes": [shape.String if shape is not None else None for shape in notes],
                    "empty_notes": [shape.IsEmptyPresentationObject if shape is not None else None for shape in notes]}
        elif cmd == "slide_show_running" and ENABLED and ext in PRESENTATION_FORMATS:
            self.toolkit.reschedule()
            return {"running": doc.Presentation.isRunning()}
        elif cmd in ("writer_format_state", "writer_format", "calc_format_state", "calc_format",
                     "slide_format_state", "slide_format"):
            if cmd.startswith("calc_") and ext in (".xls", ".ods", ".xlsx"):
                commands = CALC_FORMAT_COMMANDS
            elif cmd.startswith("writer_") and ext in WRITER_FORMATS:
                commands = WRITER_FORMAT_COMMANDS
            elif cmd.startswith("slide_") and ext in PRESENTATION_FORMATS:
                commands = SLIDE_FORMAT_COMMANDS
            else:
                raise ValueError("Formatting command does not match the active document")
            if doc.isReadonly():
                raise ValueError("Expected an editable document")
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            transformer = self.service("com.sun.star.util.URLTransformer")
            if cmd.endswith("_state"):
                result = format_selection(frame, transformer, None, commands)
                if cmd == "calc_format_state":
                    result["states"].update(table_states(table_selection(doc)))
                    source = selected_data(doc, ext)
                    result["states"]["column_chart"] = {"enabled": source is not None, "checked": None}
                    result["states"]["sum_pivot"] = {"enabled": ext != ".xls" and pivot_source(doc, source), "checked": None}
                elif cmd == "slide_format_state":
                    if ENABLED:
                        trace("slide-menu", tab=tab, pages=doc.DrawPages.Count,
                              page=getattr(doc.CurrentController.CurrentPage, "Number", None),
                              duplicate=result["states"]["duplicate_slide"]["enabled"],
                              redo=result["states"]["redo"]["enabled"],
                              layout=result["states"]["slide_title_layout"]["enabled"],
                              normal=result["states"]["normal_slides"]["checked"])
                    normal = result["states"]["normal_slides"]["checked"] is True
                    result["states"]["slide_picture"] = {
                        "enabled": ext != ".ppt" and normal, "checked": None}
                    notes = notes_shape(doc.CurrentController.CurrentPage) if normal else None
                    result["states"]["slide_add_notes"] = {"enabled": notes is not None and not notes.String, "checked": None}
                return result
            if cmd == "calc_format" and req["action"] == "column_chart":
                return insert_column_chart(doc, selected_data(doc, ext), req["undo_label"])
            if cmd == "calc_format" and req["action"] == "sum_pivot":
                if ext == ".xls":
                    return {"dispatched": False}
                return insert_sum_pivot(doc, selected_data(doc, ext), req["undo_label"], req["sheet_label"])
            if cmd == "calc_format" and req["action"] in ("autofilter", "sort_ascending", "sort_descending"):
                return edit_table(doc, table_selection(doc), req["action"])
            return format_selection(frame, transformer, self.service("com.sun.star.frame.DispatchHelper"),
                                    commands, req["action"])
        elif cmd == "writer_picture":
            if ext not in WRITER_PACKAGE_FORMATS:
                raise ValueError("Expected a Writer format with embedded picture support")
            return writer_picture(doc, req, self.service("com.sun.star.graphic.GraphicProvider"))
        elif cmd == "slide_picture":
            if ext not in (".pptx", ".odp") or doc.isReadonly():
                raise ValueError("Expected an editable presentation")
            transformer = self.service("com.sun.star.util.URLTransformer")
            if writer_command_state(frame, transformer, SLIDE_FORMAT_COMMANDS["normal_slides"])["checked"] is not True:
                raise ValueError("Select a slide in normal view")
            return slide_picture(doc, req, self.service("com.sun.star.graphic.GraphicProvider"))
        elif cmd == "slide_add_notes":
            if ext not in PRESENTATION_FORMATS or doc.isReadonly():
                raise ValueError("Expected an editable presentation")
            return add_notes(doc, req["text"], req["undo_label"],
                             self.service("com.sun.star.frame.DispatchHelper"), self.toolkit)
        elif cmd == "writer_contents_update":
            if ext not in WRITER_PACKAGE_FORMATS:
                raise ValueError("Expected a Writer format with table of contents support")
            return writer_contents_update(doc)
        elif cmd == "writer_spell":
            if ext not in WRITER_FORMATS:
                raise ValueError("Expected an editable Writer format")
            # The manager exposes both XSpellChecker and the older numeric
            # XSpellChecker1 overloads. The bundled Hunspell implementation
            # exposes the Locale-based interface directly.
            checker = self.service("org.openoffice.lingu.MySpellSpellChecker")
            return {"state": "dictionary"} if checker is None else writer_spell(doc, checker)
        elif cmd == "dirty":
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            model("dirty-query")
            return {"dirty": events.generation != events.saved or doc.isModified()}
        elif cmd == "recovery":
            generation = events.generation
            if generation == req.get("generation"):
                return {"changed": False}
            recovery_ext = {".xls": ".xlsx", ".ppt": ".pptx"}.get(ext, ext)
            target = folder / ("recovery" + recovery_ext)
            target.unlink(missing_ok=True)
            options = (prop("FilterName", FORMATS[recovery_ext]), prop("Overwrite", False))
            if ext == ".txt":
                options += (prop("FilterOptions", "UTF8"),)
            save_copy(str(target), recovery_ext, lambda staged: write_document(staged, options))
            return {"changed": True, "generation": generation}
        elif cmd == "export_delimited":
            target = Path(req["path"])
            separator = SEPARATORS[target.suffix.lower()]
            if ext not in (".xls", ".xlsx", ".ods"):
                raise ValueError("Expected a spreadsheet")
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            sheet = doc.CurrentController.ActiveSheet
            index = sheet.getCellByPosition(0, 0).CellAddress.Sheet + 1
            widths = events.delimited_widths if events.delimited_page is not None and sheet.DrawPage == events.delimited_page else ()
            was_dirty = events.generation != events.saved or doc.isModified()

            def export(staged):
                with TemporaryDirectory(dir=folder) as temp:
                    output = Path(temp) / ("table" + staged.suffix)
                    # An explicit sheet number makes Calc emit table-SHEETNAME.
                    # The private folder also isolates any empty base file.
                    options = f"{ord(separator)},34,76,1,,0,true,false,true,false,false,{index}"
                    doc.storeToURL(output.as_uri(), (prop("FilterName", "Text - txt - csv (StarCalc)"),
                                   prop("FilterOptions", options), prop("Overwrite", False)))
                    exports = [p for p in Path(temp).iterdir() if p != output and p.suffix == staged.suffix]
                    if len(exports) != 1 or exports[0].stat().st_size > MAX_BYTES:
                        raise ValueError("Expected one bounded selected-sheet export")
                    copy_display_values(exports[0], staged, widths, MAX_BYTES)

            try:
                save_copy(target, target.suffix.lower(), export)
            finally:
                preserve_dirty_state(was_dirty)
        elif cmd == "export_pdf":
            if ext in PRESENTATION_FORMATS:
                pdf_filter = "impress_pdf_Export"
            elif ext in (".xls", ".ods", ".xlsx"):
                pdf_filter = "calc_pdf_Export"
            else:
                pdf_filter = "writer_pdf_Export"
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            was_dirty = events.generation != events.saved or doc.isModified()
            options = (prop("FilterName", pdf_filter), prop("Overwrite", False))
            save_copy(req["path"], ".pdf", lambda target: doc.storeToURL(target.as_uri(), options))
            preserve_dirty_state(was_dirty)
        elif cmd in ("save", "save_copy", "update"):
            # Let native keystrokes already delivered to the frame reach the model.
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            rich_copy = {".xls": ".xlsx", ".ppt": ".pptx"}.get(ext)
            save_ext = rich_copy if cmd == "save_copy" and Path(req["path"]).suffix.lower() == rich_copy else ext
            options = (prop("FilterName", FORMATS[save_ext]), prop("Overwrite", False))
            if ext == ".txt":
                options += (prop("FilterOptions", "UTF8"),)
            model("before-store")
            was_dirty = events.generation != events.saved or doc.isModified()
            target = Path(req["path"])
            def write(staged):
                write_document(staged, options)
            if cmd == "update":
                if not events.published or target != events.published[0]:
                    raise ValueError("Choose a new destination")
                digest = update_owned_copy(target, ext, events.published[1], write)
            else:
                digest = save_copy(target, save_ext, write, track_digest=cmd == "save")
            if cmd == "save_copy":
                preserve_dirty_state(was_dirty)
                return {}
            events.published = (target, digest)
            model("after-store")
            # Both SaveDocument and the dirty-close path disable this tab's
            # native input until publication completes. storeToURL can emit
            # modify callbacks while serializing a previously untitled Writer
            # document. Drain these before setting the clean baseline.
            self.toolkit.reschedule()
            self.toolkit.waitUntilAllIdlesDispatched()
            model("store-idles-drained")
            doc.setModified(False)
            # Calc includes embedded chart models when querying the workbook's
            # modified flag. Reset only charts covered by this successful save,
            # while native input is still disabled.
            if ext in (".xlsx", ".ods", ".xls") and doc.isModified():
                for sheet in doc.Sheets:
                    for chart in sheet.Charts:
                        component = chart.EmbeddedObject
                        if component.isModified():
                            component.setModified(False)
                doc.setModified(False)
            events.saved = events.generation
            model("clean-baseline")
            send(event="clean", tab=tab)
        elif cmd == "close":
            # The shell has completed the dirty/save/discard decision with input disabled.
            # Keep the listeners attached until disposal so a veto leaves a working tab.
            was_modified = False
            try:
                was_modified = ext not in VIEW_ONLY and doc.isModified()
                if was_modified:
                    doc.setModified(False)
                trace("frame-close-enter", tab=tab)
                # Route native view teardown through LibreOffice's UI dispatcher.
                # CloseFrame suspends this controller and honors close vetoes.
                result = self.service("com.sun.star.frame.DispatchHelper").executeDispatch(
                    frame, ".uno:CloseFrame", "_self", 0, (prop("OnMainThread", True),))
                success = uno.getConstantByName("com.sun.star.frame.DispatchResultState.SUCCESS")
                if result is None or result.State != success:
                    raise RuntimeError("Frame close refused")
            except DisposedException:
                # The peer can disappear before a second close reaches UNO.
                # Verify both ownership indicators before acknowledging teardown.
                pass
            except Exception:
                if was_modified:
                    try:
                        doc.setModified(True)
                    except DisposedException:
                        pass
                raise
            try:
                frames = self.desktop.getFrames()
                registered = any(frames.getByIndex(i) == frame for i in range(frames.getCount()))
                window_alive = bool(ctypes.windll.user32.IsWindow(ctypes.c_void_p(hwnd)))
                trace("frame-close-verified", tab=tab, registered=registered, window_alive=window_alive)
                if registered or window_alive:
                    raise RuntimeError("Frame still attached")
            except Exception:
                if was_modified:
                    try:
                        doc.setModified(True)
                    except DisposedException:
                        pass  # Preserve the close error when the model has also gone.
                raise
            trace("frame-close-return", tab=tab)
            del self.tabs[tab]
            try:
                shutil.rmtree(folder)
            except PermissionError:
                # The Office process can briefly retain a just-closed snapshot.
                # The shell also removes the entire session after engine exit.
                pass
        else:
            raise ValueError("Unknown operation")
        return {}


def main(program, session, requests, started_office, startup_error):
    editor = None
    for index, req in enumerate(requests):
        try:
            fresh = editor is None
            if fresh:
                if index == 0 and startup_error is not None:
                    raise startup_error
                editor = Editor(program, session, req.get("shared_pipe"), req.get("ui_language", "en-US"),
                                started_office if index == 0 else None)
            info = editor.dispatch(req)
            if req["cmd"] == "open" and not fresh:
                info.update(uno_connect_ms=0, import_ms=0)
            send(ok=True, **info)
        except Exception as error:
            # Send type and code location only. Paths, user text and UNO error messages stay private.
            import traceback
            site = traceback.extract_tb(error.__traceback__)[-1]
            send(ok=False, error=type(error).__name__ + "@" + Path(site.filename).name + "/" + str(site.lineno))
            if isinstance(error, DisposedException) and editor is not None:
                try:
                    editor.desktop.getFrames()
                except DisposedException:
                    # EOF tells the shell to use its disconnected-editor confirmation.
                    break
    if editor is not None and editor.office is not None:
        try:
            editor.desktop.terminate()
        except DisposedException:
            pass


IMPORT_MS = int((time.monotonic() - IMPORT_START - bootstrap_seconds) * 1000)

if __name__ == "__main__":
    main(*startup)
