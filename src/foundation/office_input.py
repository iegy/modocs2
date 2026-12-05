"""Preflight the read-only OOXML snapshot used by the v1 PDF exporter."""
from pathlib import PurePosixPath
from urllib.parse import urlsplit
from xml.etree import ElementTree
from zipfile import ZipFile


class ActiveContentError(ValueError):
    """The package contains content the offline editor cannot safely round-trip."""


class ExternalLinkError(ValueError):
    """An external relationship requires explicit product support."""


SLIDE_NAVIGATION = {"ppaction://hlinksldjump"} | {
    "ppaction://hlinkshowjump?jump=" + action for action in
    ("firstslide", "lastslide", "nextslide", "previousslide", "lastslideviewed", "endshow")
}


OFFICE_REL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
PACKAGE_REL = "{http://schemas.openxmlformats.org/package/2006/relationships}"
WORD = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"


def passive_web_url(value):
    if not value or "\\" in value or any(c.isspace() or ord(c) < 32 or ord(c) == 127 for c in value):
        return False
    try:
        uri = urlsplit(value)
        return (uri.scheme in {"http", "https"} and bool(uri.hostname)
                and uri.username is None and uri.password is None and uri.port != 0)
    except ValueError:
        return False


def writer_web_links(package, relationships):
    """Allow a URL only when its sole reference type is a Word text hyperlink."""
    links = set()
    seen = set()
    for rel in relationships:
        ident = rel.get("Id")
        if not ident or ident in seen:
            raise ValueError("Ambiguous Word relationship")
        seen.add(ident)
        if rel.get("TargetMode", "").lower() == "external":
            if (relationships.tag != PACKAGE_REL + "Relationships" or rel.tag != PACKAGE_REL + "Relationship"
                    or rel.get("Type") != OFFICE_REL + "/hyperlink" or not passive_web_url(rel.get("Target"))):
                raise ExternalLinkError("External relationship")
            links.add(ident)
    if not links:
        return
    if package.getinfo("word/document.xml").file_size > 32 * 1024**2:
        raise ValueError("Word XML part exceeds budget")
    used = set()
    with package.open("word/document.xml") as stream:
        for _, node in ElementTree.iterparse(stream):
            for name, ident in node.attrib.items():
                if ident in links and name.startswith("{" + OFFICE_REL + "}"):
                    if node.tag != WORD + "hyperlink" or name != "{" + OFFICE_REL + "}id":
                        raise ExternalLinkError("External Word resource")
                    used.add(ident)
            node.clear()
    if used != links:
        raise ExternalLinkError("Unreferenced external relationship")


class PresentationXml:
    """Screen native presentation controls without building a second document model."""

    def __init__(self):
        self.depth = 0

    def start(self, tag, attributes):
        self.depth += 1
        if self.depth > 256:
            raise ValueError("Presentation XML nesting exceeds budget")
        if tag.rsplit("}", 1)[-1] in {"oleObj", "control", "contentPart"}:
            raise ActiveContentError("Unsupported embedded presentation object")
        action = attributes.get("action", "")
        if action and action.casefold() not in SLIDE_NAVIGATION:
            raise ActiveContentError("Unsupported presentation action")

    def end(self, tag):
        self.depth -= 1

    def close(self):
        return None

    def doctype(self, name, public_id, system_id):
        raise ActiveContentError("Presentation document type declaration")


def check_presentation_xml(package, entry):
    if entry.file_size > 32 * 1024**2:
        raise ValueError("Presentation XML part exceeds budget")
    parser = ElementTree.XMLParser(target=PresentationXml())
    with package.open(entry) as stream:
        while chunk := stream.read(65536):
            parser.feed(chunk)
    parser.close()


def package_entries(package):
    entries = package.infolist()
    if len(entries) > 4096 or sum(entry.file_size for entry in entries) > 256 * 1024**2:
        raise ValueError("Package exceeds decompression budget")
    seen = set()
    for entry in entries:
        name = entry.filename
        parts = PurePosixPath(name)
        key = name.casefold()
        if parts.is_absolute() or ".." in parts.parts or "\\" in name or ":" in name or key in seen:
            raise ValueError("Ambiguous package member")
        if entry.flag_bits & 1:
            raise ActiveContentError("Encrypted package member")
        seen.add(key)
    return entries


def check_package(path):
    extension = path.suffix.lower()
    presentation = extension in (".pptx", ".potx")
    main = {".docx": "word/document.xml", ".dotx": "word/document.xml", ".xlsx": "xl/workbook.xml",
            ".xltx": "xl/workbook.xml",
            ".pptx": "ppt/presentation.xml", ".potx": "ppt/presentation.xml"}[extension]
    with ZipFile(path) as package:
        main_types = {".dotx": "wordprocessingml.template", ".xltx": "spreadsheetml.template",
                      ".xlsx": "spreadsheetml.sheet", ".pptx": "presentationml.presentation",
                      ".potx": "presentationml.template"}
        expected_type = main_types.get(extension)
        declared_main = []
        for entry in package_entries(package):
            key = entry.filename.casefold()
            if key.endswith("/vbaproject.bin") or "/activex/" in key or "/embeddings/" in key:
                raise ActiveContentError("Encrypted or active package content")
            if presentation and key.startswith("_xmlsignatures/"):
                raise ActiveContentError("Presentation signature cannot survive editing")
            if presentation and key.startswith("ppt/") and key.endswith(".xml"):
                check_presentation_xml(package, entry)
            if key == "[content_types].xml":
                if entry.file_size > 1024**2:
                    raise ValueError("Content type manifest exceeds budget")
                for declaration in ElementTree.fromstring(package.read(entry)):
                    content_type = declaration.get("ContentType", "").casefold()
                    if any(kind in content_type for kind in ("macroenabled", "vbaproject", "activex", "oleobject")):
                        raise ActiveContentError("Unsupported active content type")
                    if extension in (".xlsx", ".xltx"):
                        if content_type.endswith(("connections+xml", "externallink+xml", "querytable+xml")):
                            raise ExternalLinkError("Unsupported workbook data connection")
                        if content_type.endswith("pivotcachedefinition+xml"):
                            part = declaration.get("PartName", "").removeprefix("/")
                            with package.open(part) as stream:
                                elements = ElementTree.iterparse(stream, events=("start",))
                                root = next(elements)[1]
                                source = next(elements, (None, None))[1]
                                ns = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"
                                if (root.tag != ns + "pivotCacheDefinition" or source is None
                                        or source.tag != ns + "cacheSource"):
                                    raise ValueError("Missing pivot cache source")
                                if source.get("type") not in {"worksheet", "consolidation"} or source.get("connectionId"):
                                    raise ExternalLinkError("Unsupported pivot data source")
                    if expected_type and declaration.get("PartName") == "/" + main:
                        if declaration.tag != "{http://schemas.openxmlformats.org/package/2006/content-types}Override":
                            raise ValueError("Invalid Office main part declaration")
                        declared_main.append(content_type)
            if key.endswith(".rels"):
                if entry.file_size > 1024**2:
                    raise ValueError("Relationship part exceeds budget")
                root = ElementTree.fromstring(package.read(entry))
                writer_links = extension == ".docx" and entry.filename == "word/_rels/document.xml.rels"
                if writer_links:
                    writer_web_links(package, root)
                for rel in root:
                    if not writer_links and rel.get("TargetMode", "").lower() == "external":
                        raise ExternalLinkError("External relationship")
                    relation = rel.get("Type", "").rsplit("/", 1)[-1].casefold()
                    if relation in {"vbaproject", "activexcontrol", "oleobject"}:
                        raise ActiveContentError("Unsupported active relationship")
        if main not in package.namelist() or "[Content_Types].xml" not in package.namelist():
            raise ValueError("Missing Office package part")
        if expected_type and declared_main != [
                "application/vnd.openxmlformats-officedocument." + expected_type + ".main+xml"]:
            raise ValueError("Expected one matching Office main part media type")
