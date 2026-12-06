"""R15 Mo Archive: browse, extract, create and change ZIP, 7Z, TAR and GZIP
archives, and browse and extract RAR, offline through libarchive.

Everything is bounded: entry counts, expanded bytes against the archive size
and the free disk space, name lengths and depth. Unsafe names (absolute,
drive-qualified, parent references, Windows device names) and links are never
written. Extraction goes to a private folder beside the destination and is
renamed into place only when it finished; a changed or new archive is written
to a private file, read back and compared entry by entry, then swapped in, so
the original stays as it was on any failure or cancel."""
import contextlib
import ctypes
import hashlib
import os
import re
import shutil
import time
import uuid
from pathlib import Path

MAX_ENTRIES = 100_000
MAX_EXPANDED = 16 << 30          # bytes written by one extraction
MAX_RATIO = 1000                 # expanded / archive bytes, past BOMB_FLOOR
BOMB_FLOOR = 256 << 20
SPACE_MARGIN = 256 << 20         # always leave this much free on the disk
MAX_NAME = 1024
MAX_DEPTH = 64
STAGE_LIMIT = 2 << 30            # one entry opened in a tab
CHUNK = 1 << 16

# kind: (libarchive format, filter, extension)
WRITABLE = {
    "zip": ("zip", None, ".zip"),
    "7z": ("7zip", None, ".7z"),
    "tar": ("pax_restricted", None, ".tar"),
    "tar.gz": ("pax_restricted", "gzip", ".tar.gz"),
    "gz": ("raw", "gzip", ".gz"),
}
LEVELS = range(0, 10)
DEVICE = re.compile(r"^(con|prn|aux|nul|com[0-9]|lpt[0-9]|conin\$|conout\$)(\..*)?$", re.IGNORECASE)
BAD_CHARS = re.compile(r'[<>:"|?*\x00-\x1f]')


class ArchiveError(Exception):
    """str(error) is a stable code the shell translates."""


def _lib():
    """libarchive-c over the archive.dll MoDocs ships in runtime/archive."""
    if not os.environ.get("LIBARCHIVE"):
        bundled = Path(__file__).resolve().parent.parent / "runtime" / "archive" / "archive.dll"
        if bundled.is_file():
            os.environ["LIBARCHIVE"] = str(bundled)
    try:
        import libarchive
        import libarchive.ffi as ffi
    except (ImportError, OSError, AttributeError, TypeError):
        raise ArchiveError("ArchiveLibraryMissing")
    if not hasattr(ffi.libarchive, "archive_entry_is_encrypted"):
        raise ArchiveError("ArchiveLibraryMissing")
    ffi.libarchive.archive_entry_is_encrypted.argtypes = [ctypes.c_void_p]
    ffi.libarchive.archive_entry_is_encrypted.restype = ctypes.c_int
    return libarchive, ffi


def _translate(error, passphrase):
    text = str(error).lower()
    if "passphrase required" in text or "passphrase is required" in text:
        return ArchiveError("PasswordNeeded")
    if "incorrect passphrase" in text or "decryption error" in text or "wrong password" in text:
        return ArchiveError("WrongPassword" if passphrase else "PasswordNeeded")
    if "encrypt" in text and "unsupported" in text:
        return ArchiveError("EncryptionUnsupported")
    if "unrecognized archive format" in text or "unrecognized format" in text:
        return ArchiveError("NotAnArchive")
    return ArchiveError("Damaged")


def safe_parts(name):
    """The relative path parts to write an entry to, or None when the name is
    unsafe anywhere (Windows rules apply everywhere, archives travel)."""
    if not name or len(name) > MAX_NAME:
        return None
    name = name.replace("\\", "/")
    if name.startswith("/") or re.match(r"^[A-Za-z]:", name):
        return None
    parts = [p for p in name.split("/") if p not in ("", ".")]
    if not parts or len(parts) > MAX_DEPTH:
        return None
    for part in parts:
        if part == ".." or BAD_CHARS.search(part) or DEVICE.match(part) or part.endswith((" ", ".")):
            return None
    return parts


def _kind_of(format_name, filters, path):
    name = (format_name or b"").decode("ascii", "replace").lower()
    filters = [f.decode("ascii", "replace").lower() if isinstance(f, bytes) else str(f).lower() for f in (filters or [])]
    if name.startswith("zip"):
        return "zip"
    if name.startswith("7-zip"):
        return "7z"
    if name.startswith("rar"):
        return "rar"
    if "tar" in name or "pax" in name:
        return "tar.gz" if "gzip" in filters else ("tar" if all(f in ("none", "") for f in filters) else "tar+")
    if name == "raw" and "gzip" in filters:
        return "gz"
    return "other"


def _gz_name(path):
    stem = Path(path).name
    return stem[:-3] if stem.lower().endswith(".gz") and len(stem) > 3 else stem + ".out"


def _is_gzip(path):
    with open(path, "rb") as source:
        return source.read(2) == b"\x1f\x8b"


def _open(lib, path, passphrase, raw):
    if raw:
        return lib.file_reader(str(path), format_name="raw", filter_name="gzip", passphrase=passphrase)
    return lib.file_reader(str(path), passphrase=passphrase)


def _entry_kind(entry):
    if entry.isdir:
        return "dir"
    if entry.issym or entry.islnk:
        return "link"
    if entry.isreg:
        return "file"
    return "other"


def _walk(path, passphrase, visit, cancelled=None):
    """Iterate entries as (name, entry) and return (kind, encrypted). A
    standalone .gz is one logical file named after the archive."""
    lib, ffi = _lib()
    path = Path(path)
    if not path.is_file():
        raise ArchiveError("NotFound")
    raw = False
    for attempt in (0, 1):
        try:
            count, kind, encrypted, current = 0, None, False, False
            with _open(lib, path, passphrase, raw) as reader:
                for entry in reader:
                    if cancelled is not None and cancelled():
                        raise ArchiveError("Cancelled")
                    count += 1
                    if count > MAX_ENTRIES:
                        raise ArchiveError("TooManyEntries")
                    if kind is None:
                        kind = _kind_of(reader.format_name, reader.filter_names, path)
                    current = bool(ffi.libarchive.archive_entry_is_encrypted(entry._entry_p))
                    encrypted = encrypted or current
                    name = _gz_name(path) if kind == "gz" else (entry.pathname or "")
                    visit(name, entry, current)
                    current = False
                if kind is None:
                    kind = _kind_of(reader.format_name, reader.filter_names, path)
            return kind, encrypted
        except ArchiveError:
            raise
        except Exception as error:  # libarchive.exception.ArchiveError and ctypes failures
            if current and kind == "rar":
                raise ArchiveError("EncryptionUnsupported")  # libarchive cannot decrypt RAR data
            translated = _translate(error, passphrase)
            if str(translated) == "NotAnArchive" and not raw and _is_gzip(path):
                raw = True
                continue
            raise translated
    raise ArchiveError("NotAnArchive")


def describe(path, passphrase=None, cancelled=None):
    """Entries without extracting any data."""
    entries = []

    def visit(name, entry, encrypted):
        size = entry.size if entry.size is not None and entry.size >= 0 else None
        entries.append({"name": name.replace("\\", "/"), "size": size, "mtime": int(entry.mtime or 0),
                        "kind": _entry_kind(entry), "encrypted": bool(encrypted), "safe": safe_parts(name) is not None})

    kind, encrypted = _walk(path, passphrase, visit, cancelled)
    if kind == "gz" and entries:
        entries[0]["size"] = None  # gzip does not record it reliably past 4 GiB
    return {"format": kind, "encrypted": encrypted or any(e["encrypted"] for e in entries),
            "writable": kind in WRITABLE and kind != "gz", "entries": entries,
            "size": Path(path).stat().st_size}


def _wanted(names):
    if names is None:
        return lambda name: True
    chosen = [n.replace("\\", "/").strip("/") for n in names]
    return lambda name: any(name.strip("/") == n or name.startswith(n + "/") for n in chosen)


def _unique(folder, name):
    target = folder / name
    n = 2
    while target.exists():
        target = folder / ("%s (%d)" % (name, n))
        n += 1
    return target


def _budget(folder, archive_size):
    free = shutil.disk_usage(str(folder)).free - SPACE_MARGIN
    if free <= 0:
        raise ArchiveError("NoSpace")
    return free


def _write_entry(entry, target, state, limit):
    """Stream one entry to disk within the running byte budget."""
    digest = hashlib.sha256()
    with open(target, "xb") as out:
        for block in entry.get_blocks(CHUNK):
            state["bytes"] += len(block)
            if state["bytes"] > limit:
                raise ArchiveError("NoSpace" if limit == state["free"] else "TooLarge")
            if state["bytes"] > BOMB_FLOOR and state["bytes"] > MAX_RATIO * max(1, state["archive"]):
                raise ArchiveError("TooExpanded")
            out.write(block)
            digest.update(block)
            if state.get("progress"):
                state["progress"](state["bytes"], state["total"])
            if state.get("cancelled") and state["cancelled"]():
                raise ArchiveError("Cancelled")
    if entry.mtime:
        try:
            os.utime(target, (entry.mtime, entry.mtime))
        except (OSError, OverflowError, ValueError):
            pass
    return digest.hexdigest()


def extract(path, destination, names=None, passphrase=None, progress=None, cancelled=None):
    """Extract into a new folder named after the archive inside destination.
    Returns the folder, counts and the entries left out with a reason."""
    path, destination = Path(path), Path(destination)
    if not destination.is_dir():
        raise ArchiveError("NoDestination")
    listing = describe(path, passphrase, cancelled)
    wanted = _wanted(names)
    declared = sum(e["size"] or 0 for e in listing["entries"] if e["kind"] == "file" and wanted(e["name"]))
    free = _budget(destination, listing["size"])
    if declared > free:
        raise ArchiveError("NoSpace")
    stem = Path(path).name
    for suffix in (".tar.gz", ".tgz", ".zip", ".7z", ".rar", ".tar", ".gz"):
        if stem.lower().endswith(suffix) and len(stem) > len(suffix):
            stem = stem[:-len(suffix)]
            break
    work = destination / (".mo-extract-" + uuid.uuid4().hex[:12])
    work.mkdir()
    state = {"bytes": 0, "total": declared, "archive": listing["size"], "free": free,
             "progress": progress, "cancelled": cancelled}
    limit = min(MAX_EXPANDED, free)
    seen, skipped, done = set(), [], 0

    def visit(name, entry, encrypted):
        nonlocal done
        if not wanted(name.replace("\\", "/")):
            return
        kind = _entry_kind(entry)
        parts = safe_parts(name)
        if parts is None:
            skipped.append({"name": name, "reason": "unsafe"})
            return
        if kind in ("link", "other"):
            skipped.append({"name": name, "reason": kind})
            return
        key = "/".join(parts).casefold()
        if key in seen:
            skipped.append({"name": name, "reason": "duplicate"})
            return
        seen.add(key)
        target = work.joinpath(*parts)
        if kind == "dir":
            target.mkdir(parents=True, exist_ok=True)
            return
        target.parent.mkdir(parents=True, exist_ok=True)
        _write_entry(entry, target, state, limit)
        done += 1

    try:
        _walk(path, passphrase, visit, cancelled)
        final = _unique(destination, stem)
        os.replace(work, final)
    except BaseException:
        shutil.rmtree(work, ignore_errors=True)
        raise
    return {"folder": str(final), "done": done, "skipped": skipped, "bytes": state["bytes"]}


def stage(path, name, folder, passphrase=None, cancelled=None):
    """One file entry into a private folder, to open it in a workspace tab."""
    folder = Path(folder)
    folder.mkdir(parents=True, exist_ok=True)
    found = {}
    work = Path(folder, uuid.uuid4().hex[:12])
    work.mkdir()
    wanted = name.replace("\\", "/")

    def visit(entry_name, entry, encrypted):
        if found or entry_name.replace("\\", "/") != wanted:
            return
        parts = safe_parts(entry_name)
        if parts is None or _entry_kind(entry) != "file":
            raise ArchiveError("UnsafeEntry")
        target = work / parts[-1]
        state = {"bytes": 0, "total": entry.size or 0, "archive": Path(path).stat().st_size,
                 "free": _budget(work, 0), "cancelled": cancelled}
        _write_entry(entry, target, state, min(STAGE_LIMIT, state["free"]))
        found["path"] = str(target)

    try:
        _walk(path, passphrase, visit, cancelled)
        if not found:
            raise ArchiveError("EntryMissing")
    except BaseException:
        shutil.rmtree(work, ignore_errors=True)
        raise
    return found["path"]


def test(path, passphrase=None, progress=None, cancelled=None):
    """Read every byte back; libarchive checks CRCs and MACs as it goes."""
    listing = describe(path, passphrase, cancelled)
    state = {"bytes": 0, "files": 0}
    total = sum(e["size"] or 0 for e in listing["entries"])
    archive = max(1, listing["size"])

    def visit(name, entry, encrypted):
        if _entry_kind(entry) != "file":
            return
        for block in entry.get_blocks(CHUNK):
            state["bytes"] += len(block)
            if state["bytes"] > BOMB_FLOOR and state["bytes"] > MAX_RATIO * archive:
                raise ArchiveError("TooExpanded")
            if progress:
                progress(state["bytes"], total)
            if cancelled is not None and cancelled():
                raise ArchiveError("Cancelled")
        state["files"] += 1

    _walk(path, passphrase, visit, cancelled)
    return {"files": state["files"], "bytes": state["bytes"], "format": listing["format"]}


def _options(kind, level, passphrase):
    fmt, filt, _ = WRITABLE[kind]
    options = []
    if level is not None:
        if level not in LEVELS:
            raise ArchiveError("BadLevel")
        if kind == "zip":
            options.append("zip:compression=%s" % ("store" if level == 0 else "deflate"))
            if level:
                options.append("zip:compression-level=%d" % level)
        elif kind == "7z":
            options.append("7zip:compression=%s" % ("store" if level == 0 else "lzma2"))
            if level:
                options.append("7zip:compression-level=%d" % level)
        elif filt == "gzip":
            options.append("gzip:compression-level=%d" % max(1, level))
    if kind == "zip":
        # Names in UTF-8 with the ZIP language flag. Without it libarchive uses
        # the Windows ANSI code page and refuses Arabic names.
        options.append("zip:hdrcharset=UTF-8")
    if passphrase:
        if kind != "zip":
            raise ArchiveError("EncryptionUnsupported")
        options.append("zip:encryption=aes256")
    return fmt, filt, ",".join(options)


@contextlib.contextmanager
def _writer(lib, work, fmt, filt, options, passphrase):
    """An archive written through a file MoDocs opens and closes itself.
    libarchive leaves its own file open after a failed write, which on
    Windows keeps the private file locked so it cannot be removed."""
    failure = []

    def write(data):
        try:
            return out.write(data)
        except OSError as error:
            failure.append(error)
            return -1

    with open(work, "xb") as out:
        try:
            with lib.custom_writer(write, fmt, filt, block_size=1 << 20, options=options, passphrase=passphrase) as writer:
                yield writer
        except Exception:
            if failure:
                raise failure[0] from None
            raise
        if failure:
            raise failure[0]
        out.flush()
        os.fsync(out.fileno())


def _sources(items):
    """Files to add as (archive name, path on disk); folders recurse and keep
    their own name. Links and reparse points are left out."""
    found = []
    for item in items:
        source = Path(item["source"])
        prefix = [p for p in str(item.get("folder") or "").replace("\\", "/").split("/") if p]
        if source.is_symlink():
            continue
        if source.is_dir():
            found.append(("/".join(prefix + [source.name]) + "/", None))
            for root, dirs, files in os.walk(source):
                dirs[:] = sorted(d for d in dirs if not Path(root, d).is_symlink())
                rel = Path(root).relative_to(source.parent).parts
                for d in dirs:
                    found.append(("/".join(prefix + list(rel) + [d]) + "/", None))
                for f in sorted(files):
                    if not Path(root, f).is_symlink():
                        found.append(("/".join(prefix + list(rel) + [f]), Path(root, f)))
        elif source.is_file():
            found.append(("/".join(prefix + [source.name]), source))
        else:
            raise ArchiveError("NotFound")
    for name, _ in found:
        if safe_parts(name.rstrip("/")) is None:
            raise ArchiveError("BadName")
    if len(found) > MAX_ENTRIES:
        raise ArchiveError("TooManyEntries")
    return found


def _file_chunks(path, digest, state):
    with open(path, "rb") as source:
        while True:
            block = source.read(CHUNK)
            if not block:
                return
            digest.update(block)
            state["bytes"] += len(block)
            if state.get("progress"):
                state["progress"](state["bytes"], state["total"])
            if state.get("cancelled") and state["cancelled"]():
                raise ArchiveError("Cancelled")
            yield block


def _verify(path, kind, passphrase, expected):
    """Read the new archive back and compare every entry's bytes."""
    found = {}

    def visit(name, entry, encrypted):
        if _entry_kind(entry) == "dir":
            found[name.rstrip("/") + "/"] = None
            return
        digest = hashlib.sha256()
        for block in entry.get_blocks(CHUNK):
            digest.update(block)
        found[name] = digest.hexdigest()

    try:
        got, _ = _walk(path, passphrase, visit)
    except ArchiveError:
        raise ArchiveError("VerifyFailed")
    if kind == "gz":
        got_values = list(found.values())
        return got == "gz" and got_values == [v for v in expected.values()]
    return found == expected


def _publish(work, target, replace):
    target = Path(target)
    if target.exists() and not replace:
        raise ArchiveError("NameTaken")
    os.replace(work, target)


def _private(target):
    return Path(target).parent / (".%s.%s.mo-archive" % (Path(target).name, uuid.uuid4().hex[:12]))


def create(target, items, kind, level=6, passphrase=None, replace=False, progress=None, cancelled=None):
    """A new archive from files and folders on disk."""
    lib, _ = _lib()
    if kind not in WRITABLE:
        raise ArchiveError("Unsupported")
    fmt, filt, options = _options(kind, level, passphrase)
    found = _sources(items)
    if kind == "gz" and (len(found) != 1 or found[0][1] is None):
        raise ArchiveError("OneFileOnly")
    target = Path(target)
    if not target.parent.is_dir():
        raise ArchiveError("NoDestination")
    if target.exists() and not replace:
        raise ArchiveError("NameTaken")
    total = sum(p.stat().st_size for _, p in found if p is not None)
    if total > _budget(target.parent, 0):
        raise ArchiveError("NoSpace")
    work = _private(target)
    state = {"bytes": 0, "total": total, "progress": progress, "cancelled": cancelled}
    expected = {}
    try:
        try:
            with _writer(lib, work, fmt, filt, options, passphrase or None) as writer:
                for name, source in found:
                    if source is None:
                        writer.add_file_from_memory(name, 0, b"", filetype=0o040000, permission=0o755,
                                                    mtime=int(time.time()))
                        expected[name] = None
                        continue
                    digest = hashlib.sha256()
                    info = source.stat()
                    writer.add_file_from_memory(Path(source).name if kind == "gz" else name, info.st_size,
                                                _file_chunks(source, digest, state), mtime=int(info.st_mtime))
                    expected[_gz_name(target) if kind == "gz" else name] = digest.hexdigest()
        except (ArchiveError, OSError):
            raise
        except Exception as error:
            raise _translate(error, passphrase)
        if not _verify(work, kind, passphrase, expected):
            raise ArchiveError("VerifyFailed")
        _publish(work, target, replace)
    except BaseException:
        if work.exists():
            work.unlink()
        raise
    return {"target": str(target), "entries": len(found), "bytes": target.stat().st_size}


def update(path, changes, level=6, passphrase=None, progress=None, cancelled=None):
    """Remove, rename and add entries by rebuilding the archive, then swap it
    in. Encrypted ZIP archives stay encrypted with the same password."""
    lib, _ = _lib()
    path = Path(path)
    listing = describe(path, passphrase, cancelled)
    kind = listing["format"]
    if kind not in WRITABLE or kind == "gz":
        raise ArchiveError("Unsupported")
    if listing["encrypted"] and not passphrase:
        raise ArchiveError("PasswordNeeded")
    remove = [n.replace("\\", "/").strip("/") for n in changes.get("remove") or []]
    rename = {k.replace("\\", "/").strip("/"): v.replace("\\", "/").strip("/") for k, v in (changes.get("rename") or {}).items()}
    for new in rename.values():
        if safe_parts(new) is None:
            raise ArchiveError("BadName")
    added = _sources(changes.get("add") or [])

    def renamed(name):
        clean = name.strip("/")
        for old, new in rename.items():
            if clean == old or clean.startswith(old + "/"):
                return new + clean[len(old):] + ("/" if name.endswith("/") else "")
        return name

    def removed(name):
        clean = name.strip("/")
        return any(clean == n or clean.startswith(n + "/") for n in remove)

    kept = [e for e in listing["entries"] if not removed(e["name"])]
    names = [renamed(e["name"]).strip("/").casefold() for e in kept] + [n.strip("/").casefold() for n, _ in added]
    if len(set(names)) != len(names):
        raise ArchiveError("NameTaken")
    missing = [n for n in list(remove) + list(rename) if not any(
        e["name"].strip("/") == n or e["name"].strip("/").startswith(n + "/") for e in listing["entries"])]
    if missing:
        raise ArchiveError("EntryMissing")
    fmt, filt, options = _options(kind, level, passphrase if listing["encrypted"] or (passphrase and kind == "zip") else None)
    total = sum(e["size"] or 0 for e in kept) + sum(p.stat().st_size for _, p in added if p is not None)
    if total > _budget(path.parent, 0):
        raise ArchiveError("NoSpace")
    work = _private(path)
    state = {"bytes": 0, "total": total, "progress": progress, "cancelled": cancelled}
    expected = {}
    encrypt = passphrase if (listing["encrypted"] or kind == "zip") and passphrase else None
    try:
        try:
            with _writer(lib, work, fmt, filt, options, encrypt) as writer:
                def copy(name, entry, encrypted):
                    if removed(name):
                        return
                    kind_ = _entry_kind(entry)
                    if kind_ in ("link", "other"):
                        return  # links are never carried into an archive MoDocs writes
                    new = renamed(name)
                    if kind_ == "dir":
                        new = new.rstrip("/") + "/"
                        writer.add_file_from_memory(new, 0, b"", filetype=0o040000, permission=0o755,
                                                    mtime=int(entry.mtime or 0))
                        expected[new] = None
                        return
                    digest = hashlib.sha256()

                    def blocks():
                        for block in entry.get_blocks(CHUNK):
                            digest.update(block)
                            state["bytes"] += len(block)
                            if progress:
                                progress(state["bytes"], total)
                            if cancelled is not None and cancelled():
                                raise ArchiveError("Cancelled")
                            yield block
                    size = entry.size
                    if size is None or size < 0:
                        raise ArchiveError("Unsupported")
                    writer.add_file_from_memory(new, size, blocks(), mtime=int(entry.mtime or 0))
                    expected[new] = digest.hexdigest()

                _walk(path, passphrase, copy, cancelled)
                for name, source in added:
                    if source is None:
                        writer.add_file_from_memory(name, 0, b"", filetype=0o040000, permission=0o755,
                                                    mtime=int(time.time()))
                        expected[name] = None
                        continue
                    digest = hashlib.sha256()
                    info = source.stat()
                    writer.add_file_from_memory(name, info.st_size, _file_chunks(source, digest, state),
                                                mtime=int(info.st_mtime))
                    expected[name] = digest.hexdigest()
        except (ArchiveError, OSError):
            raise
        except Exception as error:
            raise _translate(error, passphrase)
        if not _verify(work, kind, encrypt, expected):
            raise ArchiveError("VerifyFailed")
        _publish(work, path, True)
    except BaseException:
        if work.exists():
            work.unlink()
        raise
    return {"target": str(path), "entries": len(expected), "bytes": path.stat().st_size}
