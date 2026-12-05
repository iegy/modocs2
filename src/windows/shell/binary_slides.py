"""Preflight the passive PowerPoint 97–2003 slide and text subset."""
from hashlib import sha256
from struct import unpack_from

from office_input import ActiveContentError, ExternalLinkError


# MS-PPT document, slide, notes, master, view and text containers and their
# OfficeArt drawing containers. Program tags are checked separately.
CONTAINERS = {
    0x03E8, 0x03EE, 0x03F0, 0x03F2, 0x03F8, 0x03FA, 0x03FF, 0x0407,
    0x040B, 0x040C, 0x07D0, 0x07D5, 0x0FC8, 0x0FD9, 0x0FF0,
    0xF000, 0xF001, 0xF002, 0xF003, 0xF004, 0xF00D, 0xF011,
}
ATOMS = {
    0x03E9, 0x03EA, 0x03EF, 0x03F1, 0x03F3, 0x03F9, 0x03FB, 0x03FD, 0x03FE,
    0x0400, 0x0401, 0x07F0, 0x0BC3, 0x0F9F, 0x0FA0, 0x0FA1, 0x0FA2,
    0x0FA3, 0x0FA4, 0x0FA6, 0x0FA8, 0x0FA9, 0x0FAA, 0x0FB7, 0x0FD2,
    0x0FD8, 0x0FDA, 0x0FF8, 0x0FF9, 0x0FFA, 0xF006, 0xF008, 0xF009,
    0xF00A, 0xF00B, 0xF010, 0xF11E,
}
DRAW_PROPERTIES = {
    0x007F, 0x0080, 0x0081, 0x0082, 0x0083, 0x0084, 0x0085, 0x0087, 0x0088, 0x00BF,
    0x0147, 0x0180, 0x0181, 0x0183, 0x0193, 0x0194, 0x01BF, 0x01C0, 0x01C1, 0x01C2,
    0x01CB, 0x01D6, 0x01D7, 0x01FF, 0x0201, 0x023F, 0x0301, 0x0304, 0x033F,
}
DOCUMENTS = {0x03E8, 0x03EE, 0x03F0, 0x03F8}
PERSIST_DIRECTORY, USER_EDIT = 0x1772, 0x0FF5
# Exact passive timeline boilerplate written even for a blank deck by the
# pinned MS PowerPoint 97 exporter. Other program/timeline payloads are refused.
DEFAULT_TIMELINES = {
    "c1a89856f8961f47c16c35e36233ef17b5bcca5fb76501bb65d260cbd824dbc5",
    "d215b0e2a9067ef780b7d8f7a2dda46be103896628afac91aaecc63d3c62107d",
}


def records(data):
    start = 0
    while start < len(data):
        if len(data) - start < 8:
            raise ValueError("Incomplete presentation record header")
        options, kind, size = unpack_from("<HHI", data, start)
        end = start + 8 + size
        if end > len(data):
            raise ValueError("Presentation record exceeds its container")
        yield start, kind, options, data[start + 8:end]
        start = end


def check_timeline(body):
    if len(body) != 346:
        raise ActiveContentError("Unsupported presentation timeline size")
    tags = list(records(body))
    if len(tags) != 1 or tags[0][1:3] != (5002, 15):
        raise ActiveContentError("Unsupported presentation program tag")
    parts = list(records(tags[0][3]))
    if (len(parts) != 2 or parts[0][1:3] != (4026, 0) or parts[1][1:3] != (5003, 0)
            or parts[0][3] != "___PPT10".encode("utf-16-le")
            or sha256(parts[1][3]).hexdigest() not in DEFAULT_TIMELINES):
        raise ActiveContentError("Unsupported presentation timeline")


def check_contents(data, depth=0):
    if depth >= 32:
        raise ValueError("Presentation record nesting exceeds budget")
    for _, kind, options, body in records(data):
        version = options & 15
        if kind == 5000 and version == 15:
            check_timeline(body)
        elif kind in CONTAINERS and version == 15:
            check_contents(body, depth + 1)
        elif kind not in ATOMS or version == 15:
            raise ActiveContentError("Unsupported binary presentation object")
        elif kind == 0xF00A:
            if len(body) != 8 or unpack_from("<I", body, 4)[0] & 0x10:
                raise ActiveContentError("Unsupported PowerPoint OLE shape")
        elif kind == 0xF00B:
            if len(body) != (options >> 4) * 6 or any(
                    property_id not in DRAW_PROPERTIES for property_id, _ in
                    (unpack_from("<HI", body, offset) for offset in range(0, len(body), 6))):
                raise ActiveContentError("Unsupported binary drawing property")


def check_directory(data, document_offsets):
    offsets, ids = set(), set()
    offset = 0
    while offset < len(data):
        if len(data) - offset < 4:
            raise ValueError("Incomplete presentation persist entry")
        header, = unpack_from("<I", data, offset)
        first, count = header & 0xFFFFF, header >> 20
        offset += 4
        if not first or not count or count * 4 > len(data) - offset:
            raise ValueError("Invalid presentation persist entry")
        for persist_id in range(first, first + count):
            position, = unpack_from("<I", data, offset)
            if persist_id in ids or position in offsets or position not in document_offsets:
                raise ValueError("Invalid presentation persist offset")
            if persist_id == 1 and position != 0:
                raise ValueError("Presentation document reference is invalid")
            ids.add(persist_id)
            offsets.add(position)
            offset += 4
    if 1 not in ids or offsets != document_offsets:
        raise ValueError("Presentation directory does not match its records")
    return max(ids)


def check_binary_presentation(data, current_user):
    if len(current_user) < 32 or len(current_user) > 2048:
        raise ValueError("Invalid PowerPoint current-user stream")
    _, kind, options, user = next(records(current_user))
    if kind != 4086 or options or len(user) != len(current_user) - 8 or len(user) < 24:
        raise ValueError("Invalid PowerPoint current-user record")
    header_size, token, edit_position, name_length = unpack_from("<IIIH", user)
    if header_size != 20 or token != 0xE391C05F:
        raise ActiveContentError("Unsupported or encrypted binary presentation")
    if len(user) not in (24 + name_length, 24 + 3 * name_length):
        raise ValueError("Invalid PowerPoint current-user name size")
    document_offsets = set()
    slide_found = False
    directory = None
    last_id = None
    for offset, kind, options, body in records(data):
        if kind in DOCUMENTS and options & 15 == 15 and directory is None:
            if (not offset) != (kind == 0x03E8):
                raise ValueError("Missing initial PowerPoint document")
            if kind == 0x03E8:
                _, first, _, atom = next(records(body), (0, None, 0, b""))
                if first != 0x03E9 or len(atom) != 40:
                    raise ValueError("Missing PowerPoint document atom")
            slide_found |= kind == 0x03EE
            if len(document_offsets) >= 2048:
                raise ValueError("Presentation persist count exceeds budget")
            document_offsets.add(offset)
            check_contents(body)
        elif kind == PERSIST_DIRECTORY and not options and directory is None:
            directory = offset
            last_id = check_directory(body, document_offsets)
        elif kind == USER_EDIT and not options and offset == edit_position and len(body) == 28 and offset + 36 == len(data):
            previous, persist, document, seed = unpack_from("<IIII", body, 8)
            if previous or not slide_found or directory is None or persist != directory or document != 1 or seed < last_id:
                raise ActiveContentError("Unsupported presentation revision history")
            return
        else:
            raise ActiveContentError("Unsupported top-level presentation record")
    raise ValueError("Missing final PowerPoint edit record")


def check_ppt(path):
    import olefile

    if path.stat().st_size > 32 * 1024**2:
        raise ValueError("Binary presentation exceeds size budget")
    required = {"powerpoint document", "current user"}
    allowed = required | {"pictures", "\x01compobj", "\x01ole",
                          "\x05summaryinformation", "\x05documentsummaryinformation"}
    with olefile.OleFileIO(str(path), raise_defects=olefile.DEFECT_INCORRECT) as package:
        entries = package.listdir(streams=True, storages=True)
        names = {entry[0].casefold() for entry in entries if len(entry) == 1}
        if len(entries) != len(names) or not required <= names <= allowed:
            raise ActiveContentError("Unexpected binary presentation storage")
        if "pictures" in names and package.get_size("Pictures"):
            raise ActiveContentError("Legacy embedded picture stream requires verification")
        if "\x01ole" in names:
            with package.openstream("\x01Ole") as stream:
                if stream.read(21) != b"\x01\0\0\x02" + bytes(16):
                    raise ExternalLinkError("Unsupported presentation OLE link")
        if package.get_size("Current User") > 2048 or package.get_size("PowerPoint Document") > 24 * 1024**2:
            raise ValueError("Binary presentation stream exceeds size budget")
        with package.openstream("PowerPoint Document") as document, package.openstream("Current User") as user:
            check_binary_presentation(memoryview(document.read()), user.read())
