"""Private editable snapshots and same-volume, create-only publication."""
import hashlib
import os
from pathlib import Path
import shutil
import stat
import tempfile

from office_input import check_package
from delimited import SEPARATORS, read_rows

FORMATS = {".docx": "Office Open XML Text", ".xlsx": "Calc MS Excel 2007 XML",
           ".pptx": "Impress MS PowerPoint 2007 XML", ".odp": "impress8", ".ppt": "MS PowerPoint 97", ".txt": "Text (encoded)",
           ".xls": "MS Excel 97", ".ods": "calc8", ".odt": "writer8", ".rtf": "Rich Text Format", ".doc": "MS Word 97"}
WRITER_TEMPLATES = {".dotx": ("Office Open XML Text Template", ".docx"), ".ott": ("writer8_template", ".odt")}
OFFICE_TEMPLATES = {**WRITER_TEMPLATES, ".xltx": ("Calc MS Excel 2007 XML Template", ".xlsx"),
                   ".ots": ("calc8_template", ".ods"),
                   ".potx": ("Impress MS PowerPoint 2007 XML Template", ".pptx"),
                   ".otp": ("impress8_template", ".odp")}
VIEW_ONLY = {".pdf", ".png", ".jpg", ".jpeg"}
DOCUMENT_PATHS = FORMATS.keys() | OFFICE_TEMPLATES.keys() | VIEW_ONLY | SEPARATORS.keys()
MAX_BYTES = 100 * 1024**2


def local_path(value):
    path = Path(value)
    if not path.is_absolute() or ".." in path.parts or path.suffix.lower() not in DOCUMENT_PATHS:
        raise ValueError("Unsupported document path")
    if os.name == "nt":
        import ctypes
        if len(path.drive) != 2 or ":" in str(path)[2:] or os.path.isreserved(path):
            raise ValueError("Expected a local document")
        if ctypes.windll.kernel32.GetDriveTypeW(path.anchor) not in (2, 3):
            raise ValueError("Expected local storage")
        for parent in path.parents:
            if parent.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                raise ValueError("Redirected directory")
    return path


def snapshot(source, session):
    source = local_path(source)
    info = source.lstat()
    if not stat.S_ISREG(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError("Expected a regular input")
    if info.st_size > MAX_BYTES or (not info.st_size and source.suffix.lower() not in {".txt", *SEPARATORS}):
        raise ValueError("Input outside size budget")
    target = session / ("working" + source.suffix.lower())
    with source.open("rb") as src, target.open("xb") as dst:
        while chunk := src.read(1024**2):
            if dst.tell() + len(chunk) > MAX_BYTES:
                raise ValueError("Input exceeds size budget")
            dst.write(chunk)
    if target.suffix in FORMATS.keys() | OFFICE_TEMPLATES.keys() and target.suffix != ".txt":
        validate_editable(target)
    elif target.suffix == ".txt":
        with target.open(encoding="utf-8-sig") as text:
            while text.read(65536):
                pass
    return target


def validate_editable(path):
    if path.suffix in (".odt", ".ott", ".ods", ".ots", ".odp", ".otp"):
        from writer_input import check_odf
        check_odf(path)
    elif path.suffix == ".xls":
        from binary_sheet import check_xls
        check_xls(path)
    elif path.suffix == ".ppt":
        from binary_slides import check_ppt
        check_ppt(path)
    elif path.suffix == ".rtf":
        from writer_input import check_rtf
        check_rtf(path)
    elif path.suffix == ".doc":
        from writer_input import check_doc
        check_doc(path)
    else:
        check_package(path)


def save_copy(destination, extension, write_document, *, track_digest=False):
    destination = local_path(destination)
    if extension not in FORMATS.keys() | SEPARATORS.keys() | {".pdf"} or destination.suffix.lower() != extension or os.path.lexists(destination):
        raise ValueError("Choose a new name with the same format")
    stage = Path(tempfile.mkdtemp(prefix=".modocs-save-", dir=destination.parent))
    try:
        output = stage / ("document" + extension)
        write_document(output)
        size = output.stat().st_size
        if size > MAX_BYTES or (not size and extension not in {".txt", *SEPARATORS}):
            raise ValueError("Output outside size budget")
        if extension == ".pdf":
            with output.open("rb") as pdf:
                if pdf.read(5) != b"%PDF-":
                    raise ValueError("Invalid PDF output")
                pdf.seek(max(0, size - 1024))
                if not pdf.read().rstrip().endswith(b"%%EOF"):
                    raise ValueError("Incomplete PDF output")
        elif extension in SEPARATORS:
            for _ in read_rows(output):
                pass
        elif extension != ".txt":
            validate_editable(output)
        with output.open("rb+") as stream:
            os.fsync(stream.fileno())
        # Remember only bytes produced by this tab. Another writer can replace
        # the destination as soon as the atomic publication returns.
        digest = digest_file(output) if track_digest else None
        if os.name == "nt":
            os.rename(output, destination)
        else:
            os.link(output, destination)
        return digest
    finally:
        shutil.rmtree(stage)


def digest_file(path):
    digest = hashlib.sha256()
    total = 0
    with path.open("rb") as stream:
        while chunk := stream.read(1024**2):
            total += len(chunk)
            if total > MAX_BYTES:
                raise ValueError("File exceeds size budget")
            digest.update(chunk)
    return digest.hexdigest()


class ConcurrentSaveError(ValueError):
    """The conflicting version was retained in the unique previous-version backup."""


def update_owned_copy(destination, extension, expected_digest, write_document):
    """Replace an app-published copy, retaining the exact previous bytes on Windows."""
    import ctypes
    import uuid

    path = local_path(destination)
    if os.name != "nt" or path.suffix.lower() != extension:
        raise ValueError("Unsupported update")
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError("Unsafe destination")
    if info.st_size > MAX_BYTES or digest_file(path) != expected_digest:
        raise FileExistsError("Destination changed")
    with tempfile.TemporaryDirectory(prefix=".modocs-update-", dir=path.parent) as work:
        staged = Path(work) / ("document" + extension)
        digest = save_copy(staged, extension, write_document, track_digest=True)
        backup = path.with_name(path.stem + ".previous-" + uuid.uuid4().hex + extension)
        replace = ctypes.WinDLL("kernel32", use_last_error=True).ReplaceFileW
        replace.argtypes = (ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_wchar_p,
                            ctypes.c_uint32, ctypes.c_void_p, ctypes.c_void_p)
        if not replace(str(path), str(staged), str(backup), 0, None, None):
            raise ctypes.WinError(ctypes.get_last_error())
        if digest_file(backup) != expected_digest:
            raise ConcurrentSaveError("Changed destination retained in previous-version backup")
        return digest
