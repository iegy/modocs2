"""Preflight Writer files before UNO opens or MoDocs publishes them."""
from mmap import ACCESS_READ, mmap
from pathlib import PurePosixPath
import re
from stat import S_ISLNK
from struct import unpack_from
from urllib.parse import unquote, urlsplit
from xml.etree.ElementTree import XMLParser
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile

from office_input import ActiveContentError, ExternalLinkError, package_entries, passive_web_url

ODT_MIME = "application/vnd.oasis.opendocument.text"
OTT_MIME = "application/vnd.oasis.opendocument.text-template"
OFFICE = "{urn:oasis:names:tc:opendocument:xmlns:office:1.0}"
MANIFEST = "{urn:oasis:names:tc:opendocument:xmlns:manifest:1.0}"
SCRIPT = "{urn:oasis:names:tc:opendocument:xmlns:script:1.0}"
DRAW = "{urn:oasis:names:tc:opendocument:xmlns:drawing:1.0}"
PRESENTATION = "{urn:oasis:names:tc:opendocument:xmlns:presentation:1.0}"
FORM = "{urn:oasis:names:tc:opendocument:xmlns:form:1.0}"
TEXT = "{urn:oasis:names:tc:opendocument:xmlns:text:1.0}"
HREF = "{http://www.w3.org/1999/xlink}href"
RTF_HEADER = re.compile(rb"\{\\rtf1(?![A-Za-z0-9])")
RTF_TOKEN = re.compile(
    rb"\\(?P<word>[A-Za-z]{1,32})(?![A-Za-z])(?:-?[0-9]{1,10})?(?!-?[0-9]) ?"
    rb"|\\(?:'[0-9A-Fa-f]{2}|[^A-Za-z0-9'])|[{}\\]"
)
RTF_TRAILING = re.compile(rb"[\r\n\t ]*")
RTF_ACTIVE = {
    b"bin", b"datastore", b"field", b"fldinst", b"filetbl", b"htmltag", b"nextfile",
    b"objattph", b"objautlink", b"objdata", b"object", b"objlink", b"template",
}


class UnsupportedWriterContentError(ActiveContentError):
    """The current Writer format cannot preserve the supplied content safely."""


TABLE = "{urn:oasis:names:tc:opendocument:xmlns:table:1.0}"
CHART = "{urn:oasis:names:tc:opendocument:xmlns:chart:1.0}"
ODF_TYPES = {".odt": (ODT_MIME, "text"), ".ott": (OTT_MIME, "text"),
             ".ods": ("application/vnd.oasis.opendocument.spreadsheet", "spreadsheet"),
             ".ots": ("application/vnd.oasis.opendocument.spreadsheet-template", "spreadsheet"),
             ".odp": ("application/vnd.oasis.opendocument.presentation", "presentation"),
             ".otp": ("application/vnd.oasis.opendocument.presentation-template", "presentation")}


class OdfXml:
    """Validate in parser callbacks to avoid holding a second document model."""

    def __init__(self, members, body, charts, writer_links=False):
        self.writer_links = writer_links
        self.members = members
        self.root = None
        self.stack = []
        self.body = body
        self.body_found = False
        self.charts = charts
        self.manifest_type = None

    def start(self, tag, attributes):
        if len(self.stack) >= 256:
            raise ValueError("ODF XML nesting exceeds budget")
        if self.root is None:
            self.root = tag
        if (tag.startswith((SCRIPT, FORM)) or tag in {
                OFFICE + "script", OFFICE + "event-listeners", MANIFEST + "encryption-data",
                DRAW + "object-ole", DRAW + "plugin", DRAW + "applet", DRAW + "floating-frame",
                PRESENTATION + "event-listener",
                TEXT + "dde-connection", TEXT + "dde-connection-decl", TEXT + "execute-macro"}):
            raise ActiveContentError("Unsupported ODF active or encrypted content")
        if tag == DRAW + "object":
            object_path = attributes.get(HREF, "").removeprefix("./")
            if self.body != "spreadsheet" or object_path not in self.charts:
                raise ActiveContentError("Unsupported embedded ODF object")
        if tag in {OFFICE + "dde-source", TABLE + "cell-range-source", TABLE + "source-service",
                   TABLE + "database-source-sql", TABLE + "database-source-query", TABLE + "database-source-table"}:
            raise ExternalLinkError("Unsupported spreadsheet data source")
        formula = attributes.get(TABLE + "formula")
        if formula:
            # OpenFormula external references use a document IRI before '#'.
            expression = re.sub(r'"(?:[^"]|"")*"', '""', formula)
            if re.search(r"\[[^\]]*#", expression) or re.search(
                    r"(?i)(?:^|[^a-z0-9_])(?:DDE|WEBSERVICE|HYPERLINK)\s*\(", expression):
                raise ExternalLinkError("Unsupported external spreadsheet formula")
        if self.stack == [OFFICE + "document-content", OFFICE + "body"]:
            if tag != OFFICE + self.body or self.body_found:
                raise ValueError("Unexpected ODF document body")
            self.body_found = True
        self.stack.append(tag)
        if tag == MANIFEST + "file-entry":
            if self.stack != [MANIFEST + "manifest", MANIFEST + "file-entry"]:
                raise ValueError("Misplaced ODF manifest entry")
            path = attributes.get(MANIFEST + "full-path", "")
            if path == "/":
                media_type = attributes.get(MANIFEST + "media-type")
                if not media_type or self.manifest_type:
                    raise ValueError("Ambiguous ODF root media type")
                self.manifest_type = media_type
            elif path not in self.members:
                raise ValueError("ODF manifest refers to an absent package member")
            media_type = attributes.get(MANIFEST + "media-type", "")
            if media_type == "application/vnd.oasis.opendocument.chart" and self.body == "spreadsheet":
                if path == "/" or not path.endswith("/") or path + "content.xml" not in self.members:
                    raise ValueError("Missing ODF chart document")
                self.charts.add(path[:-1])
            if "oleobject" in media_type.casefold():
                raise ActiveContentError("ODF embedded object")
        href = attributes.get(HREF)
        if tag == DRAW + "object" and href and href.removeprefix("./") in self.charts:
            return
        if tag == CHART + "chart" and self.body == "chart" and href == "..":
            return  # The embedded chart reads its containing spreadsheet.
        xlink = "{http://www.w3.org/1999/xlink}"
        if (self.writer_links and tag == TEXT + "a" and self.stack[:3] ==
                [OFFICE + "document-content", OFFICE + "body", OFFICE + "text"]
                and attributes.get(xlink + "type", "simple") == "simple"
                and attributes.get(xlink + "actuate", "onRequest") == "onRequest"
                and attributes.get(xlink + "show", "replace") in {"replace", "new"}
                and passive_web_url(href)):
            return
        if href:
            uri = urlsplit(href)
            member = unquote(uri.path).removeprefix("./")
            if (uri.scheme or uri.netloc or uri.query or member and member not in self.members
                    or not member and not uri.fragment):
                raise ExternalLinkError("External or unresolved ODF link")

    def end(self, tag):
        self.stack.pop()

    def doctype(self, name, public_id, system_id):
        raise ActiveContentError("ODF document type declaration")


def check_odf(path):
    mime, body = ODF_TYPES[path.suffix.lower()]
    writer_links = path.suffix.lower() == ".odt"
    with ZipFile(path) as package:
        entries = package_entries(package)
        if (not entries or entries[0].filename != "mimetype" or entries[0].header_offset != 0
                or entries[0].compress_type != ZIP_STORED):
            raise ValueError("ODF package is missing its leading media type")
        if entries[0].file_size != len(mime) or package.read(entries[0]) != mime.encode("ascii"):
            raise ValueError("Unexpected ODF document or template media type")
        members = {entry.filename for entry in entries}
        for name in tuple(members):
            # ODF manifests can declare a directory implied by its descendants.
            path = PurePosixPath(name)
            if len(name) > 1024 or len(path.parts) > 32 or path.as_posix() != name.rstrip("/"):
                raise ValueError("Unsupported ODF package path")
            members.update(parent.as_posix() + "/" for parent in path.parents if parent.name)
        roots = {"content.xml": OFFICE + "document-content", "META-INF/manifest.xml": MANIFEST + "manifest"}
        if not roots.keys() <= members:
            raise ValueError("Missing ODF document or manifest")
        charts = set()
        # Resolve declared chart documents before validating their references.
        for entry in sorted(entries, key=lambda part: part.filename != "META-INF/manifest.xml"):
            name = entry.filename.casefold()
            if (entry.compress_type not in (ZIP_DEFLATED, ZIP_STORED) or S_ISLNK(entry.external_attr >> 16)
                    or any(ord(character) < 32 for character in entry.orig_filename)):
                raise ValueError("Unsupported ODF archive member")
            if name.split("/", 1)[0] in {"basic", "scripts"}:
                raise ActiveContentError("ODF script cannot safely round-trip")
            if name.startswith("meta-inf/") and "signatures" in name:
                raise UnsupportedWriterContentError("ODF signature cannot survive editing")
            if name.endswith((".svg", ".svgz")):
                raise UnsupportedWriterContentError("ODF vector image requires dedicated validation")
            if not name.endswith((".xml", ".rdf")):
                continue
            # LibreOffice uses an empty file here for default accelerator settings.
            if name == "configurations2/accelerator/current.xml" and not entry.file_size:
                continue
            if entry.file_size > 32 * 1024**2:
                raise ValueError("ODF XML exceeds size budget")
            chart_content = (entry.filename.endswith("/content.xml") and
                             entry.filename.removesuffix("/content.xml") in charts)
            target = OdfXml(members, "chart" if chart_content else body,
                            charts if entry.filename in roots or chart_content else set(),
                            writer_links=writer_links and entry.filename == "content.xml")
            parser = XMLParser(target=target)
            with package.open(entry) as stream:
                while chunk := stream.read(65536):
                    parser.feed(chunk)
            parser.close()
            if entry.filename in roots and target.root != roots[entry.filename]:
                raise ValueError("Unexpected ODF XML root")
            if (entry.filename == "content.xml" or chart_content) and (
                    target.root != OFFICE + "document-content" or not target.body_found):
                raise ValueError("Missing expected ODF document body")
            if entry.filename == "META-INF/manifest.xml" and target.manifest_type != mime:
                raise ValueError("ODF manifest media type mismatch")


def check_rtf(path):
    # A mapped file avoids allocating a second copy of large hex-encoded images.
    # Rich Text control symbols consume escaped braces and quoted bytes first.
    with path.open("rb") as stream, mmap(stream.fileno(), 0, access=ACCESS_READ) as document:
        if not RTF_HEADER.match(document):
            raise ValueError("Expected an RTF 1 document")
        depth = 0
        for match in RTF_TOKEN.finditer(document):
            word = match["word"]
            if word:
                if word.lower() in RTF_ACTIVE:
                    raise ActiveContentError("RTF fields, embedded objects or binary controls")
                continue
            token = match.group()
            if token == b"{":
                depth += 1
                if depth > 256:
                    raise ValueError("RTF group nesting exceeds budget")
            elif token == b"}":
                depth -= 1
                if depth == 0:
                    if not RTF_TRAILING.fullmatch(document, match.end()):
                        raise ValueError("Unexpected trailing RTF data")
                    return
            elif token == b"\\":
                raise ValueError("Malformed RTF control")
        raise ValueError("Unclosed RTF document")


def doc_table_descriptor(fib):
    # MS-DOC FibBase, Fib and FibRgFcLcb97. Read only the fixed header and
    # offsets of the fields that can introduce external or active content.
    if len(fib) < 154:
        raise ValueError("Expected a Word binary document")
    magic, version = unpack_from("<HH", fib)
    if magic != 0xA5EC or version not in {0x00C1, 0x00D9, 0x0101, 0x010C, 0x0112}:
        raise ValueError("Expected Word 97–2003 binary format")
    flags, = unpack_from("<H", fib, 10)
    if flags & (0x0003 | 0x0100 | 0x0800 | 0x8000):
        raise ActiveContentError("Word document template, encryption or write reservation")
    if flags & 0x0008:
        raise UnsupportedWriterContentError("Binary Word pictures require dedicated validation")
    words, = unpack_from("<H", fib, 32)
    long_words, = unpack_from("<H", fib, 62)
    pairs, = unpack_from("<H", fib, 152)
    if words != 14 or long_words != 22 or pairs not in {93, 108, 136, 164, 183} or len(fib) < 154 + pairs * 8:
        raise ValueError("Unsupported Word binary header")
    # The 97-format field entries are the prefix of all supported versions.
    field_and_shape_indices = (16, 17, 18, 19, 20, 40, 41, 45, 48, 54, 57, 59)
    if any(unpack_from("<I", fib, 154 + index * 8 + 4)[0] for index in field_and_shape_indices):
        raise UnsupportedWriterContentError("Word fields or linked objects require dedicated validation")
    offset, length = unpack_from("<II", fib, 154 + 32 * 8)
    return "1Table" if flags & 0x0200 else "0Table", offset, length


def check_doc_associations(data):
    # MS-DOC SttbfAssoc is a bounded UTF-16 string table. Inspect the attached
    # template, mail merge paths and write-reservation entries by index.
    if len(data) < 6 or unpack_from("<HHH", data) != (0xFFFF, 18, 0):
        raise ValueError("Malformed Word associations")
    cursor = 6
    for index in range(18):
        if len(data) - cursor < 2:
            raise ValueError("Truncated Word associations")
        count, = unpack_from("<H", data, cursor)
        cursor += 2
        if count in (0, 0xFFFF):
            continue
        if count > 255 or cursor + count * 2 > len(data):
            raise ValueError("Malformed Word association entry")
        if index in (1, 8, 9):
            raise ExternalLinkError("Associated Word template or mail merge source")
        if index == 17:
            raise ActiveContentError("Word document write reservation")
        cursor += count * 2
    if cursor != len(data):
        raise ValueError("Trailing Word association data")


def check_doc(path):
    import olefile

    # The compound-file reader loads selected streams into memory. Keep the
    # legacy subset bounded before parsing its sector or directory tables.
    if path.stat().st_size > 32 * 1024**2:
        raise ValueError("Binary Writer document exceeds its size budget")
    allowed_streams = {"worddocument", "0table", "1table", "\x01compobj", "\x01ole",
                       "\x05summaryinformation", "\x05documentsummaryinformation", "data"}
    with olefile.OleFileIO(str(path), raise_defects=olefile.DEFECT_INCORRECT) as package:
        entries = package.listdir(streams=True, storages=True)
        names = {entry[0].casefold() for entry in entries if len(entry) == 1}
        if len(entries) != len(names) or not names <= allowed_streams:
            raise ActiveContentError("Unexpected Word storage or active streams")
        if "worddocument" not in names:
            raise ValueError("Missing binary Word document stream")
        if "data" in names and package.get_size("Data"):
            raise UnsupportedWriterContentError("Unverified binary Word data")
        if "\x01ole" in names:
            if package.get_size("\x01Ole") != 20:
                raise ActiveContentError("Unsupported Word OLE link metadata")
            with package.openstream("\x01Ole") as stream:
                if stream.read() != b"\x01\x00\x00\x02" + bytes(16):
                    raise ActiveContentError("Unsupported Word OLE link metadata")
        with package.openstream("WordDocument") as stream:
            table, offset, length = doc_table_descriptor(stream.read(1620))
        if table.casefold() not in names or length > 9216 or length and offset + length > package.get_size(table):
            raise ValueError("Invalid Word table stream")
        if length:
            with package.openstream(table) as stream:
                stream.seek(offset)
                check_doc_associations(stream.read(length))
