"""Mo Batch: previewed, bounded and journaled file operations (R13).

Every operation is planned first. A plan lists each source, its proposed
result and any problem, and nothing touches the disk until the plan is run.
Copy mode (the default) never changes the sources. In-place renames and
moves run in two phases through hidden temporary names, are recorded in a
journal that is flushed to disk before each step, and are rolled back as a
whole on failure, cancellation or an interrupted run found at the next start.
"""
import fnmatch
import hashlib
import json
import os
import re
import stat
import threading
import time
import unicodedata
import uuid
from datetime import datetime
from pathlib import Path

MAX_FILES = 20000
MAX_DEPTH = 32
MAX_NAME = 255
MAX_PATH = 32000
CHUNK = 1 << 20
HISTORY = 20
PREFIX = ".mo-batch-"

INVALID = set('<>:"/\\|?*') | {chr(i) for i in range(32)}
RESERVED = {"CON", "PRN", "AUX", "NUL"} | {f"COM{i}" for i in range(1, 10)} | {f"LPT{i}" for i in range(1, 10)} \
    | {"COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "CONIN$", "CONOUT$"}
ARABIC_DIGITS = str.maketrans("0123456789", "٠١٢٣٤٥٦٧٨٩")
LATIN_LETTERS = "abcdefghijklmnopqrstuvwxyz"
ARABIC_LETTERS = "ابتثجحخدذرزسشصضطظعغفقكلمنهوي"
TOKEN = re.compile(r"\{([a-z]+)\}")

CATEGORIES = {
    "images": {".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".ico"},
    "pdf": {".pdf"},
    "documents": {".doc", ".docx", ".dot", ".dotx", ".odt", ".ott", ".rtf", ".txt", ".md"},
    "spreadsheets": {".xls", ".xlsx", ".xltx", ".ods", ".ots", ".csv", ".tsv"},
    "presentations": {".ppt", ".pptx", ".potx", ".odp", ".otp"},
    "archives": {".zip", ".7z", ".rar", ".tar", ".gz", ".tgz"},
    "audio": {".mp3", ".wav", ".flac", ".m4a", ".ogg", ".aac"},
    "video": {".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm"},
}
DEFAULT_LABELS = {
    "images": "Images", "pdf": "PDF", "documents": "Documents", "spreadsheets": "Spreadsheets",
    "presentations": "Presentations", "archives": "Archives", "audio": "Audio", "video": "Video",
    "other": "Other", "small": "Small", "medium": "Medium", "large": "Large",
}
SMALL, LARGE = 1 << 20, 100 << 20


class BatchError(ValueError):
    """A request the plan cannot satisfy. The message is a stable code."""


class ItemRefused(Exception):
    """One file cannot be processed; the run goes on by its error policy."""


class Entry:
    __slots__ = ("path", "rel", "size", "mtime")

    def __init__(self, path, rel, size, mtime):
        self.path, self.rel, self.size, self.mtime = path, rel, size, mtime

    @property
    def name(self):
        return self.path.name

    @property
    def ext(self):
        return self.path.suffix

    @property
    def stem(self):
        return self.path.stem if self.path.suffix else self.path.name


def _redirected(info):
    attributes = getattr(info, "st_file_attributes", 0)
    return stat.S_ISLNK(info.st_mode) or bool(attributes & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400))


def _matches(name, patterns):
    folded = name.casefold()
    return any(fnmatch.fnmatchcase(folded, pattern.casefold()) for pattern in patterns)


def scan(root, recursive=False, include=(), exclude=(), max_files=MAX_FILES):
    """Regular files under root. Links, junctions and other reparse points are
    never followed or listed; our own temporary files are ignored."""
    root = Path(root)
    info = os.lstat(root)
    if _redirected(info) or not stat.S_ISDIR(info.st_mode):
        raise BatchError("SourceNotFolder")
    found, stack = [], [(root, 0)]
    while stack:
        folder, depth = stack.pop()
        try:
            with os.scandir(folder) as listing:
                items = sorted(listing, key=lambda item: item.name)
        except PermissionError:
            continue
        for item in items:
            if item.name.startswith(PREFIX):
                continue
            try:
                info = item.stat(follow_symlinks=False)
            except OSError:
                continue
            if _redirected(info):
                continue
            if stat.S_ISDIR(info.st_mode):
                if recursive and depth < MAX_DEPTH and not _matches(item.name, exclude):
                    stack.append((Path(item.path), depth + 1))
                continue
            if not stat.S_ISREG(info.st_mode):
                continue
            if include and not _matches(item.name, include):
                continue
            if exclude and _matches(item.name, exclude):
                continue
            if len(found) >= max_files:
                raise BatchError("TooManyFiles")
            path = Path(item.path)
            found.append(Entry(path, path.relative_to(root).as_posix(), info.st_size, info.st_mtime))
    found.sort(key=lambda entry: natural_key(entry.rel))
    return found


def natural_key(text):
    """Case-insensitive order with numbers compared by value, including
    Arabic-Indic digits: ملف٢ sorts before ملف١٠."""
    parts = re.split(r"(\d+)", unicodedata.normalize("NFC", text))
    return [(0, int(part), part) if part.isdigit() else (1, part.casefold(), part) for part in parts if part]


def sort_entries(entries, by="name", descending=False, manual=None):
    if by == "manual":
        rank = {rel: index for index, rel in enumerate(manual or [])}
        return sorted(entries, key=lambda e: (rank.get(e.rel, len(rank)), natural_key(e.rel)))
    keys = {
        "name": lambda e: natural_key(e.name) + [(2, e.rel, e.rel)],
        "path": lambda e: natural_key(e.rel),
        "date": lambda e: (e.mtime, natural_key(e.rel)),
        "size": lambda e: (e.size, natural_key(e.rel)),
        "type": lambda e: (e.ext.casefold(), natural_key(e.rel)),
    }
    if by not in keys:
        raise BatchError("UnknownSort")
    return sorted(entries, key=keys[by], reverse=bool(descending))


def format_number(value, pad=0, digits="western"):
    if value < 0:
        raise BatchError("NegativeNumber")
    if digits in ("latin", "arabic-letters"):
        letters = LATIN_LETTERS if digits == "latin" else ARABIC_LETTERS
        value += 1
        text = ""
        while value:
            value, rest = divmod(value - 1, len(letters))
            text = letters[rest] + text
        return text
    text = str(value).zfill(max(0, min(int(pad), 12)))
    if digits == "arabic":
        return text.translate(ARABIC_DIGITS)
    if digits != "western":
        raise BatchError("UnknownDigits")
    return text


def problem(name):
    """Why a file name cannot be created on Windows, or None."""
    if not name or name in (".", ".."):
        return "Empty"
    if len(name) > MAX_NAME:
        return "TooLong"
    if any(char in INVALID for char in name):
        return "InvalidCharacter"
    if name[-1] in ". ":
        return "TrailingDotOrSpace"
    if name.split(".")[0].rstrip(" ").upper() in RESERVED:
        return "ReservedName"
    return None


def new_name(entry, index, rules):
    """Result name for one entry under the rename rules."""
    numbering = rules.get("numbering") or {}
    number = int(numbering.get("start", 1)) + index * int(numbering.get("step", 1))
    when = datetime.fromtimestamp(entry.mtime)
    values = {
        "name": entry.stem,
        "n": format_number(number, numbering.get("pad", 0), numbering.get("digits", "western")),
        "ext": entry.ext[1:],
        "date": when.strftime("%Y-%m-%d"),
        "time": when.strftime("%H%M%S"),
        "parent": entry.path.parent.name,
    }
    template = rules.get("template") or "{name}"
    unknown = {token for token in TOKEN.findall(template) if token not in values}
    if unknown:
        raise BatchError("UnknownToken")
    stem = TOKEN.sub(lambda match: values[match.group(1)], template)
    find = rules.get("find") or ""
    if find:
        replacement = rules.get("replace") or ""
        if rules.get("case_sensitive", True):
            stem = stem.replace(find, replacement)
        else:
            stem = re.sub(re.escape(find), lambda _: replacement, stem, flags=re.IGNORECASE)
    stem = (rules.get("prefix") or "") + stem + (rules.get("suffix") or "")
    case = rules.get("case", "keep")
    if case == "lower":
        stem = stem.lower()
    elif case == "upper":
        stem = stem.upper()
    elif case != "keep":
        raise BatchError("UnknownCase")
    extension = entry.ext if rules.get("keep_extension", True) else ""
    return unicodedata.normalize("NFC", stem.strip() + extension)


def category(entry):
    ext = entry.ext.casefold()
    for name, extensions in CATEGORIES.items():
        if ext in extensions:
            return name
    return "other"


def organize_folder(entry, by, labels):
    if by == "type":
        return [labels.get(category(entry)) or DEFAULT_LABELS[category(entry)]]
    if by == "date":
        when = datetime.fromtimestamp(entry.mtime)
        return [f"{when.year:04d}", f"{when.month:02d}"]
    if by == "size":
        bucket = "small" if entry.size < SMALL else "large" if entry.size >= LARGE else "medium"
        return [labels.get(bucket) or DEFAULT_LABELS[bucket]]
    raise BatchError("UnknownOrganize")


def _key(path):
    """Windows compares names case-insensitively."""
    return unicodedata.normalize("NFC", str(path)).casefold()


def _exists(path, cache=None):
    """Whether a name is taken, compared as Windows does (case-insensitively)
    even on a case-sensitive file system."""
    path = Path(path)
    if os.path.lexists(path):
        return True
    folder = str(path.parent)
    names = cache.get(folder) if cache is not None else None
    if names is None:
        try:
            names = {_key(name) for name in os.listdir(folder)}
        except OSError:
            names = set()
        if cache is not None:
            cache[folder] = names
    return _key(path.name) in names


def _inside(child, parent):
    child, parent = _key(Path(os.path.abspath(child))), _key(Path(os.path.abspath(parent)))
    return child == parent or child.startswith(parent.rstrip("\\/") + os.sep.casefold())


def _resolve(plan, collision):
    """Mark invalid names, unchanged items and collisions among targets and with
    files that will still exist. collision: suffix, skip or stop."""
    if collision not in ("suffix", "skip", "stop"):
        raise BatchError("UnknownCollision")
    inplace = plan["mode"] == "inplace"
    stay = set()
    while True:
        attempt = _resolve_once(plan, collision, inplace, stay)
        # An in-place item that keeps its name (skipped or invalid) still
        # occupies it; resolve again treating it as fixed.
        fixed = {_key(item["source"]) for item in attempt["items"]
                 if inplace and item["status"] in ("invalid", "conflict")}
        if fixed <= stay:
            return attempt
        stay |= fixed


def _resolve_once(plan, collision, inplace, stay):
    plan["blocked"] = False
    for item in plan["items"]:
        item.setdefault("proposed", item["target"])
        item["target"] = item["proposed"]
        for field in ("status", "problem", "renamed"):
            item.pop(field, None)
    moving = {_key(item["source"]) for item in plan["items"]} - stay if inplace else set()
    taken = set(stay)
    listing = {}
    if inplace:
        # Items that keep their exact name occupy it for everyone else.
        for item in plan["items"]:
            if item["target"] == item["source"]:
                taken.add(_key(item["source"]))
    for item in plan["items"]:
        target = Path(item["target"])
        bad = next((problem(part) for part in Path(os.path.relpath(target, plan["base"])).parts if problem(part)), None)
        if bad or len(str(target)) > MAX_PATH:
            item.update(status="invalid", problem=bad or "PathTooLong")
            continue
        if inplace and str(target) == item["source"]:
            item.update(status="unchanged")
            taken.add(_key(target))
            continue

        def busy(path):
            return _key(path) in taken or (_exists(path, listing) and _key(path) not in moving)

        if busy(target):
            if collision == "skip":
                item.update(status="conflict", problem="Exists")
                continue
            if collision == "stop":
                item.update(status="conflict", problem="Exists")
                plan["blocked"] = True
                continue
            stem, ext = (target.stem, target.suffix) if target.suffix else (target.name, "")
            for counter in range(2, 10000):
                candidate = target.with_name(f"{stem} ({counter}){ext}")
                if not busy(candidate) and not problem(candidate.name):
                    target = candidate
                    break
            else:
                item.update(status="conflict", problem="Exists")
                continue
            item["renamed"] = True
        item.update(target=str(target), status="ok")
        taken.add(_key(target))
    counts = {}
    for item in plan["items"]:
        counts[item["status"]] = counts.get(item["status"], 0) + 1
    plan["summary"] = counts
    return plan


def _new_plan(kind, mode, root, destination):
    if mode not in ("copy", "inplace"):
        raise BatchError("UnknownMode")
    root = os.path.abspath(root)
    base = root if mode == "inplace" else os.path.abspath(destination or "")
    if mode == "copy":
        if not destination:
            raise BatchError("DestinationRequired")
        if _inside(base, root) and _key(base) != _key(root):
            raise BatchError("DestinationInsideSource")
    return {"id": uuid.uuid4().hex, "kind": kind, "mode": mode, "root": root, "base": base,
            "blocked": False, "items": [], "created": time.time()}


def rename_plan(entries, root, rules, mode="copy", destination=None, collision="suffix"):
    plan = _new_plan("rename", mode, root, destination)
    for index, entry in enumerate(entries):
        name = new_name(entry, index, rules)
        folder = entry.path.parent if mode == "inplace" else Path(plan["base"], *Path(entry.rel).parent.parts)
        plan["items"].append({"source": str(entry.path), "target": str(folder / name), "size": entry.size})
    return _resolve(plan, collision)


IMAGE_INPUT = {".jpg", ".jpeg", ".png"}
IMAGE_OUTPUT = {"keep": None, "jpeg": ".jpg", "png": ".png"}
DOCUMENT_INPUT = {".docx", ".xlsx", ".pptx"}  # the verified Office-to-PDF adapter pairs


def _convert_plan(kind, entries, root, rules, destination, collision, inputs, extension):
    """Plan converted copies in another folder. The shell produces the files;
    originals are only read. Other files are counted as unsupported."""
    plan = _new_plan(kind, "copy", root, destination)
    plan["unsupported"] = 0
    index = 0
    for entry in entries:
        if entry.ext.casefold() not in inputs:
            plan["unsupported"] += 1
            continue
        stem = new_name(entry, index, dict(rules, keep_extension=False))
        index += 1
        folder = Path(plan["base"], *Path(entry.rel).parent.parts)
        plan["items"].append({"source": str(entry.path), "target": str(folder / (stem + extension(entry))), "size": entry.size})
    return _resolve(plan, collision)


PDF_LIMIT = 200 * 1024 * 1024  # bytes held in memory for one cleaned copy


def pdf_plan(entries, root, rules, options=None, destination=None, collision="suffix"):
    """Cleaned or compressed PDF copies, produced by the runner with pdf_secure."""
    options = {key: bool((options or {}).get(key)) for key in ("compress", "metadata", "attachments", "javascript")}
    if not any(options.values()):
        raise BatchError("NothingToDo")
    plan = _convert_plan("pdfs", entries, root, rules, destination, collision, {".pdf"}, lambda entry: ".pdf")
    plan["transform"] = options
    return plan


TEXT_PAGES = 5000  # pages read for one text copy
TEXT_CHARS = 20 * 1024 * 1024  # characters written for one text copy


def text_options(options):
    return {"page_marks": bool((options or {}).get("page_marks"))}


def text_plan(entries, root, rules, options=None, destination=None, collision="suffix"):
    """Plain-text copies of PDFs (UTF-8, Windows line ends), read in logical
    order so Arabic lines come out as typed. Scanned PDFs without a text layer
    are refused rather than published empty: there is no OCR."""
    plan = _convert_plan("texts", entries, root, rules, destination, collision, {".pdf"}, lambda entry: ".txt")
    plan["extract"] = text_options(options)
    return plan


OCR_INPUT = {".pdf", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp"}


def ocr_options(options):
    import ocr
    return {"languages": ocr.languages((options or {}).get("languages")), "force": bool((options or {}).get("force"))}


def ocr_plan(entries, root, rules, options=None, destination=None, collision="suffix"):
    """Searchable PDF copies of scans and photos, recognized locally (Arabic
    and English). PDF pages that already have text are kept as they are."""
    try:
        options = ocr_options(options)
    except Exception as error:  # noqa: BLE001 - OcrError carries the code
        raise BatchError(str(error)) from None
    plan = _convert_plan("scans", entries, root, rules, destination, collision, OCR_INPUT, lambda entry: ".pdf")
    plan["ocr"] = options
    return plan


def image_plan(entries, root, rules, output="keep", destination=None, collision="suffix"):
    """JPEG and PNG copies, decoded and encoded by the shell."""
    if output not in IMAGE_OUTPUT:
        raise BatchError("UnknownImageFormat")

    def extension(entry):
        return IMAGE_OUTPUT[output] or (".jpg" if entry.ext.casefold() == ".jpeg" else entry.ext.casefold())

    plan = _convert_plan("images", entries, root, rules, destination, collision, IMAGE_INPUT, extension)
    plan["output"] = output
    return plan


def document_plan(entries, root, rules, destination=None, collision="suffix"):
    """PDF copies of DOCX, XLSX and PPTX files through the Office export service."""
    return _convert_plan("documents", entries, root, rules, destination, collision, DOCUMENT_INPUT, lambda entry: ".pdf")


def organize_plan(entries, root, by="type", mode="copy", destination=None, labels=None, collision="suffix"):
    plan = _new_plan("organize", mode, root, destination)
    labels = labels or {}
    for entry in entries:
        target = Path(plan["base"], *organize_folder(entry, by, labels), entry.name)
        plan["items"].append({"source": str(entry.path), "target": str(target), "size": entry.size})
    return _resolve(plan, collision)


def _digest(path, cancel=None):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        while True:
            if cancel is not None and cancel.is_set():
                raise BatchError("Cancelled")
            block = stream.read(CHUNK)
            if not block:
                return digest.hexdigest()
            digest.update(block)


def _same_bytes(first, second, cancel=None):
    with open(first, "rb") as a, open(second, "rb") as b:
        while True:
            if cancel is not None and cancel.is_set():
                raise BatchError("Cancelled")
            left, right = a.read(CHUNK), b.read(CHUNK)
            if left != right:
                return False
            if not left:
                return True


def duplicates(entries, cancel=None, progress=None):
    """Groups of files with identical content: same size, same SHA-256 and a
    byte-for-byte comparison with the group's first file. Nothing is deleted."""
    by_size = {}
    for entry in entries:
        by_size.setdefault(entry.size, []).append(entry)
    candidates = [group for group in by_size.values() if len(group) > 1]
    total = sum(len(group) for group in candidates)
    done, groups = 0, []
    for group in candidates:
        by_hash = {}
        for entry in group:
            try:
                by_hash.setdefault(_digest(entry.path, cancel), []).append(entry)
            except OSError:
                pass
            done += 1
            if progress:
                progress(done, total)
        for digest, same in by_hash.items():
            if len(same) < 2:
                continue
            first, verified = same[0], [same[0]]
            for other in same[1:]:
                try:
                    if _same_bytes(first.path, other.path, cancel):
                        verified.append(other)
                except OSError:
                    pass
            if len(verified) > 1:
                groups.append({"size": first.size, "sha256": digest,
                               "files": [str(entry.path) for entry in sorted(verified, key=lambda e: natural_key(e.rel))]})
    groups.sort(key=lambda group: (-group["size"] * (len(group["files"]) - 1), group["files"][0]))
    return groups


def _publish(source, target):
    """Create-only move within one volume: never replaces an existing file."""
    if os.name == "nt":
        os.rename(source, target)
    else:
        os.link(source, target)
        os.unlink(source)


class Journal:
    """Append-only JSON lines, flushed and synced before the step it records."""

    def __init__(self, folder, plan_id):
        self.folder = Path(folder)
        self.folder.mkdir(parents=True, exist_ok=True)
        self.path = self.folder / f"journal-{plan_id}.jsonl"
        self.stream = open(self.path, "a", encoding="utf-8")

    def write(self, **record):
        self.stream.write(json.dumps(record, ensure_ascii=False) + "\n")
        self.stream.flush()
        os.fsync(self.stream.fileno())

    def close(self):
        self.stream.close()


def _read(path):
    records = []
    with open(path, encoding="utf-8") as stream:
        for line in stream:
            try:
                records.append(json.loads(line))
            except ValueError:
                break  # a torn last line from an interruption
    return records


def _remove_empty(folders):
    for folder in sorted(folders, key=len, reverse=True):
        try:
            os.rmdir(folder)
        except OSError:
            pass


def _rollback(begin, records):
    """Undo an in-place run from its journal, newest step first."""
    items = begin["items"]
    state = {}
    for record in records:
        if "i" in record:
            state[record["i"]] = record["phase"]
    problems = {}
    # Two passes, so swapped names (a->b, b->a) free every original first.
    for index in sorted(state, reverse=True):
        item = items[index]
        if state[index] == "final" and os.path.lexists(item["target"]) and not os.path.lexists(item["temp"]):
            try:
                _publish(item["target"], item["temp"])
            except OSError as error:
                problems[index] = type(error).__name__
    for index in sorted(state, reverse=True):
        item = items[index]
        if index in problems:
            continue
        if os.path.lexists(item["temp"]) and not os.path.lexists(item["source"]):
            try:
                _publish(item["temp"], item["source"])
            except OSError as error:
                problems[index] = type(error).__name__
        elif os.path.lexists(item["temp"]):
            problems[index] = "SourceOccupied"
    problems = [{"source": items[index]["source"], "error": error} for index, error in sorted(problems.items())]
    _remove_empty([record["folder"] for record in records if "folder" in record])
    return problems


def _history(folder):
    kept = sorted(Path(folder).glob("history-*.jsonl"), key=lambda path: path.stat().st_mtime, reverse=True)
    for old in kept[HISTORY:]:
        try:
            old.unlink()
        except OSError:
            pass
    return kept[:HISTORY]


def recover(folder):
    """Finish interrupted runs at start-up: roll back in-place runs and remove
    partial copies. Returns one summary per journal found."""
    results = []
    for path in sorted(Path(folder).glob("journal-*.jsonl")) if Path(folder).is_dir() else []:
        records = _read(path)
        begin = records[0] if records and records[0].get("begin") else None
        outcome = {"journal": path.name, "action": "none", "problems": []}
        if begin and not any(record.get("end") for record in records):
            if begin["mode"] == "inplace":
                outcome.update(action="rolled_back", problems=_rollback(begin, records[1:]))
            else:
                for record in records:
                    if "part" in record and os.path.lexists(record["part"]):
                        try:
                            os.unlink(record["part"])
                        except OSError:
                            pass
                outcome["action"] = "cleaned"
        try:
            path.unlink()
        except OSError:
            pass
        results.append(outcome)
    return results


def undo(folder, plan_id):
    """Reverse a completed in-place rename or organization if every result is
    still where the run left it and every original name is still free."""
    path = Path(folder) / f"history-{plan_id}.jsonl"
    records = _read(path)
    begin = records[0] if records and records[0].get("begin") else None
    if not begin or begin["mode"] != "inplace":
        raise BatchError("NothingToUndo")
    finals = [record["i"] for record in records if record.get("phase") == "final"]
    results = {_key(begin["items"][index]["target"]) for index in finals}
    for index in finals:
        item = begin["items"][index]
        if not _exists(item["target"]) or (_exists(item["source"]) and _key(item["source"]) not in results):
            raise BatchError("ChangedSinceRun")
    problems = _rollback(begin, records[1:])
    if problems:
        raise BatchError("UndoIncomplete")
    path.unlink()
    return len(finals)


class Runner:
    """Runs one plan on a background thread with pause, resume and cancel.
    on_error: stop, skip or retry (copy mode). In-place runs are all or nothing."""

    def __init__(self, plan, journal_folder, on_error="stop", retries=2, hook=None):
        if plan.get("blocked"):
            raise BatchError("PlanBlocked")
        if on_error not in ("stop", "skip", "retry"):
            raise BatchError("UnknownErrorPolicy")
        self.plan, self.folder, self.on_error, self.retries = plan, journal_folder, on_error, retries
        self.hook = hook  # tests: called before each step
        # Image and Office items of a recipe step are produced by the shell.
        self.items = [(index, item) for index, item in enumerate(plan["items"])
                      if item["status"] == "ok" and item.get("action") not in ("image", "office")]
        self.total, self.done = len(self.items), 0
        self.outcomes, self.state, self.error = [], "ready", None
        self.cancel = threading.Event()
        self.running = threading.Event()
        self.running.set()
        self.thread = None
        self.lock = threading.Lock()

    def start(self):
        self.thread = threading.Thread(target=self._run, name="mo-batch", daemon=True)
        self.state = "running"
        self.thread.start()

    def pause(self):
        if self.state == "running":
            self.running.clear()
            self.state = "paused"

    def resume(self):
        if self.state == "paused":
            self.state = "running"
            self.running.set()

    def stop(self):
        self.cancel.set()
        self.running.set()

    def status(self):
        with self.lock:
            return {"state": self.state, "done": self.done, "total": self.total, "error": self.error,
                    "outcomes": list(self.outcomes)}

    def _step(self):
        self.running.wait()
        if self.cancel.is_set():
            raise BatchError("Cancelled")

    def _record(self, item, outcome, error=None):
        with self.lock:
            self.done += 1
            self.outcomes.append({"source": item["source"], "target": item["target"], "outcome": outcome,
                                  "error": error})

    def _run(self):
        journal = Journal(self.folder, self.plan["id"])
        try:
            if self.plan["mode"] == "inplace":
                self._inplace(journal)
            else:
                self._copy(journal)
            journal.write(end=True)
            final = "cancelled" if self.cancel.is_set() else "done"
        except BatchError as error:
            final, self.error = ("cancelled", None) if str(error) == "Cancelled" else ("failed", str(error))
        except OSError as error:
            final, self.error = "failed", "DiskFull" if getattr(error, "errno", None) == 28 else type(error).__name__
        except Exception as error:  # noqa: BLE001 - reported, never left running
            final, self.error = "failed", type(error).__name__
        finally:
            journal.close()
        history = journal.path.with_name(f"history-{self.plan['id']}.jsonl")
        if final == "done" and self.plan["mode"] == "inplace":
            os.replace(journal.path, history)
            _history(self.folder)
        else:
            try:
                journal.path.unlink()
            except OSError:
                pass
        self.state = final

    def _inplace(self, journal):
        items = []
        for index, item in self.items:
            temp = str(Path(item["source"]).with_name(f"{PREFIX}{self.plan['id'][:12]}-{index}.tmp"))
            items.append(dict(item, temp=temp))
        all_items = [dict(item) for item in self.plan["items"]]
        for (index, _), extended in zip(self.items, items):
            all_items[index] = extended
        journal.write(begin=True, mode="inplace", items=all_items)
        records = []

        def note(**record):
            journal.write(**record)
            records.append(record)

        try:
            for index, item in self.items:
                self._step()
                if self.hook:
                    self.hook("temp", item)
                note(i=index, phase="temp")
                _publish(item["source"], all_items[index]["temp"])
            for index, item in self.items:
                self._step()
                if self.hook:
                    self.hook("final", item)
                parent = Path(item["target"]).parent
                missing = []
                while not parent.exists():
                    missing.append(parent)
                    parent = parent.parent
                for folder in reversed(missing):
                    note(folder=str(folder))
                    os.mkdir(folder)
                note(i=index, phase="final")
                _publish(all_items[index]["temp"], item["target"])
                self._record(item, "done")
        except BaseException as error:
            problems = _rollback({"items": all_items}, records)
            with self.lock:
                self.outcomes = [{"source": p["source"], "target": None, "outcome": "rollback-failed",
                                  "error": p["error"]} for p in problems]
                self.done = 0
            journal.write(end=True, rolled_back=True)
            raise error

    def _copy(self, journal):
        journal.write(begin=True, mode="copy", items=[])
        for index, item in self.items:
            attempts = 0
            while True:
                self._step()
                part = str(Path(item["target"]).with_name(f"{PREFIX}{self.plan['id'][:12]}-{index}.part"))
                try:
                    if self.hook:
                        self.hook("copy", item)
                    Path(item["target"]).parent.mkdir(parents=True, exist_ok=True)
                    journal.write(i=index, part=part)
                    if item.get("action") == "clean":
                        self._clean_one(item["source"], part, item["options"])
                    elif item.get("action") == "ocr":
                        self._ocr_one(item["source"], part, item["options"])
                    elif self.plan.get("ocr") is not None:
                        self._ocr_one(item["source"], part, self.plan["ocr"])
                    elif item.get("action") in ("archive_pack", "archive_convert"):
                        self._archive_one(item["source"], part, item["options"], item["action"] == "archive_convert")
                    elif item.get("action") == "text":
                        self._text_one(item["source"], part, item["options"])
                    elif self.plan.get("extract") is not None:
                        self._text_one(item["source"], part, self.plan["extract"])
                    elif self.plan.get("transform"):
                        self._clean_one(item["source"], part, self.plan["transform"])
                    else:
                        self._copy_one(item["source"], part)
                    _publish(part, item["target"])
                    self._record(item, "done")
                    break
                except ItemRefused as refused:
                    self._discard(part)
                    self._record(item, "failed", str(refused))
                    if self.on_error == "stop":
                        raise BatchError("StoppedOnError")
                    break
                except BatchError:
                    self._discard(part)
                    raise
                except OSError as error:
                    self._discard(part)
                    if getattr(error, "errno", None) == 28:
                        raise
                    attempts += 1
                    if self.on_error == "retry" and attempts <= self.retries:
                        time.sleep(0.2 * attempts)
                        continue
                    self._record(item, "failed", "Exists" if isinstance(error, FileExistsError) else type(error).__name__)
                    if self.on_error == "stop":
                        raise BatchError("StoppedOnError")
                    break

    def _copy_one(self, source, part):
        with open(source, "rb") as reader, open(part, "xb") as writer:
            while True:
                self._step()
                block = reader.read(CHUNK)
                if not block:
                    break
                writer.write(block)
            writer.flush()
            os.fsync(writer.fileno())
        info = os.stat(source)
        os.utime(part, ns=(info.st_atime_ns, info.st_mtime_ns))

    def _clean_one(self, source, part, options):
        import pdf_secure  # pikepdf loads only for PDF runs
        info = os.stat(source)
        if info.st_size > PDF_LIMIT:
            raise ItemRefused("PdfTooLarge")
        with open(source, "rb") as reader:
            data = reader.read()
        self._step()
        try:
            result = pdf_secure.clean_copy(data, **options)
        except pdf_secure.CopyRefused as refused:
            raise ItemRefused(str(refused)) from None
        except Exception:  # noqa: BLE001 - a damaged PDF fails this file only
            raise ItemRefused("UnreadablePdf") from None
        with open(part, "xb") as writer:
            writer.write(result)
            writer.flush()
            os.fsync(writer.fileno())
        os.utime(part, ns=(info.st_atime_ns, info.st_mtime_ns))

    def _ocr_one(self, source, part, options):
        import ocr  # the engine starts only for OCR runs
        info = os.stat(source)
        if info.st_size > PDF_LIMIT:
            raise ItemRefused("PdfTooLarge")
        self._step()
        cancelled = self.cancel.is_set
        try:
            if source.casefold().endswith(".pdf"):
                ocr.ocr_pdf(source, part, options["languages"], cancelled=cancelled, force=options.get("force"))
            else:
                ocr.ocr_image(source, part, options["languages"], cancelled=cancelled)
        except ocr.OcrError as error:
            if str(error) == "Cancelled":
                raise BatchError("Cancelled") from None
            if str(error) == "OcrMissing":
                raise BatchError("OcrMissing") from None
            raise ItemRefused(str(error)) from None
        except FileExistsError:
            raise
        except OSError:
            raise
        except Exception:  # noqa: BLE001 - a damaged file fails alone
            raise ItemRefused("UnreadablePdf") from None
        with open(part, "rb+") as written:
            os.fsync(written.fileno())
        os.utime(part, ns=(info.st_atime_ns, info.st_mtime_ns))

    def _archive_one(self, source, part, options, convert):
        """One file into a new archive, or one archive into another format.
        A conversion carries every entry over or refuses the archive: an
        encrypted, damaged or unsafe archive is never converted with parts missing."""
        import archive
        import shutil
        import tempfile
        cancelled = self.cancel.is_set
        kind, level = options["kind"], options["level"]
        work = None
        try:
            if not convert:
                archive.create(part, [{"source": source}], kind, level, cancelled=cancelled)
                return
            listing = archive.describe(source, cancelled=cancelled)
            if listing["encrypted"]:
                raise ItemRefused("Encrypted")
            if not any(e["kind"] == "file" for e in listing["entries"]):
                raise ItemRefused("EmptyArchive")
            work = Path(tempfile.mkdtemp(prefix=".mo-convert-", dir=Path(part).parent))
            done = archive.extract(source, work, cancelled=cancelled)
            if done["skipped"]:
                raise ItemRefused("UnsafeEntries")  # names or links that would be lost
            top = sorted(Path(done["folder"]).iterdir(), key=lambda p: p.name)
            archive.create(part, [{"source": str(p)} for p in top], kind, level, cancelled=cancelled)
        except archive.ArchiveError as error:
            code = str(error)
            if code == "Cancelled":
                raise BatchError("Cancelled") from None
            if code == "NoSpace":
                raise OSError(28, "No space left on device") from None
            if code in ("PasswordNeeded", "WrongPassword", "EncryptionUnsupported"):
                raise ItemRefused("Encrypted") from None
            if code in ("NotAnArchive", "Damaged", "NotFound"):
                raise ItemRefused("UnreadableArchive") from None
            raise ItemRefused(code) from None
        finally:
            if work is not None:
                shutil.rmtree(work, ignore_errors=True)

    def _text_one(self, source, part, options):
        import pypdfium2 as pdfium  # loads only for text runs
        import pdf_view
        info = os.stat(source)
        if info.st_size > PDF_LIMIT:
            raise ItemRefused("PdfTooLarge")
        try:
            document = pdfium.PdfDocument(source)
        except pdfium.PdfiumError as error:
            raise ItemRefused("PasswordProtected" if "password" in str(error).casefold() else "UnreadablePdf") from None
        found = written = 0
        try:
            permissions = pdfium.raw.FPDF_GetDocPermissions(document.raw)
            if not permissions & 0x10:
                raise ItemRefused("CopyingNotAllowed")  # the author forbade text extraction
            if len(document) > TEXT_PAGES:
                raise ItemRefused("TooManyPages")
            with open(part, "x", encoding="utf-8-sig", newline="\r\n") as writer:
                for index in range(len(document)):
                    self._step()
                    page = document[index]
                    try:
                        try:
                            text = pdf_view.read_text(page)
                        except ValueError:  # a very long page keeps PDFium's order
                            handle = page.get_textpage()
                            try:
                                text = handle.get_text_range()
                            finally:
                                handle.close()
                    finally:
                        page.close()
                    text = "\n".join(line.rstrip() for line in text.replace("\r\n", "\n").replace("\r", "\n").split("\n")).strip()
                    found += bool(text)
                    chunk = ("" if index == 0 else "\n\n") + \
                        (f"--- {index + 1} ---\n" if options.get("page_marks") else "") + text
                    written += len(chunk)
                    if written > TEXT_CHARS:
                        raise ItemRefused("TextTooLarge")
                    writer.write(chunk)
                writer.write("\n")
                writer.flush()
                os.fsync(writer.fileno())
        except ItemRefused:
            raise
        except OSError:
            raise
        except Exception:  # noqa: BLE001 - a damaged page fails this file only
            raise ItemRefused("UnreadablePdf") from None
        finally:
            document.close()
        if not found:
            raise ItemRefused("NoTextInPdf")
        os.utime(part, ns=(info.st_atime_ns, info.st_mtime_ns))

    @staticmethod
    def _discard(part):
        try:
            os.unlink(part)
        except OSError:
            pass
