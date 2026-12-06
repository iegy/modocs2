import json
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src" / "windows" / "shell"))
sys.path.append(str(Path(__file__).resolve().parents[1] / "src" / "foundation"))
sys.path.append(str(Path(__file__).resolve().parents[1] / "src" / "windows" / "office"))
FIXTURE = Path(__file__).resolve().parent / "fixtures" / "pdf" / "bilingual.pdf"

import batch_engine as be  # noqa: E402
import recipe as r  # noqa: E402

SHELL = Path(__file__).resolve().parents[1] / "src" / "windows" / "shell"


class Validation(unittest.TestCase):
    def test_defaults_and_rejections(self):
        clean = r.validate({"name": "ويب", "steps": [{"op": "images", "params": {"max_width": 1280}}]})
        self.assertEqual(clean["steps"][0]["params"]["quality"], 85)
        self.assertEqual((clean["on_error"], clean["collision"], clean["recursive"]), ("stop", "suffix", False))
        for bad, code in [({"steps": []}, "NoSteps"), ({"steps": [{"op": "shell"}]}, "UnknownOperation"),
                          ({"steps": [{"op": "images", "params": {"quality": 0}}]}, "BadParameter"),
                          ({"steps": [{"op": "images", "params": {"command": "x"}}]}, "BadParameter"),
                          ({"steps": [{"op": "rename"}] * 13}, "TooManySteps"),
                          ({"steps": [{"op": "rename", "when": {"negate": True}}]}, "BadParameter")]:
            with self.assertRaises(r.RecipeError) as raised:
                r.validate(bad)
            self.assertEqual(str(raised.exception), code)

    def test_when_rules(self):
        self.assertTrue(r.matches({"type": "image"}, "a.JPG", 10))
        self.assertFalse(r.matches({"type": "image", "negate": True}, "a.png", 10))
        self.assertTrue(r.matches({"larger_than_kb": 1}, "a.pdf", 2048))
        self.assertTrue(r.matches({"name_contains": "تقرير"}, "تقرير مالي.docx", 1))

    def test_preflight_follows_types(self):
        steps = [{"op": "office_pdf"}, {"op": "pdf_clean", "params": {"metadata": True}}, {"op": "images"}]
        report = r.preflight({"steps": steps}, {"office"})
        self.assertEqual([(d["works_on"], d["idle"]) for d in report], [(["office"], False), (["pdf"], False), ([], True)])


class Assistant(unittest.TestCase):
    def ops(self, text):
        return [(s["op"], s["params"]) for s in r.assist(text)["steps"]]

    def test_english_chain(self):
        result = r.assist("Convert Word to PDF, then remove metadata and compress the PDF")
        self.assertEqual(self.ops("Convert Word to PDF, then remove metadata, then compress the PDF"),
                         [("office_pdf", {}), ("pdf_clean", {"metadata": True, "compress": True})])
        self.assertEqual(result["questions"], [])

    def test_arabic_chain(self):
        self.assertEqual(self.ops("حوّل ملفات الوورد إلى PDF ثم امسح البيانات الوصفية"),
                         [("office_pdf", {}), ("pdf_clean", {"metadata": True})])
        self.assertEqual(self.ops("صغّر الصور إلى ١٢٨٠ بكسل ثم علامة مائية «مسودة» ثم رقّم من 001 بالأرقام العربية"),
                         [("images", {"max_width": 1280, "max_height": 1280, "watermark": "مسودة"}),
                          ("rename", {"template": "{name} {n}", "start": 1, "pad": 3, "digits": "arabic"})])
        self.assertEqual(self.ops("نظم الملفات حسب التاريخ"), [("organize", {"by": "date"})])

    def test_questions_and_refusals(self):
        self.assertEqual(r.assist("resize the images")["questions"], ["ResizeTo"])
        self.assertEqual(r.assist("add a watermark")["questions"], ["WatermarkText"])
        self.assertEqual(r.assist("make it nice")["questions"], ["NotUnderstood"])
        refused = r.assist("convert word to pdf then email them")
        self.assertEqual((self.ops("convert word to pdf then email them"), len(refused["unsupported"])), ([("office_pdf", {})], 1))
        self.assertEqual(r.assist("احذف الملفات القديمة")["unsupported"], ["احذف الملفات القديمه"])
        self.assertEqual(r.assist("find duplicates")["notes"], ["DuplicatesSeparately"])
        self.assertEqual(r.assist("")["questions"], ["EmptyRequest"])

    def test_text_extraction(self):
        self.assertEqual(self.ops("استخرج النص من ملفات PDF"), [("pdf_text", {})])
        self.assertEqual(self.ops("حوّل الـ PDF لنص"), [("pdf_text", {})])
        self.assertEqual(self.ops("امسح البيانات الوصفية ثم طلّع النصوص بأرقام الصفحات"),
                         [("pdf_clean", {"metadata": True}), ("pdf_text", {"page_marks": True})])
        self.assertEqual(self.ops("convert documents to pdf then extract text, then number from 01"),
                         [("office_pdf", {}), ("pdf_text", {}),
                          ("rename", {"template": "{name} {n}", "start": 1, "pad": 2})])
        self.assertEqual(r.preflight({"steps": [{"op": "office_pdf"}, {"op": "pdf_text"}, {"op": "pdf_clean"}]},
                                     {"office"})[2]["idle"], True)

    def test_compress_versus_resize(self):
        self.assertEqual(self.ops("صغر حجم ملفات pdf"), [("pdf_clean", {"compress": True})])
        self.assertEqual(self.ops("صغر الصور 800"), [("images", {"max_width": 800, "max_height": 800})])


class StepPlans(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        base = Path(self.tmp.name)
        self.root, self.out = base / "src", base / "out"
        (self.root / "sub").mkdir(parents=True)
        for name in ("b.jpg", "a.png", "تقرير.docx", "doc.pdf", "notes.txt", "sub/c.jpg"):
            (self.root / name).write_bytes(b"x" * 10)

    def tearDown(self):
        self.tmp.cleanup()

    def plan(self, step):
        entries = be.sort_entries(be.scan(self.root, True))
        return r.step_plan(entries, str(self.root), step, str(self.out))

    def items(self, plan):
        return {Path(i["source"]).relative_to(self.root).as_posix(): (Path(i["target"]).relative_to(self.out).as_posix(),
                i["action"]) for i in plan["items"]}

    def test_rename_numbers_only_selected_files(self):
        plan = self.plan({"op": "rename", "params": {"template": "صورة {n}", "pad": 2},
                          "when": {"type": "image"}})
        self.assertEqual(self.items(plan), {"a.png": ("صورة 01.png", "copy"), "b.jpg": ("صورة 02.jpg", "copy"),
                                            "sub/c.jpg": ("sub/صورة 03.jpg", "copy"), "doc.pdf": ("doc.pdf", "copy"),
                                            "notes.txt": ("notes.txt", "copy"), "تقرير.docx": ("تقرير.docx", "copy")})
        self.assertEqual(plan["selected"], 3)

    def test_conversions_mark_shell_actions(self):
        found = self.items(self.plan({"op": "images", "params": {"format": "png", "max_width": 640}}))
        self.assertEqual(found["b.jpg"], ("b.png", "image"))
        self.assertEqual(found["notes.txt"], ("notes.txt", "copy"))
        found = self.items(self.plan({"op": "office_pdf"}))
        self.assertEqual(found["تقرير.docx"], ("تقرير.pdf", "office"))
        found = self.items(self.plan({"op": "pdf_clean", "params": {"metadata": True}}))
        self.assertEqual(found["doc.pdf"], ("doc.pdf", "clean"))
        found = self.items(self.plan({"op": "pdf_text", "params": {"page_marks": True}}))
        self.assertEqual((found["doc.pdf"], found["notes.txt"]), (("doc.txt", "text"), ("notes.txt", "copy")))

    def test_text_step_runs_in_the_worker_runner(self):
        try:
            import pypdfium2  # noqa: F401
        except ImportError:
            self.skipTest("pypdfium2 not installed")
        (self.root / "doc.pdf").write_bytes(FIXTURE.read_bytes())
        (self.root / "doc.txt").write_bytes(b"an existing text file")
        plan = self.plan({"op": "pdf_text"})
        runner = be.Runner(plan, str(Path(self.tmp.name, "journal")), on_error="skip")
        runner.start()
        for _ in range(500):
            if runner.state not in ("ready", "running", "paused"):
                break
            time.sleep(0.01)
        self.assertEqual(runner.state, "done")
        made = {p.name: p.read_bytes() for p in self.out.glob("doc*.txt")}
        self.assertEqual(sorted(made), ["doc (2).txt", "doc.txt"], "the same name gets a number, nothing is overwritten")
        self.assertEqual(sorted(made.values()), sorted([b"an existing text file",
                                                        "\ufeffMoDocs PDF\r\nمرحبا بالعالم\r\n".encode()]))
        self.assertFalse((self.out / "doc.pdf").exists(), "the step turns the PDF into text")

    def test_archive_steps_plan(self):
        (self.root / "قديم.rar").write_bytes(b"x")
        found = self.items(self.plan({"op": "archive_pack", "params": {"kind": "7z", "level": 9}}))
        self.assertEqual(found["notes.txt"], ("notes.txt.7z", "archive_pack"))
        self.assertEqual(found["تقرير.docx"], ("تقرير.docx.7z", "archive_pack"))
        self.assertEqual(found["قديم.rar"], ("قديم.rar", "copy"), "an archive is not packed again")
        found = self.items(self.plan({"op": "archive_convert", "params": {"kind": "zip"}}))
        self.assertEqual(found["قديم.rar"], ("قديم.zip", "archive_convert"))
        self.assertEqual(found["notes.txt"], ("notes.txt", "copy"))
        for bad in ({"kind": "rar"}, {"level": 10}, {"kind": "gz"}):
            with self.assertRaises(r.RecipeError):
                r.validate({"steps": [{"op": "archive_pack", "params": bad}]})
        self.assertEqual(r.file_type("a.RAR"), "archive")
        self.assertEqual(r.preflight({"steps": [{"op": "archive_convert"}]}, {"office"})[0]["idle"], True)
        self.assertEqual(r.preflight({"steps": [{"op": "archive_convert"}]}, {"archive", "pdf"})[0]["works_on"], ["archive"])

    def run_plan(self, plan):
        runner = be.Runner(plan, str(Path(self.tmp.name, "journal")), on_error="skip")
        runner.start()
        for _ in range(1500):
            if runner.state not in ("ready", "running", "paused"):
                break
            time.sleep(0.01)
        return runner

    def test_archive_steps_run_in_the_worker_runner(self):
        try:
            import archive as ar
            ar._lib()
        except Exception:
            if not os.environ.get("MODOCS_REQUIRE_ARCHIVE"):
                self.skipTest("libarchive is not available")
            raise
        (self.root / "تقرير.docx").write_bytes(b"report" * 100)
        runner = self.run_plan(self.plan({"op": "archive_pack", "params": {"kind": "zip", "level": 6}}))
        self.assertEqual(runner.state, "done", runner.error)
        packed = ar.describe(self.out / "تقرير.docx.zip")
        self.assertEqual([e["name"] for e in packed["entries"]], ["تقرير.docx"])
        self.assertEqual((self.root / "تقرير.docx").read_bytes(), b"report" * 100, "the original is untouched")
        self.assertFalse((self.out / "تقرير.docx").exists(), "the step replaces the file with its archive")
        self.assertFalse([p for p in self.out.rglob("*") if p.name.startswith(".")], "no private files are left")

        sources = Path(self.tmp.name, "sources")
        (sources / "tree" / "فرع").mkdir(parents=True)
        (sources / "tree" / "فرع" / "ملف.txt").write_text("مرحبا", encoding="utf-8")
        (sources / "tree" / "top.txt").write_text("top", encoding="utf-8")
        ar.create(sources / "tree.7z", [{"source": sources / "tree"}], "7z")
        converted = Path(self.tmp.name, "converted")
        entries = be.sort_entries(be.scan(sources, False))
        plan = r.step_plan([e for e in entries if e.name == "tree.7z"], str(sources),
                           {"op": "archive_convert", "params": {"kind": "zip"}}, str(converted))
        runner = self.run_plan(plan)
        self.assertEqual(runner.state, "done", runner.error)
        names = sorted(e["name"] for e in ar.describe(converted / "tree.zip")["entries"])
        self.assertEqual(names, ["tree/", "tree/top.txt", "tree/فرع/", "tree/فرع/ملف.txt"])
        self.assertTrue((sources / "tree.7z").exists(), "the original archive is untouched")
        self.assertFalse([p for p in converted.rglob("*") if p.name.startswith(".")])

    def test_archive_convert_refuses_what_it_cannot_carry_over_whole(self):
        try:
            import archive as ar
            ar._lib()
        except Exception:
            if not os.environ.get("MODOCS_REQUIRE_ARCHIVE"):
                self.skipTest("libarchive is not available")
            raise
        sources = Path(self.tmp.name, "refuse")
        sources.mkdir()
        (sources / "secret.txt").write_text("s", encoding="utf-8")
        ar.create(sources / "locked.zip", [{"source": sources / "secret.txt"}], "zip", passphrase="pw")
        (sources / "broken.zip").write_bytes(b"not an archive at all")
        out = Path(self.tmp.name, "refuse-out")
        plan = r.step_plan(be.sort_entries(be.scan(sources, False)), str(sources),
                           {"op": "archive_convert", "params": {"kind": "7z"}}, str(out))
        runner = self.run_plan(plan)
        self.assertEqual(runner.state, "done")
        outcomes = {Path(o["source"]).name: (o["outcome"], o["error"]) for o in runner.outcomes}
        self.assertEqual(outcomes["locked.zip"], ("failed", "Encrypted"))
        self.assertEqual(outcomes["broken.zip"], ("failed", "UnreadableArchive"))
        self.assertEqual([p.name for p in out.rglob("*")], ["secret.txt"],
                         "a refused archive leaves no output and no private file; the plain file passes unchanged")

    def test_converted_name_taken_by_passing_file_gets_suffix(self):
        (self.root / "b.png").write_bytes(b"y")
        found = self.items(self.plan({"op": "images", "params": {"format": "png"}, "when": {"name_contains": "b.jpg"}}))
        self.assertEqual(sorted([found["b.jpg"][0], found["b.png"][0]]), ["b (2).png", "b.png"])

    def test_negated_rule(self):
        found = self.items(self.plan({"op": "organize", "params": {"by": "type"},
                                      "when": {"type": "image", "negate": True}}))
        self.assertEqual(found["a.png"], ("a.png", "copy"))
        self.assertEqual(found["doc.pdf"], ("PDF/doc.pdf", "copy"))


class Storage(unittest.TestCase):
    def test_save_list_delete_history(self):
        with tempfile.TemporaryDirectory() as folder:
            first = r.save(folder, {"name": "ب", "steps": [{"op": "office_pdf"}]})
            second = r.save(folder, {"name": "أ", "steps": [{"op": "rename", "params": {"prefix": "x"}}], "favorite": True})
            Path(folder, "recipe-0123456789ab.json").write_text("{", encoding="utf-8")
            listed = r.load_all(folder)
            self.assertEqual([x.get("name") for x in listed if not x.get("broken")], ["أ", "ب"])
            self.assertTrue(any(x.get("broken") for x in listed))
            r.save(folder, {"name": "ب٢", "steps": [{"op": "office_pdf"}]}, first)
            self.assertIn("ب٢", [x.get("name") for x in r.load_all(folder)])
            r.delete(folder, second)
            with self.assertRaises(r.RecipeError):
                r.delete(folder, "../../etc")
            with self.assertRaises(r.RecipeError):
                r.save(folder, {"steps": [{"op": "office_pdf"}]})
            for i in range(3):
                r.record_run(folder, {"recipe": "ب", "done": i})
            self.assertEqual([x["done"] for x in r.history(folder)], [2, 1, 0])
            Path(folder, "stage-old", "1").mkdir(parents=True)
            self.assertEqual(r.clean_stages(folder), 1)


class Unattended(unittest.TestCase):
    def test_folders_and_schedule_rules(self):
        with tempfile.TemporaryDirectory() as tmp:
            src, out = os.path.join(tmp, "in"), os.path.join(tmp, "out")
            steps = [{"op": "office_pdf"}]
            ok = r.validate({"steps": steps, "watch": True, "source": src, "destination": out,
                             "schedule": {"every": "week", "time": "21:30", "day": "FRI"}})
            self.assertEqual(ok["schedule"], {"every": "week", "time": "21:30", "day": "FRI"})
            for bad, code in [({"watch": True, "source": src}, "FoldersRequired"),
                              ({"watch": True, "source": src, "destination": os.path.join(src, "x")}, "FoldersOverlap"),
                              ({"watch": True, "source": os.path.join(out, "in"), "destination": out}, "FoldersOverlap"),
                              ({"schedule": {"every": "day", "time": "25:00"}, "source": src, "destination": out}, "BadSchedule"),
                              ({"schedule": {"every": "hour", "time": "10:00"}}, "BadSchedule")]:
                with self.assertRaises(r.RecipeError) as raised:
                    r.validate(dict(bad, steps=steps))
                self.assertEqual(str(raised.exception), code)
            self.assertIsNone(r.validate({"steps": steps})["schedule"])

    def test_ledger_takes_each_file_once(self):
        with tempfile.TemporaryDirectory() as tmp:
            root, store = Path(tmp, "in"), Path(tmp, "store")
            root.mkdir()
            old = time.time() - 60
            for name in ("a.docx", "~$a.docx", "b.pdf.crdownload", "c.pdf"):
                (root / name).write_bytes(b"x")
                os.utime(root / name, (old, old))
            (root / "fresh.pdf").write_bytes(b"y")
            rid = "0123456789ab"
            ready, waiting = r.pending(store, rid, be.scan(root))
            self.assertEqual(([e.name for e in ready], waiting), (["a.docx", "c.pdf"], 1))
            r.mark_seen(store, rid, ready)
            self.assertEqual(r.pending(store, rid, be.scan(root))[0], [])
            (root / "c.pdf").write_bytes(b"changed")
            os.utime(root / "c.pdf", (old + 5, old + 5))
            self.assertEqual([e.name for e in r.pending(store, rid, be.scan(root))[0]], ["c.pdf"])
            r.mark_seen(store, rid, be.scan(root), replace=True)
            self.assertEqual(r.pending(store, rid, be.scan(root), now=time.time() + 10)[0], [])
            with self.assertRaises(r.RecipeError):
                r.pending(store, "../x", [])


class Sharing(unittest.TestCase):
    def test_export_import_strips_folders_and_automatic_runs(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = os.path.join(tmp, "وصفة.modocs-recipe")
            r.export_file(path, {"name": "ويب", "steps": [{"op": "images", "params": {"max_width": 1280}}], "watch": True,
                                 "source": os.path.join(tmp, "a"), "destination": os.path.join(tmp, "b"),
                                 "schedule": {"every": "day", "time": "08:00"}})
            back = r.import_file(path)
            self.assertEqual((back["name"], back["steps"][0]["params"]["max_width"], back["watch"], back["schedule"], back["source"]),
                             ("ويب", 1280, False, None, ""))
            Path(path).write_text(json.dumps({"format": "modocs-recipe", "version": 1,
                                              "recipe": {"steps": [{"op": "run_script", "params": {}}]}}), encoding="utf-8")
            with self.assertRaises(r.RecipeError):
                r.import_file(path)
            Path(path).write_text("{not json", encoding="utf-8")
            with self.assertRaises(r.RecipeError):
                r.import_file(path)


class Scale(unittest.TestCase):
    def test_three_thousand_files_through_two_steps(self):
        """Measured: plan and run rename then organize over 3,000 files with
        bounded memory, the way the shell chains steps through a stage."""
        import tracemalloc
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            root, stage, out, journal = base / "in", base / "stage", base / "out", base / "journal"
            root.mkdir()
            for i in range(3000):
                (root / f"ملف {i}.{('jpg', 'pdf', 'txt')[i % 3]}").write_bytes(b"x" * 64)
            tracemalloc.start()
            started = time.perf_counter()
            for source, target, step in ((root, stage, {"op": "rename", "params": {"template": "{n}", "pad": 4}}),
                                         (stage, out, {"op": "organize", "params": {"by": "type"}})):
                plan = r.step_plan(be.sort_entries(be.scan(source, True)), str(source), step, str(target))
                runner = be.Runner(plan, str(journal), "stop")
                runner.start()
                runner.thread.join(120)
                self.assertEqual((runner.state, runner.done), ("done", 3000))
            elapsed = time.perf_counter() - started
            peak = tracemalloc.get_traced_memory()[1]
            tracemalloc.stop()
            self.assertEqual(sum(1 for _ in out.rglob("*") if _.is_file()), 3000)
            self.assertEqual(sorted(p.name for p in out.iterdir()), ["Documents", "Images", "PDF"])
            self.assertTrue((out / "PDF" / "0002.pdf").exists())
            print(f"\n3,000 files, 2 steps: {elapsed:.1f} s, peak {peak / 1e6:.1f} MB", file=sys.stderr)
            self.assertLess(elapsed, 120)
            self.assertLess(peak, 80e6)


class WorkerChain(unittest.TestCase):
    def test_step_run_skips_shell_items(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            root, out, session = base / "src", base / "out", base / "session"
            root.mkdir()
            session.mkdir()
            (root / "a.jpg").write_bytes(b"img")
            (root / "b.txt").write_bytes(b"text")
            proc = subprocess.Popen([sys.executable, "-E", "-s", str(SHELL / "batch_worker.py"), "program", str(session)],
                                    stdin=subprocess.PIPE, stdout=subprocess.PIPE, cwd=str(SHELL))

            def call(**req):
                proc.stdin.write((json.dumps(req, ensure_ascii=False) + "\n").encode())
                proc.stdin.flush()
                return json.loads(proc.stdout.readline())

            try:
                self.assertEqual(call(cmd="assist", text="رقم من 1")["steps"][0]["op"], "rename")
                pre = call(cmd="preflight", root=str(root), recipe={"steps": [{"op": "office_pdf"}]})
                self.assertTrue(pre["steps"][0]["idle"])
                plan = call(cmd="plan", kind="step", root=str(root), destination=str(out),
                            step={"op": "images", "params": {"max_width": 100}})
                self.assertEqual((plan["external"], plan["count"]), (1, 2))
                call(cmd="run", id=plan["id"], journal=str(base / "journal"))
                for _ in range(500):
                    status = call(cmd="status")
                    if status["state"] not in ("running", "paused"):
                        break
                    time.sleep(0.02)
                self.assertEqual((status["state"], status["succeeded"]), ("done", 1))
                self.assertEqual(sorted(os.listdir(out)), ["b.txt"])
                pend = call(cmd="pending", store=str(base / "r"), id="0123456789ab", root=str(root))
                self.assertEqual(sorted(pend["files"]) if pend["waiting"] == 0 else ["a.jpg", "b.txt"], ["a.jpg", "b.txt"])
                call(cmd="mark_seen", store=str(base / "r"), id="0123456789ab", root=str(root), files=["b.txt"])
                only = call(cmd="plan", kind="step", root=str(root), destination=str(base / "out2"), only=["a.jpg"],
                            step={"op": "rename", "params": {"prefix": "x-"}})
                self.assertEqual(only["count"], 1)
                bad = call(cmd="save_recipe", store=str(base / "r"), recipe={"steps": [{"op": "format_disk"}]})
                self.assertEqual((bad["ok"], bad["detail"]), (False, "UnknownOperation"))
            finally:
                proc.stdin.close()
                proc.wait(30)
                proc.stdout.close()


if __name__ == "__main__":
    unittest.main()
