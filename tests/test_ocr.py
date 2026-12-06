import json
import os
import re
import shutil
import sys
import tempfile
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src" / "windows" / "shell"))
sys.path.append(str(ROOT / "src" / "foundation"))
sys.path.append(str(ROOT / "src" / "windows" / "office"))

import batch_engine as be  # noqa: E402
import ocr  # noqa: E402
import recipe as r  # noqa: E402

FIXTURES = ROOT / "tests" / "fixtures" / "ocr"
TRUTH = (FIXTURES / "truth.txt").read_text(encoding="utf-8").splitlines()

try:
    import pikepdf  # noqa: F401
    import pypdfium2 as pdfium
    ocr.engine()
    READY = True
except Exception:  # noqa: BLE001 - no engine or PDF libraries here
    READY = False


def distance(a, b):
    previous = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        current = [i]
        for j, cb in enumerate(b, 1):
            current.append(min(previous[j] + 1, current[j - 1] + 1, previous[j - 1] + (ca != cb)))
        previous = current
    return previous[-1]


def lines(text):
    text = re.sub("[‎‏‪-‮]", "", text)
    return [" ".join(line.split()) for line in text.splitlines() if line.strip()]


def error_rate(found):
    """Character error rate against the ground truth, line by line: each truth
    line is compared with the closest recognized line, so reading order of
    unrelated lines does not count as an error."""
    got = lines(found)
    errors = sum(min([distance(line, other) for other in got] + [len(line)]) for line in TRUTH)
    return errors / sum(len(line) for line in TRUTH)


def words(text):
    return set(re.sub("[‎‏‪-‮]", "", text).split())


def page_text(path):
    import pdf_view
    document = pdfium.PdfDocument(str(path))
    try:
        found = []
        for index in range(len(document)):
            page = document[index]
            try:
                found.append(pdf_view.read_text(page))
            finally:
                page.close()
        return "\n".join(found)
    finally:
        document.close()


class Options(unittest.TestCase):
    def test_languages(self):
        self.assertEqual(ocr.languages(None), "ara+eng")
        self.assertEqual(ocr.languages("eng+ara"), "ara+eng")
        for bad in ("fra", "ara+ara", "", "ara;rm"):
            with self.assertRaises(ocr.OcrError):
                ocr.languages(bad or "+")

    def test_missing_engine_is_reported(self):
        saved = os.environ.get("MODOCS_TESSERACT")
        os.environ["MODOCS_TESSERACT"] = str(Path(tempfile.gettempdir(), "no-such-tesseract.exe"))
        try:
            with self.assertRaises(ocr.OcrError) as raised:
                ocr.engine()
            self.assertEqual(str(raised.exception), "OcrMissing")
        finally:
            if saved is None:
                del os.environ["MODOCS_TESSERACT"]
            else:
                os.environ["MODOCS_TESSERACT"] = saved

    def test_assistant_and_recipe_step(self):
        self.assertEqual([s["op"] for s in r.assist("اجعل الملفات الممسوحة قابلة للبحث ثم استخرج النص")["steps"]],
                         ["ocr", "pdf_text"])
        self.assertEqual(r.assist("OCR the images, Arabic only")["steps"], [{"op": "ocr", "params": {"languages": "ara"}}])
        report = r.preflight({"steps": [{"op": "ocr"}, {"op": "pdf_clean", "params": {"metadata": True}}]}, {"image"})
        self.assertEqual([step["idle"] for step in report], [False, False], "OCR turns images into PDFs")


@unittest.skipUnless(READY, "Tesseract with Arabic and English data, pikepdf and pypdfium2 are needed")
class Recognition(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.out = Path(self.tmp.name)

    def tearDown(self):
        self.tmp.cleanup()

    def test_scanned_pdfs_get_a_text_layer_over_unchanged_pages(self):
        for name in ("scan.pdf", "scan-rotated.pdf"):
            source = FIXTURES / name
            before = source.read_bytes()
            target = self.out / name
            report = ocr.ocr_pdf(source, target, "ara+eng")
            self.assertEqual(report, {"pages": 1, "recognized": 1, "kept": 0})
            self.assertEqual(source.read_bytes(), before)
            self.assertLess(target.stat().st_size, len(before) + 150_000, "the text layer font is reduced to used glyphs")
            text = page_text(target)
            self.assertIn("Offline OCR for scanned pages", text)
            self.assertIn("الخط العربي جميل وواضح في المستندات", text, "right-to-left reading order, also when rotated")
            self.assertIn("MoDocs يقرأ النص العربي من الصور", text, "an English word inside an Arabic line keeps its place")
            self.assertLessEqual({"الخط", "العربي", "جميل", "المستندات"}, words(text), text)
            document = pdfium.PdfDocument(str(target))
            page = document[0]
            textpage = page.get_textpage()
            found = textpage.get_text_range()
            left, bottom, right, top = textpage.get_charbox(found.index("Offline"))
            # The fixture draws "Offline" 200 px from the left edge, in the
            # third line, at 300 DPI: about x = 48 pt, 145 pt from the top.
            if name == "scan.pdf":
                self.assertAlmostEqual(left, 48, delta=6)
                self.assertAlmostEqual(page.get_size()[1] - top, 138, delta=12)
            else:  # stored sideways and shown upright with /Rotate 90
                self.assertEqual(page.get_rotation(), 90)
                self.assertAlmostEqual(bottom, 48, delta=6)
            textpage.close()
            page.close()
            document.close()

    def test_pages_with_text_are_kept(self):
        target = self.out / "bilingual.pdf"
        report = ocr.ocr_pdf(ROOT / "tests" / "fixtures" / "pdf" / "bilingual.pdf", target, "ara+eng")
        self.assertEqual(report, {"pages": 1, "recognized": 0, "kept": 1})

    def test_accuracy_on_clean_and_degraded_images(self):
        metrics = {}
        for name in ("clean.png", "degraded.png"):
            target = self.out / (name + ".pdf")
            clock = time.time()
            ocr.ocr_image(FIXTURES / name, target, "ara+eng")
            metrics[name] = {"cer": round(error_rate(page_text(target)), 3), "seconds": round(time.time() - clock, 2)}
        print("OCR metrics", json.dumps(metrics))
        # Measured, not perfect: the limits only catch a broken pipeline.
        self.assertLess(metrics["clean.png"]["cer"], 0.25)
        self.assertLess(metrics["degraded.png"]["cer"], 0.45)

    def test_batch_publishes_searchable_copies_and_refuses_what_it_cannot_read(self):
        root = self.out / "src"
        root.mkdir()
        shutil.copy(FIXTURES / "scan.pdf", root / "مسح.pdf")
        shutil.copy(FIXTURES / "clean.png", root / "photo.png")
        (root / "broken.pdf").write_bytes(b"%PDF-1.7 broken")
        (root / "notes.txt").write_text("left out")
        with pikepdf.open(FIXTURES / "scan.pdf") as pdf:
            pdf.save(root / "locked.pdf", encryption=pikepdf.Encryption(user="secret", owner="owner"))
        entries = be.sort_entries(be.scan(root))
        with self.assertRaises(be.BatchError):
            be.ocr_plan(entries, root, {}, {"languages": "fra"}, self.out / "out")
        plan = be.ocr_plan(entries, root, {}, None, self.out / "out")
        self.assertEqual((plan["kind"], plan["unsupported"], len(plan["items"])), ("scans", 1, 4))
        runner = be.Runner(plan, self.out / "journal", on_error="skip")
        runner.start()
        for _ in range(3000):
            if runner.state not in ("ready", "running", "paused"):
                break
            time.sleep(0.02)
        self.assertEqual(runner.state, "done")
        outcomes = {Path(o["source"]).name: (o["outcome"], o["error"]) for o in runner.status()["outcomes"]}
        self.assertEqual(outcomes, {"مسح.pdf": ("done", None), "photo.png": ("done", None),
                                    "broken.pdf": ("failed", "UnreadablePdf"),
                                    "locked.pdf": ("failed", "PasswordProtected")})
        self.assertEqual(sorted(p.name for p in (self.out / "out").iterdir()), ["photo.pdf", "مسح.pdf"])
        self.assertIn("Offline OCR", page_text(self.out / "out" / "photo.pdf"))

    def test_cancel_stops_the_engine(self):
        with self.assertRaises(ocr.OcrError) as raised:
            ocr.ocr_pdf(FIXTURES / "scan.pdf", self.out / "x.pdf", "ara+eng", cancelled=lambda: True)
        self.assertEqual(str(raised.exception), "Cancelled")
        self.assertFalse((self.out / "x.pdf").exists())


if __name__ == "__main__":
    unittest.main()
