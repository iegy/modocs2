"""Mo Automation recipes: validation, typed preflight and the rule-based
Arabic/English assistant. Deterministic and offline. The assistant only maps
the listed phrases to steps; anything else is answered with a question or an
explicit refusal, never guessed.

A recipe is plain data:
    {"name": str, "steps": [{"op": str, "params": {...}, "when": {...}?}, ...],
     "include": [...], "exclude": [...], "recursive": bool, "on_error": "stop|skip|retry",
     "collision": "suffix|skip|stop"}
Each step reads the files the previous step produced (originals for the first
step) and passes through, unchanged, the files its "when" rule does not match.
"""
import json
import os
import re
import shutil
import time
import unicodedata
import uuid
from pathlib import Path

MAX_STEPS = 12
MAX_TEXT = 2000

TYPES = {
    "image": {".jpg", ".jpeg", ".png"},
    "office": {".docx", ".xlsx", ".pptx"},
    "pdf": {".pdf"},
    "archive": {".zip", ".7z", ".rar", ".tar", ".gz", ".tgz"},
}
ARCHIVE_EXTENSIONS = {"zip": ".zip", "7z": ".7z", "tar.gz": ".tar.gz"}
ARCHIVE_PARAMS = {"kind": (tuple(ARCHIVE_EXTENSIONS), "zip"), "level": (int, 6, 0, 9)}

# op: (accepted file types or None for any, {input type: output type}, parameter schema)
OPERATIONS = {
    "rename": (None, {}, {
        "template": (str, "{name}"), "prefix": (str, ""), "suffix": (str, ""), "find": (str, ""), "replace": (str, ""),
        "case": (("keep", "lower", "upper"), "keep"), "start": (int, 1, 0, 999999), "step": (int, 1, 1, 1000),
        "pad": (int, 0, 0, 8), "digits": (("western", "arabic", "latin", "arabic-letters"), "western")}),
    "organize": (None, {}, {"by": (("type", "date", "size"), "type")}),
    "images": ({"image"}, {}, {
        "max_width": (int, 0, 0, 20000), "max_height": (int, 0, 0, 20000), "format": (("keep", "jpeg", "png"), "keep"),
        "quality": (int, 85, 1, 100), "watermark": (str, ""), "position": (("end", "start", "center"), "end"),
        "opacity": (int, 40, 10, 100)}),
    "office_pdf": ({"office"}, {"office": "pdf"}, {}),
    "pdf_clean": ({"pdf"}, {}, {"metadata": (bool, False), "attachments": (bool, False), "javascript": (bool, False),
                               "compress": (bool, False)}),
    "pdf_text": ({"pdf"}, {"pdf": "other"}, {"page_marks": (bool, False)}),
    "ocr": ({"image", "pdf"}, {"image": "pdf"}, {"languages": (("ara+eng", "ara", "eng"), "ara+eng"),
                                                  "force": (bool, False)}),
    "archive_pack": ({"image", "office", "pdf", "other"}, {"image": "archive", "office": "archive", "pdf": "archive",
                                                           "other": "archive"}, ARCHIVE_PARAMS),
    "archive_convert": ({"archive"}, {}, ARCHIVE_PARAMS),
}
WHEN = {"type": (("image", "office", "pdf", "archive", "other"), None), "larger_than_kb": (int, None, 0, 10 ** 9),
        "name_contains": (str, None), "negate": (bool, False)}


class RecipeError(ValueError):
    """Stable code; the shell shows its localized text."""


def file_type(name):
    ext = ("." + name.rsplit(".", 1)[-1]).casefold() if "." in name else ""
    for kind, extensions in TYPES.items():
        if ext in extensions:
            return kind
    return "other"


def _value(schema, value):
    kind, default = schema[0], schema[1]
    if value is None:
        return default
    if isinstance(kind, tuple):
        if value not in kind:
            raise RecipeError("BadParameter")
        return value
    if kind is bool:
        if not isinstance(value, bool):
            raise RecipeError("BadParameter")
        return value
    if kind is int:
        if isinstance(value, bool) or not isinstance(value, int) or not schema[2] <= value <= schema[3]:
            raise RecipeError("BadParameter")
        return value
    if not isinstance(value, str) or len(value) > 200:
        raise RecipeError("BadParameter")
    return value


def _fields(schemas, given):
    if not isinstance(given, dict) or set(given) - set(schemas):
        raise RecipeError("BadParameter")
    return {key: _value(schema, given.get(key)) for key, schema in schemas.items()}


def validate(recipe):
    """A normalized copy of the recipe, or RecipeError."""
    if not isinstance(recipe, dict):
        raise RecipeError("BadRecipe")
    steps = recipe.get("steps")
    if not isinstance(steps, list) or not steps:
        raise RecipeError("NoSteps")
    if len(steps) > MAX_STEPS:
        raise RecipeError("TooManySteps")
    normalized = []
    for step in steps:
        if not isinstance(step, dict) or step.get("op") not in OPERATIONS:
            raise RecipeError("UnknownOperation")
        entry = {"op": step["op"], "params": _fields(OPERATIONS[step["op"]][2], step.get("params") or {})}
        if step.get("when"):
            when = {k: v for k, v in _fields(WHEN, step["when"]).items() if v is not None}
            if set(when) <= {"negate"}:
                raise RecipeError("BadParameter")
            entry["when"] = when
        normalized.append(entry)
    name = recipe.get("name") or ""
    if not isinstance(name, str) or len(name) > 120:
        raise RecipeError("BadRecipe")
    choose = {"on_error": ("stop", "skip", "retry"), "collision": ("suffix", "skip", "stop")}
    result = {"name": name.strip(), "steps": normalized, "recursive": bool(recipe.get("recursive", False))}
    for key, allowed in choose.items():
        value = recipe.get(key, allowed[0])
        if value not in allowed:
            raise RecipeError("BadParameter")
        result[key] = value
    for key in ("include", "exclude"):
        patterns = recipe.get(key) or []
        if not isinstance(patterns, list) or len(patterns) > 50 or not all(isinstance(p, str) and len(p) < 200 for p in patterns):
            raise RecipeError("BadParameter")
        result[key] = patterns
    for key in ("source", "destination"):
        value = recipe.get(key) or ""
        if not isinstance(value, str) or len(value) > 1000:
            raise RecipeError("BadParameter")
        result[key] = value.strip()
    result["watch"] = bool(recipe.get("watch", False))
    schedule = recipe.get("schedule")
    if schedule:
        if not isinstance(schedule, dict) or schedule.get("every") not in ("day", "week") or \
                not re.fullmatch(r"(?:[01]\d|2[0-3]):[0-5]\d", str(schedule.get("time", ""))) or \
                (schedule["every"] == "week" and schedule.get("day") not in DAYS):
            raise RecipeError("BadSchedule")
        schedule = {"every": schedule["every"], "time": schedule["time"], "day": schedule.get("day", "MON")}
    result["schedule"] = schedule or None
    if result["watch"] or result["schedule"]:
        check_folders(result["source"], result["destination"])
    return result


DAYS = ("MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN")


def _folder_key(path):
    return unicodedata.normalize("NFC", os.path.normpath(os.path.abspath(path))).casefold().rstrip("\\/") + os.sep


def check_folders(source, destination):
    """Unattended runs need both folders, and neither may contain the other,
    so results can never be picked up again as new input."""
    if not source or not destination or not os.path.isabs(source) or not os.path.isabs(destination):
        raise RecipeError("FoldersRequired")
    a, b = _folder_key(source), _folder_key(destination)
    if a.startswith(b) or b.startswith(a):
        raise RecipeError("FoldersOverlap")


def matches(when, name, size):
    """Whether a step's rule selects this file (no rule selects every file)."""
    if not when:
        return True
    hit = True
    if "type" in when:
        hit = hit and file_type(name) == when["type"]
    if "larger_than_kb" in when:
        hit = hit and size > when["larger_than_kb"] * 1024
    if "name_contains" in when:
        hit = hit and when["name_contains"].casefold() in name.casefold()
    return hit != when.get("negate", False)


def preflight(recipe, types):
    """Follow the file types through the steps. types: the set of input types
    found in the source folder. Returns one diagnosis per step:
    {"step": i, "works_on": [...], "idle": bool}."""
    recipe = validate(recipe)
    present = set(types)
    report = []
    for index, step in enumerate(recipe["steps"]):
        accepts, changes, _ = OPERATIONS[step["op"]]
        when = step.get("when") or {}
        selected = present if accepts is None else present & accepts
        if "type" in when and not when.get("negate"):
            selected = selected & {when["type"]}
        elif "type" in when:
            selected = selected - {when["type"]}
        report.append({"step": index, "op": step["op"], "works_on": sorted(selected), "idle": not selected})
        for source, target in changes.items():
            if source in selected:
                present = (present - {source}) | {target} if not when else present | {target}
    return report


# ---------------------------------------------------------------- assistant

ARABIC_DIGITS = str.maketrans("٠١٢٣٤٥٦٧٨٩۰۱۲۳۴۵۶۷۸۹", "01234567890123456789")
TASHKEEL = re.compile("[ً-ْـ]")


def normalize(text):
    text = unicodedata.normalize("NFKC", text).translate(ARABIC_DIGITS)
    text = TASHKEEL.sub("", text)
    text = re.sub("[إأآٱ]", "ا", text).replace("ى", "ي").replace("ة", "ه")
    return text.casefold()


SPLIT = re.compile(r"\s*(?:,|،|;|؛|\bthen\b|\band then\b|\bafter that\b|ثم|وبعدين|بعد كده|بعدها)\s*")
QUOTED = re.compile(r"[\"'“”«»](.+?)[\"'“”«»]")

# Each intent: (op, words that must appear (any one of each group)). Words are
# normalized as above. The list doubles as the documented supported phrases.
INTENTS = [
    ("office_pdf", [("pdf", "بي دي اف"), ("word", "excel", "powerpoint", "office", "document", "documents", "docx", "xlsx", "pptx", "وورد", "الوورد",
                                          "ورد", "اكسل", "الاكسل", "اكسيل", "باوربوينت", "الباوربوينت", "اوفيس",
                                          "مستند", "مستندات", "المستندات")]),
    ("ocr", [("ocr", "searchable", "recognize text", "scanned", "scans", "قابل للبحث", "قابله للبحث", "قابلة للبحث",
              "التعرف الضوئي", "تعرف ضوئي", "او سي ار", "الممسوحه", "ممسوحه", "الاسكانر", "سكانر")]),
    ("pdf_text", [("text", "txt", "نص", "النص", "نصوص", "النصوص", "الكلام"),
                   ("extract", "pull", "get", "export", "to text", "to txt", "استخرج", "استخراج", "طلع", "اسحب", "حول", "تحويل")]),
    ("pdf_clean", [("metadata", "author", "properties", "attachment", "script", "javascript", "بيانات وصفيه",
                    "البيانات الوصفيه", "المولف", "مولف", "خصائص", "مرفقات", "سكربت", "سكريبت")]),
    ("pdf_compress", [("compress", "smaller pdf", "shrink", "اضغط", "ضغط", "صغر حجم", "تصغير حجم")]),
    ("watermark", [("watermark", "علامه مائيه", "ووترمارك")]),
    ("resize", [("resize", "scale", "max width", "صغر", "تصغير", "مقاس", "المقاس")]),
    ("image_format", [("to jpg", "to jpeg", "to png", "الي jpg", "الي jpeg", "الي png", "ل jpg", "ل png", "لـ jpg", "لـ png")]),
    ("number", [("number", "numbers", "numbered", "numbering", "رقم", "ترقيم", "ارقام")]),
    ("rename", [("rename", "prefix", "suffix", "اعد تسميه", "اعاده تسميه", "سمي", "غير اسم", "غير الاسم", "بادئه", "لاحقه")]),
    ("organize", [("organize", "organise", "sort into folders", "group by", "نظم", "تنظيم", "رتب في مجلدات", "قسم")]),
]
UNSUPPORTED = ["delete", "remove files", "erase", "email", "send", "upload", "share", "print", "translate",
               "احذف الملفات", "امسح الملفات", "حذف الملفات", "ابعت", "ارسل", "ارفع", "شارك", "اطبع", "ترجم"]
DUPLICATES = ["duplicate", "duplicates", "مكرر", "مكرره", "متكرر", "متكرره"]


ARABIC_PREFIX = "(?:[وفبلك]?(?:ال)?|لل)?"


def _where(text, words):
    """Position of the first whole-word match, or None. Arabic words may carry
    the usual attached prefixes (و ف ب ل ك and the article), so "بالأرقام"
    matches "ارقام"."""
    found = None
    for word in words:
        prefix = ARABIC_PREFIX if "\u0600" <= word[0] <= "\u06ff" else ""
        match = re.search(r"(?<!\w)" + prefix + re.escape(word) + r"(?!\w)", text)
        if match and (found is None or match.start() < found):
            found = match.start()
    return found


def _has(text, words):
    return _where(text, words) is not None


def _size(text):
    found = re.findall(r"(\d{2,5})\s*(?:px|pixel|بكسل|بيكسل)?", text)
    return int(found[0]) if found else None


def assist(text):
    """Map a request to recipe steps. Returns {"steps", "questions",
    "unsupported", "notes"}; the caller shows questions and refusals and never
    runs an incomplete recipe."""
    if not isinstance(text, str) or not text.strip() or len(text) > MAX_TEXT:
        return {"steps": [], "questions": ["EmptyRequest"], "unsupported": [], "notes": []}
    quotes = QUOTED.findall(text)
    plain = normalize(QUOTED.sub(" \u0001 ", text))
    steps, questions, unsupported, notes = [], [], [], []
    pdf_step = None

    def pdf_options():
        nonlocal pdf_step
        if pdf_step is None:
            pdf_step = {"op": "pdf_clean", "params": {}}
            steps.append(pdf_step)
        return pdf_step["params"]

    image_step = None

    def image_options():
        nonlocal image_step
        if image_step is None:
            image_step = {"op": "images", "params": {}}
            steps.append(image_step)
        return image_step["params"]

    for part in (p for p in SPLIT.split(plain) if p.strip()):
        if _has(part, DUPLICATES):
            notes.append("DuplicatesSeparately")
            continue
        ocr_step = next((step for step in steps if step["op"] == "ocr"), None)
        language = "ara" if _has(part, ("arabic only", "عربي فقط", "بالعربي بس", "عربي بس")) else \
            "eng" if _has(part, ("english only", "انجليزي فقط", "انجليزي بس")) else None
        if ocr_step is not None and language and not any(all(_has(part, g) for g in groups) for _, groups in INTENTS):
            ocr_step["params"]["languages"] = language  # "…, Arabic only" refines the OCR step
            continue
        if _has(part, UNSUPPORTED):
            unsupported.append(part.strip())
            continue
        # Steps follow the order the request mentions them in.
        found = sorted((op for op, groups in INTENTS if all(_has(part, group) for group in groups)),
                       key=lambda op: min(_where(part, group) for group in dict(INTENTS)[op]))
        if "pdf_compress" in found and "resize" in found:
            # "صغر حجم" shrinks files; a pixel size means resizing images.
            found.remove("resize" if _size(part) is None or "pdf" in part else "pdf_compress")
        page_marks = False
        if "pdf_text" in found:
            # "convert PDFs to text" is extraction, not Office conversion, and
            # "with page numbers" marks pages instead of renaming files.
            page_marks = _has(part, ("page numbers", "page marks", "ارقام الصفحات", "رقم الصفحه", "ارقام الصفح"))
            found = [f for f in found if f not in ("office_pdf", "pdf_compress") and not (page_marks and f == "number")]
        understood = bool(found)
        if "office_pdf" in found:
            steps.append({"op": "office_pdf", "params": {}})
            found = [f for f in found if f not in ("office_pdf", "pdf_compress", "resize")]
        if not understood and _has(part, ("convert", "حول", "تحويل")):
            questions.append("ConvertWhat")
            continue
        for op in found:
            if op == "ocr":
                if not any(step["op"] == "ocr" for step in steps):
                    params = {}
                    if _has(part, ("arabic only", "عربي فقط", "بالعربي بس", "عربي بس")):
                        params["languages"] = "ara"
                    elif _has(part, ("english only", "انجليزي فقط", "انجليزي بس")):
                        params["languages"] = "eng"
                    steps.append({"op": "ocr", "params": params})
            elif op == "pdf_text":
                if not any(step["op"] == "pdf_text" for step in steps):
                    steps.append({"op": "pdf_text", "params": {"page_marks": True} if page_marks else {}})
            elif op == "pdf_clean":
                options = pdf_options()
                if _has(part, ("attachment", "مرفقات")):
                    options["attachments"] = True
                if _has(part, ("script", "javascript", "سكربت", "سكريبت")):
                    options["javascript"] = True
                if _has(part, ("metadata", "author", "properties", "بيانات وصفيه", "البيانات الوصفيه", "المولف", "مولف", "خصائص")):
                    options["metadata"] = True
            elif op == "pdf_compress":
                if _has(part, ("image", "images", "photo", "photos", "صوره", "صور", "الصور")):
                    notes.append("ImagesUseQuality")
                    image_options()["quality"] = 75
                else:
                    pdf_options()["compress"] = True
            elif op == "watermark":
                if "\u0001" not in part or not quotes:
                    questions.append("WatermarkText")
                else:
                    image_options()["watermark"] = quotes.pop(0)[:200]
            elif op == "resize":
                size = _size(part)
                if size is None:
                    questions.append("ResizeTo")
                elif not 16 <= size <= 20000:
                    questions.append("ResizeTo")
                else:
                    options = image_options()
                    options["max_width"] = options["max_height"] = size
            elif op == "image_format":
                image_options()["format"] = "png" if "png" in part else "jpeg"
            elif op in ("number", "rename"):
                if any(s["op"] == "rename" for s in steps):
                    continue
                params = {}
                start = re.search(r"(?:from|starting at|من|يبدا من|بداية من)\s*(\d{1,6})", part)
                if op == "number" or start:
                    digits = start.group(1) if start else "1"
                    params.update(template="{name} {n}", start=int(digits), pad=len(digits) if digits.startswith("0") else 0)
                    if _has(part, ("arabic", "arabic-indic", "عربي", "عربيه", "هندي", "هنديه")):
                        params["digits"] = "arabic"
                if "\u0001" in part and quotes:
                    name = quotes.pop(0)[:200]
                    params["template"] = name + (" {n}" if "start" in params else "")
                elif op == "rename" and "start" not in params:
                    questions.append("RenameTo")
                    continue
                steps.append({"op": "rename", "params": params})
            elif op == "organize":
                by = "date" if _has(part, ("date", "month", "year", "التاريخ", "تاريخ", "الشهر", "السنه")) else \
                    "size" if _has(part, ("size", "الحجم", "حجم")) else "type"
                steps.append({"op": "organize", "params": {"by": by}})
        if not understood:
            questions.append("NotUnderstood")
    if steps:
        try:
            validate({"steps": steps})
        except RecipeError:
            return {"steps": [], "questions": ["NotUnderstood"], "unsupported": unsupported, "notes": notes}
    return {"steps": steps, "questions": list(dict.fromkeys(questions)), "unsupported": unsupported, "notes": notes}


# ------------------------------------------------------------- step plans

EXTERNAL = ("image", "office")  # produced by the shell, not the worker


def archive_stem(name):
    """The name without its archive suffix, so x.tar.gz becomes x."""
    for suffix in (".tar.gz", ".tgz", ".zip", ".7z", ".rar", ".tar", ".gz"):
        if name.lower().endswith(suffix) and len(name) > len(suffix):
            return name[:-len(suffix)]
    return name


def rename_rules(params):
    return {"template": params["template"], "prefix": params["prefix"], "suffix": params["suffix"],
            "find": params["find"], "replace": params["replace"], "case": params["case"],
            "numbering": {"start": params["start"], "step": params["step"], "pad": params["pad"],
                          "digits": params["digits"]}}


def step_plan(entries, root, step, destination, collision="suffix", labels=None):
    """One step of a recipe as a copy plan into destination. Files the step
    selects get the step's action; every other file is copied unchanged, so
    the next step (or the final folder) still receives it. Each item carries
    an action: copy, clean (PDF, worker), image or office (shell)."""
    import batch_engine as be
    step = validate({"steps": [step]})["steps"][0]
    op, params, when = step["op"], step["params"], step.get("when")
    accepts = OPERATIONS[op][0]
    plan = be._new_plan("step", "copy", root, destination)
    plan["op"] = op
    index = 0
    for entry in entries:
        folder = Path(plan["base"], *Path(entry.rel).parent.parts)
        chosen = matches(when, entry.name, entry.size) and (accepts is None or file_type(entry.name) in accepts)
        item = {"source": str(entry.path), "target": str(folder / entry.name), "size": entry.size, "action": "copy"}
        if chosen and op == "rename":
            item["target"] = str(folder / be.new_name(entry, index, rename_rules(params)))
        elif chosen and op == "organize":
            item["target"] = str(Path(plan["base"], *be.organize_folder(entry, params["by"], labels or {}), entry.name))
        elif chosen and op == "images":
            output = params["format"]
            ext = be.IMAGE_OUTPUT[output] or (".jpg" if entry.ext.casefold() == ".jpeg" else entry.ext.casefold())
            item.update(target=str(folder / (entry.stem + ext)), action="image", options=dict(params))
        elif chosen and op == "office_pdf":
            item.update(target=str(folder / (entry.stem + ".pdf")), action="office")
        elif chosen and op == "ocr":
            item.update(target=str(folder / (entry.stem + ".pdf")), action="ocr",
                        options={"languages": params["languages"], "force": params["force"]})
        elif chosen and op == "pdf_text":
            item.update(target=str(folder / (entry.stem + ".txt")), action="text",
                        options={"page_marks": params["page_marks"]})
        elif chosen and op in ("archive_pack", "archive_convert"):
            extension = ARCHIVE_EXTENSIONS[params["kind"]]
            name = entry.name if op == "archive_pack" else archive_stem(entry.name)
            item.update(target=str(folder / (name + extension)), action=op,
                        options={"kind": params["kind"], "level": params["level"]})
        elif chosen and op == "pdf_clean":
            options = {key: params[key] for key in ("compress", "metadata", "attachments", "javascript")}
            if any(options.values()):
                item.update(action="clean", options=options)
        if chosen:
            index += 1
        item["chosen"] = chosen
        plan["items"].append(item)
    plan["selected"] = index
    return be._resolve(plan, collision)


# ---------------------------------------------------------------- storage

MAX_RECIPES = 200
HISTORY_KEEP = 200


def _store(folder):
    path = Path(folder)
    path.mkdir(parents=True, exist_ok=True)
    return path


def _write_json(path, data):
    temp = path.with_name(path.name + ".tmp")
    temp.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")
    os.replace(temp, path)


def load_all(folder):
    """Saved recipes, favorites first then by name. Damaged files are listed
    as unreadable instead of failing the whole list."""
    found = []
    for path in sorted(_store(folder).glob("recipe-*.json")):
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
            clean = validate(data)
            clean.update(id=path.stem[len("recipe-"):], favorite=bool(data.get("favorite")),
                         updated=path.stat().st_mtime)
            found.append(clean)
        except (ValueError, OSError):
            found.append({"id": path.stem[len("recipe-"):], "name": path.name, "broken": True})
    found.sort(key=lambda r: (not r.get("favorite"), r.get("name", "").casefold()))
    return found


def save(folder, recipe, recipe_id=None):
    clean = validate(recipe)
    if not clean["name"]:
        raise RecipeError("NameRequired")
    store = _store(folder)
    if recipe_id is None:
        if len(list(store.glob("recipe-*.json"))) >= MAX_RECIPES:
            raise RecipeError("TooManyRecipes")
        recipe_id = uuid.uuid4().hex[:12]
    elif not re.fullmatch(r"[0-9a-f]{12}", recipe_id or ""):
        raise RecipeError("BadRecipe")
    clean["favorite"] = bool(recipe.get("favorite"))
    _write_json(store / f"recipe-{recipe_id}.json", clean)
    return recipe_id


def delete(folder, recipe_id):
    if not re.fullmatch(r"[0-9a-f]{12}", recipe_id or ""):
        raise RecipeError("BadRecipe")
    try:
        (Path(folder) / f"recipe-{recipe_id}.json").unlink()
    except FileNotFoundError:
        raise RecipeError("NotFound") from None
    try:
        (Path(folder) / f"seen-{recipe_id}.json").unlink()
    except FileNotFoundError:
        pass


def record_run(folder, entry):
    """Append one run summary to the history, keeping the newest entries."""
    path = _store(folder) / "history.jsonl"
    lines = path.read_text(encoding="utf-8").splitlines() if path.exists() else []
    lines.append(json.dumps(dict(entry, time=time.time()), ensure_ascii=False))
    path.write_text("\n".join(lines[-HISTORY_KEEP:]) + "\n", encoding="utf-8")


def history(folder):
    path = Path(folder) / "history.jsonl"
    runs = []
    for line in path.read_text(encoding="utf-8").splitlines() if path.exists() else []:
        try:
            runs.append(json.loads(line))
        except ValueError:
            continue
    return list(reversed(runs))


def clean_stages(folder, keep=()):
    """Remove staging folders left by interrupted runs."""
    root = Path(folder)
    removed = 0
    for stage in root.glob("stage-*") if root.is_dir() else []:
        if stage.name in keep:
            continue
        shutil.rmtree(stage, ignore_errors=True)
        removed += 1
    return removed


# ------------------------------------------------- unattended runs (ledger)

TRANSIENT = re.compile(r"^(?:~\$|\.mo-batch-|\.~lock\.)|\.(?:tmp|part|crdownload|partial|download)$", re.IGNORECASE)
SETTLE = 3.0  # seconds a file must be unchanged before an unattended run takes it


def _ledger(folder, recipe_id):
    if not re.fullmatch(r"[0-9a-f]{12}", recipe_id or ""):
        raise RecipeError("BadRecipe")
    return Path(folder) / f"seen-{recipe_id}.json"


def _seen(folder, recipe_id):
    path = _ledger(folder, recipe_id)
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def _fingerprint(entry):
    return [entry.size, int(entry.mtime)]


def pending(folder, recipe_id, entries, now=None):
    """Files an unattended run should take: not processed before by this
    recipe (same relative path, size and time), not a temporary or partial
    download, and unchanged for a few seconds. Returns (ready, waiting)."""
    seen = _seen(folder, recipe_id)
    now = time.time() if now is None else now
    ready, waiting = [], 0
    for entry in entries:
        if TRANSIENT.search(entry.name) or seen.get(_key(entry.rel)) == _fingerprint(entry):
            continue
        if now - entry.mtime < SETTLE:
            waiting += 1
            continue
        ready.append(entry)
    return ready, waiting


def mark_seen(folder, recipe_id, entries, replace=False):
    """Record files as processed (or, with replace, as the starting point when
    watching is turned on, so only files added later are taken)."""
    seen = {} if replace else _seen(folder, recipe_id)
    for entry in entries:
        seen[_key(entry.rel)] = _fingerprint(entry)
    _store(folder)
    _write_json(_ledger(folder, recipe_id), seen)
    return len(seen)


def _key(rel):
    return unicodedata.normalize("NFC", str(rel).replace("\\", "/")).casefold()


# ------------------------------------------------------ sharing as a file

FILE_FORMAT = "modocs-recipe"


def export_file(path, recipe):
    """Write a recipe to a file to share. Folders and automatic runs stay on
    this computer; the file holds only the steps and options."""
    clean = validate(recipe)
    for key in ("source", "destination"):
        clean[key] = ""
    clean.update(watch=False, schedule=None)
    data = json.dumps({"format": FILE_FORMAT, "version": 1, "recipe": clean}, ensure_ascii=False, indent=1)
    target = Path(path)
    temp = target.with_name(target.name + ".mo-part")
    temp.write_text(data, encoding="utf-8")
    os.replace(temp, target)


def import_file(path):
    """Read a shared recipe. It is validated like any other and never arrives
    with folders or automatic runs turned on."""
    target = Path(path)
    if target.stat().st_size > 1 << 20:
        raise RecipeError("BadRecipe")
    try:
        data = json.loads(target.read_text(encoding="utf-8-sig"))
    except ValueError:
        raise RecipeError("BadRecipe") from None
    if not isinstance(data, dict) or data.get("format") != FILE_FORMAT or data.get("version") != 1:
        raise RecipeError("BadRecipe")
    recipe = dict(data.get("recipe") or {}, source="", destination="", watch=False, schedule=None)
    return validate(recipe)
