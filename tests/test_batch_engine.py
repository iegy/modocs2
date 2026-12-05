import os
import sys
import tempfile
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src" / "windows" / "shell"))
# pdf_view (text extraction) imports these; the package ships them side by side.
sys.path.append(str(Path(__file__).resolve().parents[1] / "src" / "foundation"))
sys.path.append(str(Path(__file__).resolve().parents[1] / "src" / "windows" / "office"))
FIXTURE = Path(__file__).resolve().parent / "fixtures" / "pdf" / "bilingual.pdf"

import batch_engine as be  # noqa: E402


def write(path, data=b"x", mtime=None):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    if mtime is not None:
        os.utime(path, (mtime, mtime))
    return path


def wait(runner, timeout=20):
    clock = time.time()
    while runner.state in ("running", "paused", "ready") and time.time() - clock < timeout:
        time.sleep(0.01)
    return runner.state


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name, "src")
        self.out = Path(self.tmp.name, "out")
        self.journal = Path(self.tmp.name, "journal")
        self.root.mkdir()

    def tearDown(self):
        self.tmp.cleanup()

    def snapshot(self, folder):
        return {p.relative_to(folder).as_posix(): p.read_bytes() for p in sorted(folder.rglob("*")) if p.is_file()}


class ScanAndOrder(Base):
    def test_filters_recursion_and_links(self):
        write(self.root / "a.JPG")
        write(self.root / "b.txt")
        write(self.root / "sub" / "c.jpg")
        write(self.root / "skip" / "d.jpg")
        write(self.root / ".mo-batch-old.part")
        os.symlink(self.root / "b.txt", self.root / "link.jpg")
        os.symlink(self.root / "sub", self.root / "loop")
        flat = [e.rel for e in be.scan(self.root, include=["*.jpg"])]
        self.assertEqual(flat, ["a.JPG"])
        deep = [e.rel for e in be.scan(self.root, recursive=True, include=["*.jpg"], exclude=["skip"])]
        self.assertEqual(deep, ["a.JPG", "sub/c.jpg"])
        with self.assertRaisesRegex(be.BatchError, "TooManyFiles"):
            be.scan(self.root, recursive=True, max_files=2)
        with self.assertRaisesRegex(be.BatchError, "SourceNotFolder"):
            be.scan(self.root / "loop")

    def test_natural_order_with_arabic_digits(self):
        for name in ["ملف١٠.txt", "ملف٢.txt", "file10.txt", "File2.txt"]:
            write(self.root / name)
        names = [e.name for e in be.sort_entries(be.scan(self.root), "name")]
        self.assertEqual(names, ["File2.txt", "file10.txt", "ملف٢.txt", "ملف١٠.txt"])
        sized = [e.name for e in be.sort_entries(be.scan(self.root), "size", descending=True)]
        self.assertEqual(len(sized), 4)
        manual = be.sort_entries(be.scan(self.root), "manual", manual=["ملف٢.txt", "file10.txt"])
        self.assertEqual([e.name for e in manual][:2], ["ملف٢.txt", "file10.txt"])

    def test_numbers(self):
        self.assertEqual(be.format_number(7, 3), "007")
        self.assertEqual(be.format_number(12, 3, "arabic"), "٠١٢")
        self.assertEqual([be.format_number(n, 0, "latin") for n in (0, 25, 26, 27)], ["a", "z", "aa", "ab"])
        self.assertEqual(be.format_number(1, 0, "arabic-letters"), "ب")
        with self.assertRaises(be.BatchError):
            be.format_number(1, 0, "roman")

    def test_windows_name_rules(self):
        for name, expected in [("con.txt", "ReservedName"), ("LPT1", "ReservedName"), ("a?b", "InvalidCharacter"),
                               ("end.", "TrailingDotOrSpace"), ("x" * 256, "TooLong"), ("", "Empty"),
                               ("console.txt", None), ("تقرير.docx", None)]:
            self.assertEqual(be.problem(name), expected, name)


class Plans(Base):
    def test_rename_template_and_collisions(self):
        for i, name in enumerate(["b.jpg", "a.jpg", "C.JPG"]):
            write(self.root / name, mtime=1700000000 + i)
        entries = be.sort_entries(be.scan(self.root), "name")
        rules = {"template": "رحلة-{n}", "numbering": {"start": 1, "pad": 3, "digits": "arabic"}}
        plan = be.rename_plan(entries, self.root, rules, destination=self.out)
        self.assertEqual([Path(i["target"]).name for i in plan["items"]], ["رحلة-٠٠١.jpg", "رحلة-٠٠٢.jpg", "رحلة-٠٠٣.JPG"])
        same = be.rename_plan(entries, self.root, {"template": "photo"}, destination=self.out)
        self.assertEqual([Path(i["target"]).name for i in same["items"]], ["photo.jpg", "photo (2).jpg", "photo (3).JPG"])
        stopped = be.rename_plan(entries, self.root, {"template": "photo"}, destination=self.out, collision="stop")
        self.assertTrue(stopped["blocked"])
        bad = be.rename_plan(entries, self.root, {"template": "con"}, destination=self.out)
        self.assertEqual({i["status"] for i in bad["items"]}, {"invalid"})
        with self.assertRaisesRegex(be.BatchError, "DestinationInsideSource"):
            be.rename_plan(entries, self.root, {}, destination=self.root / "inner")
        with self.assertRaisesRegex(be.BatchError, "UnknownToken"):
            be.rename_plan(entries, self.root, {"template": "{oops}"}, destination=self.out)

    def test_inplace_case_and_existing(self):
        write(self.root / "a.txt", b"1")
        write(self.root / "keep.txt", b"2")
        entries = [e for e in be.scan(self.root) if e.name == "a.txt"]
        upper = be.rename_plan(entries, self.root, {"case": "upper"}, mode="inplace")
        self.assertEqual(upper["items"][0]["status"], "ok")
        clash = be.rename_plan(entries, self.root, {"template": "KEEP"}, mode="inplace", collision="skip")
        self.assertEqual(clash["items"][0]["status"], "conflict")

    def test_skipped_inplace_item_keeps_its_name(self):
        write(self.root / "x.txt", b"1")
        write(self.root / "y.txt", b"2")
        write(self.root / "z.txt", b"3")
        entries = be.sort_entries(be.scan(self.root), "name")
        rules = {"find": "x", "replace": "z"}
        plan = be.rename_plan(entries, self.root, rules, mode="inplace", collision="skip")
        status = {Path(i["source"]).name: i["status"] for i in plan["items"]}
        self.assertEqual(status["x.txt"], "conflict")

    def test_organize_labels(self):
        write(self.root / "a.png", mtime=1704067200)
        write(self.root / "b.pdf", b"x" * 10)
        write(self.root / "c.xyz")
        entries = be.scan(self.root)
        plan = be.organize_plan(entries, self.root, "type", destination=self.out, labels={"images": "صور"})
        targets = sorted(Path(i["target"]).relative_to(self.out).as_posix() for i in plan["items"])
        self.assertEqual(targets, ["Other/c.xyz", "PDF/b.pdf", "صور/a.png"])


class ImagePlans(Base):
    def test_images_plan_only_jpeg_and_png_into_another_folder(self):
        for name in ("b.PNG", "a.jpeg", "c.jpg", "notes.txt", "scan.tif"):
            write(self.root / name)
        write(self.out / "c.png")
        entries = be.sort_entries(be.scan(self.root))
        plan = be.image_plan(entries, self.root, {"template": "{name}-web"}, "png", self.out)
        self.assertEqual(plan["unsupported"], 2)
        self.assertEqual([Path(i["target"]).name for i in plan["items"]], ["a-web.png", "b-web.png", "c-web.png"])
        kept = be.image_plan(entries, self.root, {}, "keep", self.out)
        self.assertEqual([Path(i["target"]).name for i in kept["items"]], ["a.jpg", "b.png", "c.jpg"])
        with self.assertRaises(be.BatchError) as raised:
            be.image_plan(entries, self.root, {}, "keep", self.root / "inside")
        self.assertEqual(str(raised.exception), "DestinationInsideSource")
        with self.assertRaises(be.BatchError):
            be.image_plan(entries, self.root, {}, "webp", self.out)

    def test_documents_plan_pdf_copies_of_verified_office_formats(self):
        for name in ("report.docx", "budget.XLSX", "deck.pptx", "old.doc", "notes.odt"):
            write(self.root / name)
        plan = be.document_plan(be.sort_entries(be.scan(self.root)), self.root, {}, self.out)
        self.assertEqual(plan["unsupported"], 2)
        self.assertEqual(sorted(Path(i["target"]).name for i in plan["items"]), ["budget.pdf", "deck.pdf", "report.pdf"])

    def test_copy_journal_from_the_shell_is_cleaned_on_recover(self):
        part = write(self.out / ".mo-batch-x-0.part")
        self.journal.mkdir()
        (self.journal / "journal-x.jsonl").write_text('{"begin": true, "mode": "copy", "kind": "images"}\n'
                                                      '{"part": "%s"}\n' % str(part).replace("\\", "\\\\"), encoding="utf-8")
        self.assertEqual([r["action"] for r in be.recover(self.journal)], ["cleaned"])
        self.assertFalse(part.exists())


class PdfCopies(Base):
    def make(self, name, **kind):
        import pikepdf
        pdf = pikepdf.new()
        pdf.add_blank_page()
        pdf.docinfo["/Author"] = "Private Person"
        if kind.get("attachment"):
            pdf.attachments["secret.txt"] = pikepdf.AttachedFileSpec(pdf, b"hidden")
        if kind.get("signed"):
            field = pdf.make_indirect(pikepdf.Dictionary(FT=pikepdf.Name.Sig, T="Signature1", V=pikepdf.Dictionary()))
            pdf.Root.AcroForm = pikepdf.Dictionary(Fields=pikepdf.Array([field]), SigFlags=3)
        options = {"encryption": pikepdf.Encryption(user="", owner="owner")} if kind.get("encrypted") else {}
        pdf.save(self.root / name, **options)

    def test_clean_copies_refuse_encrypted_and_signed(self):
        try:
            import pikepdf
        except ImportError:
            self.skipTest("pikepdf not installed")
        self.make("a.pdf", attachment=True)
        self.make("b.pdf", encrypted=True)
        self.make("c.pdf", signed=True)
        write(self.root / "d.txt")
        before = self.snapshot(self.root)
        entries = be.sort_entries(be.scan(self.root))
        with self.assertRaises(be.BatchError):
            be.pdf_plan(entries, self.root, {}, {}, self.out)
        plan = be.pdf_plan(entries, self.root, {}, {"metadata": True, "attachments": True}, self.out)
        self.assertEqual((plan["unsupported"], len(plan["items"])), (1, 3))
        runner = be.Runner(plan, self.journal, on_error="skip")
        runner.start()
        self.assertEqual(wait(runner), "done")
        outcomes = {Path(o["source"]).name: (o["outcome"], o["error"]) for o in runner.status()["outcomes"]}
        self.assertEqual(outcomes, {"a.pdf": ("done", None), "b.pdf": ("failed", "PasswordProtected"),
                                    "c.pdf": ("failed", "SignedPdf")})
        with pikepdf.open(self.out / "a.pdf") as cleaned:
            self.assertEqual((len(cleaned.docinfo), len(cleaned.attachments)), (0, 0))
        self.assertEqual(sorted(p.name for p in self.out.iterdir()), ["a.pdf"])
        self.assertEqual(self.snapshot(self.root), before)


    def test_text_copies_read_arabic_in_order_and_refuse_what_they_cannot_read(self):
        try:
            import pikepdf
            import pypdfium2  # noqa: F401
        except ImportError:
            self.skipTest("pikepdf/pypdfium2 not installed")
        write(self.root / "تقرير.pdf", FIXTURE.read_bytes())
        with pikepdf.open(FIXTURE) as pdf:
            pdf.pages.append(pdf.pages[0])
            pdf.save(self.root / "two pages.pdf")
            pdf.save(self.root / "locked.pdf", encryption=pikepdf.Encryption(
                user="", owner="owner", allow=pikepdf.Permissions(extract=False, accessibility=False)))
        blank = pikepdf.new()
        blank.add_blank_page()
        blank.save(self.root / "scan.pdf")
        write(self.root / "broken.pdf", b"%PDF-1.7 not really")
        write(self.root / "notes.txt", b"left out")
        before = self.snapshot(self.root)
        entries = be.sort_entries(be.scan(self.root))
        plan = be.text_plan(entries, self.root, {}, {"page_marks": True}, self.out)
        self.assertEqual((plan["kind"], plan["unsupported"], len(plan["items"])), ("texts", 1, 5))
        runner = be.Runner(plan, self.journal, on_error="skip")
        runner.start()
        self.assertEqual(wait(runner), "done")
        outcomes = {Path(o["source"]).name: (o["outcome"], o["error"]) for o in runner.status()["outcomes"]}
        self.assertEqual(outcomes, {"تقرير.pdf": ("done", None), "two pages.pdf": ("done", None),
                                    "locked.pdf": ("failed", "CopyingNotAllowed"), "scan.pdf": ("failed", "NoTextInPdf"),
                                    "broken.pdf": ("failed", "UnreadablePdf")})
        self.assertEqual(sorted(p.name for p in self.out.iterdir()), ["two pages.txt", "تقرير.txt"])
        one = (self.out / "تقرير.txt").read_bytes()
        self.assertTrue(one.startswith(b"\xef\xbb\xbf"), "UTF-8 with a byte order mark for Notepad")
        self.assertEqual(one.decode("utf-8-sig"), "--- 1 ---\r\nMoDocs PDF\r\nمرحبا بالعالم\r\n")
        two = (self.out / "two pages.txt").read_text(encoding="utf-8-sig")
        self.assertEqual(two.count("مرحبا بالعالم"), 2)
        self.assertIn("\n\n--- 2 ---\nMoDocs PDF", two.replace("\r\n", "\n"))
        self.assertEqual(self.snapshot(self.root), before)
        plain = be.text_plan(be.sort_entries(be.scan(self.root)), self.root, {}, None, Path(self.tmp.name, "plain"))
        runner = be.Runner(plain, self.journal, on_error="skip")
        runner.start()
        self.assertEqual(wait(runner), "done")
        self.assertEqual(Path(self.tmp.name, "plain", "تقرير.txt").read_text(encoding="utf-8-sig"),
                         "MoDocs PDF\nمرحبا بالعالم\n")


class Running(Base):
    def test_copy_keeps_sources_and_is_create_only(self):
        for name in ["one.txt", "two.txt"]:
            write(self.root / "sub" / name, name.encode())
        before = self.snapshot(self.root)
        entries = be.scan(self.root, recursive=True)
        write(self.out / "sub" / "copy-two.txt", b"existing")
        plan = be.rename_plan(entries, self.root, {"prefix": "copy-"}, destination=self.out)
        runner = be.Runner(plan, self.journal)
        runner.start()
        self.assertEqual(wait(runner), "done")
        self.assertEqual(self.snapshot(self.root), before)
        self.assertEqual(self.snapshot(self.out), {"sub/copy-one.txt": b"one.txt", "sub/copy-two (2).txt": b"two.txt",
                                                   "sub/copy-two.txt": b"existing"})
        self.assertEqual(list(self.journal.iterdir()), [])

    def test_inplace_swap_and_undo(self):
        write(self.root / "a.txt", b"A")
        write(self.root / "b.txt", b"B")
        entries = be.sort_entries(be.scan(self.root), "name")
        plan = be.rename_plan(entries, self.root, {}, mode="inplace")
        plan["items"][0]["proposed"] = str(self.root / "b.txt")
        plan["items"][1]["proposed"] = str(self.root / "a.txt")
        be._resolve(plan, "stop")
        self.assertEqual(plan["summary"], {"ok": 2})
        runner = be.Runner(plan, self.journal)
        runner.start()
        self.assertEqual(wait(runner), "done")
        self.assertEqual(self.snapshot(self.root), {"a.txt": b"B", "b.txt": b"A"})
        self.assertEqual(be.undo(self.journal, plan["id"]), 2)
        self.assertEqual(self.snapshot(self.root), {"a.txt": b"A", "b.txt": b"B"})

    def test_failure_rolls_back_everything(self):
        for name in ["1.txt", "2.txt", "3.txt"]:
            write(self.root / name, name.encode())
        before = self.snapshot(self.root)
        plan = be.organize_plan(be.scan(self.root), self.root, "type", mode="inplace")

        def fail(phase, item):
            if phase == "final" and item["source"].endswith("3.txt"):
                raise OSError(13, "locked")

        runner = be.Runner(plan, self.journal, hook=fail)
        runner.start()
        self.assertEqual(wait(runner), "failed")
        self.assertEqual(self.snapshot(self.root), before)
        self.assertFalse((self.root / "Documents").exists())
        self.assertEqual(list(self.journal.iterdir()), [])

    def test_cancel_and_pause(self):
        for i in range(30):
            write(self.root / f"{i}.bin", bytes([i]) * 1000)
        before = self.snapshot(self.root)
        plan = be.rename_plan(be.scan(self.root), self.root, {"suffix": "-x"}, mode="inplace")
        gate = []

        def slow(phase, item):
            gate.append(phase)
            time.sleep(0.005)

        runner = be.Runner(plan, self.journal, hook=slow)
        runner.start()
        runner.pause()
        paused = len(gate)
        time.sleep(0.1)
        self.assertLessEqual(len(gate), paused + 1)
        runner.resume()
        time.sleep(0.05)
        runner.stop()
        self.assertEqual(wait(runner), "cancelled")
        self.assertEqual(self.snapshot(self.root), before)

    def test_interrupted_run_recovers(self):
        write(self.root / "a.txt", b"A")
        write(self.root / "b.txt", b"B")
        before = self.snapshot(self.root)
        plan = be.rename_plan(be.scan(self.root), self.root, {"prefix": "new-"}, mode="inplace")

        class Crash(BaseException):
            pass

        def crash(phase, item):
            if phase == "final" and item["source"].endswith("b.txt"):
                raise Crash()

        runner = be.Runner(plan, self.journal, hook=crash)
        # Simulate power loss: run the steps without the rollback handler.
        journal = be.Journal(self.journal, plan["id"])
        original = be._rollback
        be._rollback = lambda *args: []
        try:
            with self.assertRaises(Crash):
                runner._inplace(journal)
        finally:
            be._rollback = original
            journal.stream.close()
        # Power loss: the rollback and its end record never happened.
        path = next(self.journal.glob("journal-*.jsonl"))
        path.write_text("".join(line for line in path.read_text(encoding="utf-8").splitlines(True) if '"end"' not in line),
                        encoding="utf-8")
        self.assertNotEqual(self.snapshot(self.root), before)
        results = be.recover(self.journal)
        self.assertEqual([r["action"] for r in results], ["rolled_back"])
        self.assertEqual(self.snapshot(self.root), before)

    def test_copy_errors_skip_and_retry(self):
        for name in ["a.txt", "b.txt"]:
            write(self.root / name)
        plan = be.rename_plan(be.scan(self.root), self.root, {}, destination=self.out)
        calls = []

        def flaky(phase, item):
            calls.append(item["source"])
            if item["source"].endswith("a.txt") and calls.count(item["source"]) < 2:
                raise OSError(5, "busy")

        retry = be.Runner(plan, self.journal, on_error="retry", hook=flaky)
        retry.start()
        self.assertEqual(wait(retry), "done")
        self.assertEqual(sorted(o["outcome"] for o in retry.status()["outcomes"]), ["done", "done"])

        plan = be.rename_plan(be.scan(self.root), self.root, {"prefix": "s-"}, destination=self.out)
        skip = be.Runner(plan, self.journal, on_error="skip",
                         hook=lambda phase, item: (_ for _ in ()).throw(OSError(13, "denied")) if "a.txt" in item["source"] else None)
        skip.start()
        self.assertEqual(wait(skip), "done")
        outcomes = {Path(o["source"]).name: o["outcome"] for o in skip.status()["outcomes"]}
        self.assertEqual(outcomes, {"a.txt": "failed", "b.txt": "done"})
        self.assertFalse(any(p.name.startswith(".mo-batch-") for p in self.out.iterdir()))

    def test_duplicates_are_verified_not_deleted(self):
        write(self.root / "a.bin", b"same" * 1000)
        write(self.root / "sub" / "b.bin", b"same" * 1000)
        write(self.root / "c.bin", b"diff" * 1000)
        write(self.root / "d.bin", b"tiny")
        groups = be.duplicates(be.scan(self.root, recursive=True))
        self.assertEqual(len(groups), 1)
        self.assertEqual([Path(f).name for f in groups[0]["files"]], ["a.bin", "b.bin"])
        self.assertTrue((self.root / "sub" / "b.bin").exists())

    def test_thousands_of_files(self):
        for i in range(3000):
            write(self.root / f"img_{i}.jpg", b"")
        clock = time.time()
        entries = be.sort_entries(be.scan(self.root), "name")
        plan = be.rename_plan(entries, self.root, {"template": "{n}", "numbering": {"pad": 4}}, mode="inplace")
        runner = be.Runner(plan, self.journal)
        runner.start()
        self.assertEqual(wait(runner, 60), "done")
        self.assertLess(time.time() - clock, 60)
        names = sorted(p.name for p in self.root.iterdir())
        self.assertEqual(names[0], "0001.jpg")
        self.assertEqual(len(names), 3000)


if __name__ == "__main__":
    unittest.main()
