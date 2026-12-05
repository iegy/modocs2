"""PDF protection, cleaning, compression and signature preparation (qpdf via pikepdf).

Everything works on in-memory bytes; publication stays in session_files.
"""
import hashlib
import io
import logging
import re
import secrets

import pikepdf

MAX_PASSWORD = 127
SIGNATURE_BYTES = 16384  # DER CMS capacity; hex doubles it in the file.


class PasswordRequired(ValueError):
    pass


class EditingRestricted(ValueError):
    pass


def _check_password(value):
    if value is None:
        return ""
    if not isinstance(value, str) or len(value) > MAX_PASSWORD or "\0" in value:
        raise ValueError("Invalid password")
    return value


def unlock(data, password=None):
    """Return (plain bytes, state) for PDFium. Encrypted input is decrypted in
    memory only when the password grants modification; otherwise the caller
    keeps the document view-only."""
    password = _check_password(password)
    try:
        pdf = pikepdf.open(io.BytesIO(data), password=password)
    except pikepdf.PasswordError:
        raise PasswordRequired("Wrong password" if password else "Password required") from None
    with pdf:
        if not pdf.is_encrypted:
            return data, dict(encrypted=False, editable=True)
        allow = pdf.allow
        owner = pdf.owner_password_matched
        editable = owner or (allow.modify_other and allow.modify_annotation and allow.modify_assembly)
        state = dict(encrypted=True, editable=bool(editable), owner=bool(owner),
                     printable=bool(owner or allow.print_highres or allow.print_lowres),
                     extractable=bool(owner or allow.extract))
        if not editable:
            return data, state
        buffer = io.BytesIO()
        pdf.save(buffer)
        return buffer.getvalue(), state


def scan(data):
    """Hidden content a person may not see on the page."""
    with pikepdf.open(io.BytesIO(data)) as pdf:
        info = {str(k)[1:]: str(v)[:200] for k, v in pdf.docinfo.items()}
        names = pdf.Root.get("/Names", {})
        attachments = len(pdf.attachments)
        javascript = "/JavaScript" in names or _has_javascript(pdf)
        layers = "/OCProperties" in pdf.Root
        return dict(info=info, xmp="/Metadata" in pdf.Root, attachments=attachments,
                    javascript=bool(javascript), layers=layers,
                    forms="/AcroForm" in pdf.Root and len(pdf.Root.AcroForm.get("/Fields", [])) > 0)


def _has_javascript(pdf):
    action = pdf.Root.get("/OpenAction")
    if isinstance(action, pikepdf.Dictionary) and action.get("/S") == "/JavaScript":
        return True
    if "/AA" in pdf.Root:
        return True
    for page in pdf.pages:
        if "/AA" in page.obj:
            return True
        for annot in page.obj.get("/Annots", []):
            if "/AA" in annot or (isinstance(annot.get("/A"), pikepdf.Dictionary) and annot.A.get("/S") == "/JavaScript"):
                return True
    return False


def _strip(pdf, metadata, attachments, javascript):
    if metadata:
        for key in list(pdf.docinfo.keys()):
            del pdf.docinfo[key]
        if "/Info" in pdf.trailer:
            del pdf.trailer["/Info"]
        if "/Metadata" in pdf.Root:
            del pdf.Root["/Metadata"]
        if "/PieceInfo" in pdf.Root:
            del pdf.Root["/PieceInfo"]
        for page in pdf.pages:
            for key in ("/Metadata", "/PieceInfo"):
                if key in page.obj:
                    del page.obj[key]
    names = pdf.Root.get("/Names")
    if attachments:
        if names is not None and "/EmbeddedFiles" in names:
            del names["/EmbeddedFiles"]
        if "/AF" in pdf.Root:
            del pdf.Root["/AF"]
        for page in pdf.pages:
            if "/AF" in page.obj:
                del page.obj["/AF"]
        for page in pdf.pages:
            annots = page.obj.get("/Annots")
            if annots is not None:
                kept = [a for a in annots if a.get("/Subtype") != "/FileAttachment"]
                if len(kept) != len(annots):
                    page.obj.Annots = pikepdf.Array(kept)
    if javascript:
        if names is not None and "/JavaScript" in names:
            del names["/JavaScript"]
        action = pdf.Root.get("/OpenAction")
        if isinstance(action, pikepdf.Dictionary) and action.get("/S") == "/JavaScript":
            del pdf.Root["/OpenAction"]
        if "/AA" in pdf.Root:
            del pdf.Root["/AA"]
        for page in pdf.pages:
            if "/AA" in page.obj:
                del page.obj["/AA"]
            for annot in page.obj.get("/Annots", []):
                if "/AA" in annot:
                    del annot["/AA"]
                if isinstance(annot.get("/A"), pikepdf.Dictionary) and annot.A.get("/S") == "/JavaScript":
                    del annot["/A"]
        form = pdf.Root.get("/AcroForm")
        if form is not None:
            for field in form.get("/Fields", []):
                if "/AA" in field:
                    del field["/AA"]


# Fonts MoDocs embeds for watermarks, page numbers and searchable redaction
# text (PDFium embeds the whole file). Only these are compacted; fonts that
# came with the document are never altered.
OWN_FONTS = {"Tahoma", "Arial", "ArialMT", "SegoeUI", "DejaVuSans"}


def _own_fonts(pdf):
    reserved = set()
    try:
        reserved = {f.objgen for f in pdf.Root.AcroForm.DR.Font.values()}
    except (AttributeError, KeyError, TypeError):
        pass
    found = {}
    for obj in pdf.objects:
        if not isinstance(obj, pikepdf.Dictionary) or obj.get("/Type") != "/Font" or obj.get("/Subtype") != "/Type0":
            continue
        base = str(obj.get("/BaseFont", "/"))[1:]
        if obj.objgen in reserved or base not in OWN_FONTS or "/DescendantFonts" not in obj:
            continue
        cid = obj.DescendantFonts[0]
        descriptor = cid.get("/FontDescriptor")
        if (cid.get("/Subtype") != "/CIDFontType2" or descriptor is None or "/FontFile2" not in descriptor
                or cid.get("/CIDToGIDMap", pikepdf.Name.Identity) != pikepdf.Name.Identity):
            continue
        found[obj.objgen] = obj
    return found


def _strings(operands):
    for item in operands:
        if isinstance(item, pikepdf.String):
            yield bytes(item)
        elif isinstance(item, pikepdf.Array):
            yield from _strings(item)


def _glyphs_used(pdf, fonts):
    """Identity-H glyph ids shown with each of our fonts, across page content,
    form XObjects and annotation appearances."""
    used = {key: {0} for key in fonts}
    seen = set()

    def walk(owner, resources):
        names = {}
        try:
            for name, font in resources.get("/Font", {}).items():
                if font.objgen in fonts:
                    names[name] = font.objgen
        except AttributeError:
            pass
        current = None
        for operands, operator in pikepdf.parse_content_stream(owner):
            op = str(operator)
            if op == "Tf" and operands:
                current = names.get(str(operands[0]))
            elif current is not None and op in ("Tj", "TJ", "'", '"'):
                for text in _strings(operands):
                    used[current].update(int.from_bytes(text[i:i + 2], "big") for i in range(0, len(text) - 1, 2))
            elif op == "Do" and operands and resources is not None:
                xobj = resources.get("/XObject", {}).get(str(operands[0]))
                if isinstance(xobj, pikepdf.Stream) and xobj.get("/Subtype") == "/Form" and xobj.objgen not in seen:
                    seen.add(xobj.objgen)
                    walk(xobj, xobj.get("/Resources", resources))

    for page in pdf.pages:
        walk(page, page.obj.get("/Resources", pikepdf.Dictionary()))
        for annot in page.obj.get("/Annots", []):
            normal = annot.get("/AP", {}).get("/N") if isinstance(annot, pikepdf.Dictionary) else None
            streams = [normal] if isinstance(normal, pikepdf.Stream) else \
                list(normal.values()) if isinstance(normal, pikepdf.Dictionary) else []
            for stream in streams:
                if isinstance(stream, pikepdf.Stream) and stream.objgen not in seen:
                    seen.add(stream.objgen)
                    walk(stream, stream.get("/Resources", pikepdf.Dictionary()))
    return used


def _to_unicode(cmap, gids):
    """ToUnicode CMap for the glyphs shown. When several characters share a
    glyph (Arabic-Indic and Persian digits in Tahoma, space and no-break
    space) the lowest code point is used, so copying returns ٨ rather than ۸."""
    best = {}
    for code, gid in cmap.items():
        if gid in gids and (gid not in best or code < best[gid]):
            best[gid] = code
    lines = ["/CIDInit /ProcSet findresource begin", "12 dict begin", "begincmap",
             "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def",
             "/CMapName /Adobe-Identity-UCS def", "/CMapType 2 def",
             "1 begincodespacerange", "<0000> <FFFF>", "endcodespacerange"]
    pairs = sorted(best.items())
    for start in range(0, len(pairs), 100):
        chunk = pairs[start:start + 100]
        lines.append(f"{len(chunk)} beginbfchar")
        lines += [f"<{gid:04X}> <{chr(code).encode('utf-16-be').hex().upper()}>" for gid, code in chunk]
        lines.append("endbfchar")
    lines += ["endcmap", "CMapName currentdict /CMap defineresource pop", "end", "end"]
    return "\n".join(lines).encode("ascii")


def _compact_fonts(pdf):
    """Share identical copies of our fonts and keep only the glyphs shown.
    Glyph ids are retained, so existing content needs no rewriting. Any
    failure leaves the fonts as they are."""
    try:
        fonts = _own_fonts(pdf)
        if not fonts:
            return
        used = _glyphs_used(pdf, fonts)
        shared = {}
        owners = {}
        for key, font in fonts.items():
            descriptor = font.DescendantFonts[0].FontDescriptor
            digest = hashlib.sha256(descriptor.FontFile2.read_raw_bytes()).hexdigest()
            if digest in shared:
                descriptor.FontFile2 = shared[digest][0]
            else:
                shared[digest] = (descriptor.FontFile2, set())
            shared[digest][1].update(used[key])
            owners.setdefault(digest, []).append(font)
        from fontTools import subset, ttLib
        logging.getLogger("fontTools").setLevel(logging.ERROR)
        for digest, (stream, glyphs) in shared.items():
            font = ttLib.TTFont(io.BytesIO(stream.read_bytes()))
            cmap = {code: font.getGlyphID(name) for code, name in (font.getBestCmap() or {}).items()}
            mapping = _to_unicode(cmap, glyphs)
            for owner in owners[digest]:
                owner.ToUnicode = pdf.make_stream(mapping)
            options = subset.Options()
            options.retain_gids = True
            options.notdef_outline = True
            options.hinting = False
            options.layout_features = []
            options.name_IDs = ["*"]
            options.drop_tables += ["DSIG", "GSUB", "GPOS", "GDEF", "kern"]
            subsetter = subset.Subsetter(options)
            subsetter.populate(gids=sorted(g for g in glyphs if g < font["maxp"].numGlyphs))
            subsetter.subset(font)
            output = io.BytesIO()
            font.save(output)
            stream.write(output.getvalue())
            stream.Length1 = len(output.getvalue())
    except Exception:  # noqa: BLE001 - compaction is an optimisation only
        return


def finalize(data, password=None, owner=None, compress=False, metadata=False, attachments=False, javascript=False):
    """Apply the chosen output options. Without a password the output is
    unencrypted. AES-256 (R6) is used for protection."""
    password = _check_password(password)
    owner = _check_password(owner)
    with pikepdf.open(io.BytesIO(data)) as pdf:
        _strip(pdf, metadata, attachments, javascript)
        _compact_fonts(pdf)
        options = {}
        if compress:
            options.update(object_stream_mode=pikepdf.ObjectStreamMode.generate, compress_streams=True,
                           recompress_flate=True)
        if password:
            options["encryption"] = pikepdf.Encryption(user=password, owner=owner or secrets.token_urlsafe(24), R=6,
                                                       allow=pikepdf.Permissions(modify_assembly=True))
        buffer = io.BytesIO()
        pdf.save(buffer, **options)
        return buffer.getvalue()


class CopyRefused(ValueError):
    """A PDF Mo Batch leaves alone rather than weaken: encrypted, signed or unreadable."""


def _signed(pdf):
    form = pdf.Root.get("/AcroForm")
    if form is None:
        return False
    pending = list(form.get("/Fields", []))
    while pending:
        field = pending.pop()
        if field.get("/FT") == "/Sig" and "/V" in field:
            return True
        pending.extend(field.get("/Kids", []))
    return False


def clean_copy(data, compress=False, metadata=False, attachments=False, javascript=False):
    """Bytes for a cleaned or compressed copy, for Mo Batch. Encrypted PDFs are
    refused (re-saving would drop their protection or restrictions) and so are
    signed ones (re-saving would invalidate the signature). A compress-only copy
    that would not be smaller keeps the original bytes."""
    try:
        pdf = pikepdf.open(io.BytesIO(data))
    except pikepdf.PasswordError:
        raise CopyRefused("PasswordProtected") from None
    except pikepdf.PdfError:
        raise CopyRefused("UnreadablePdf") from None
    with pdf:
        if pdf.is_encrypted:
            raise CopyRefused("PasswordProtected")
        if _signed(pdf):
            raise CopyRefused("SignedPdf")
        _strip(pdf, metadata, attachments, javascript)
        options = {}
        if compress:
            options.update(object_stream_mode=pikepdf.ObjectStreamMode.generate, compress_streams=True,
                           recompress_flate=True)
        buffer = io.BytesIO()
        pdf.save(buffer, **options)
        result = buffer.getvalue()
    if compress and not (metadata or attachments or javascript) and len(result) >= len(data):
        return data
    return result


def _literal_offsets(data, marker):
    at = data.find(marker)
    if at < 0 or data.find(marker, at + 1) >= 0:
        raise ValueError("Signature placeholder not unique")
    return at


def prepare_signature(data, page, rect, name="Signature1", reason="", location=""):
    """Add a visible-rect signature field with placeholder /Contents and
    /ByteRange. Returns (bytes, byte_range, contents_start, contents_end)
    where contents_* delimit the hex digits inside <...>."""
    if not reason or len(reason) > 200:
        reason = reason[:200]
    with pikepdf.open(io.BytesIO(data)) as pdf:
        if not 0 <= page < len(pdf.pages):
            raise ValueError("Invalid page")
        if "/Encrypt" in pdf.trailer:
            raise ValueError("Signing requires an unencrypted document")
        target = pdf.pages[page]
        placeholder_range = pikepdf.Array([0, 9999999999, 9999999999, 9999999999])
        value = pdf.make_indirect(pikepdf.Dictionary(
            Type=pikepdf.Name.Sig, Filter=pikepdf.Name("/Adobe.PPKLite"), SubFilter=pikepdf.Name("/adbe.pkcs7.detached"),
            ByteRange=placeholder_range, Contents=pikepdf.String(b"\0" * SIGNATURE_BYTES),
            M=pikepdf.String(_pdf_date()), Reason=pikepdf.String(reason), Location=pikepdf.String(location)))
        existing = {str(f.get("/T")) for f in pdf.Root.get("/AcroForm", {}).get("/Fields", [])}
        while name in existing:
            name += "_"
        widget = pdf.make_indirect(pikepdf.Dictionary(
            Type=pikepdf.Name.Annot, Subtype=pikepdf.Name.Widget, FT=pikepdf.Name.Sig, T=pikepdf.String(name),
            V=value, F=4 if rect[2] > rect[0] else 132, P=target.obj, Rect=pikepdf.Array([float(v) for v in rect])))
        if "/Annots" not in target.obj:
            target.obj.Annots = pikepdf.Array()
        target.obj.Annots.append(widget)
        if "/AcroForm" not in pdf.Root:
            pdf.Root.AcroForm = pdf.make_indirect(pikepdf.Dictionary(Fields=pikepdf.Array()))
        pdf.Root.AcroForm.Fields.append(widget)
        pdf.Root.AcroForm.SigFlags = 3
        buffer = io.BytesIO()
        pdf.save(buffer, object_stream_mode=pikepdf.ObjectStreamMode.disable, compress_streams=True,
                 deterministic_id=False)
        out = bytearray(buffer.getvalue())
    # Locate the hex placeholder for /Contents and the /ByteRange array text.
    zeros = b"<" + b"00" * SIGNATURE_BYTES + b">"
    start = _literal_offsets(out, zeros)
    contents_start, contents_end = start + 1, start + 1 + 2 * SIGNATURE_BYTES
    match = re.search(rb"/ByteRange\s*\[\s*0\s+9999999999\s+9999999999\s+9999999999\s*\]", out)
    if not match or re.search(rb"/ByteRange\s*\[\s*0\s+9999999999", out[match.end():]):
        raise ValueError("Signature byte range not unique")
    byte_range = [0, start, start + len(zeros), len(out) - (start + len(zeros))]
    text = ("/ByteRange [%d %d %d %d]" % tuple(byte_range)).encode()
    width = match.end() - match.start()
    if len(text) > width:
        raise ValueError("Byte range does not fit")
    out[match.start():match.end()] = text + b" " * (width - len(text))
    return bytes(out), byte_range, contents_start, contents_end


def _pdf_date():
    import time
    offset = -time.timezone if not time.localtime().tm_isdst else -time.altzone
    sign = "+" if offset >= 0 else "-"
    offset = abs(offset)
    return time.strftime("D:%Y%m%d%H%M%S") + "%s%02d'%02d'" % (sign, offset // 3600, offset % 3600 // 60)


def embed_signature(prepared, contents_start, contents_end, der):
    """Write the DER CMS into the prepared placeholder; length is checked."""
    hexed = der.hex().encode()
    if len(hexed) > contents_end - contents_start:
        raise ValueError("Signature too large")
    out = bytearray(prepared)
    if out[contents_start - 1:contents_start] != b"<" or out[contents_end:contents_end + 1] != b">":
        raise ValueError("Signature placeholder moved")
    out[contents_start:contents_start + len(hexed)] = hexed
    return bytes(out)
