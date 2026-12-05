"""R11 PDF page organization, annotations, history and protected publication."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
SHELL = ROOT / "src/windows/shell"
FIXTURE = ROOT / "tests/fixtures/windows-writer/print-range-eight-pages.pdf"

try:
    import pypdfium2 as pdfium
except ImportError:  # The Windows package pins it; CI installs the same release.
    pdfium = None

if pdfium:
    sys.path[:0] = [str(SHELL), str(ROOT / "src/foundation")]
    import pdf_pages


def labels(doc):
    found = []
    for index in range(len(doc)):
        page = doc[index]
        text = page.get_textpage()
        found.append(int(text.get_text_range().rsplit("Page ", 1)[1]))
        text.close()
        page.close()
    return found


@unittest.skipIf(pdfium is None, "pypdfium2 is not installed")
class PdfPagesTest(unittest.TestCase):
    def setUp(self):
        self.doc = pdfium.PdfDocument(FIXTURE.read_bytes())

    def tearDown(self):
        self.doc.close()

    def test_move_delete_rotate_and_guards(self):
        pdf_pages.move(self.doc, [6, 5], 1)
        self.assertEqual(labels(self.doc), [1, 6, 7, 2, 3, 4, 5, 8])
        pdf_pages.delete(self.doc, [0, 7])
        self.assertEqual(labels(self.doc), [6, 7, 2, 3, 4, 5])
        pdf_pages.rotate(self.doc, [0, 2], 90)
        pdf_pages.rotate(self.doc, [0], -90)
        self.assertEqual([p["rotation"] for p in pdf_pages.describe(self.doc)], [0, 0, 90, 0, 0, 0])
        for bad in ([], [0, 0], [6], [-1], ["1"], [True]):
            with self.assertRaises(ValueError):
                pdf_pages.rotate(self.doc, bad, 90)
        with self.assertRaises(ValueError):
            pdf_pages.rotate(self.doc, [0], 45)
        with self.assertRaises(ValueError):
            pdf_pages.delete(self.doc, list(range(6)))
        with self.assertRaises(ValueError):
            pdf_pages.move(self.doc, [0, 1], 5)

    def test_insert_extract_split(self):
        other = pdfium.PdfDocument(FIXTURE.read_bytes())
        pdf_pages.insert(self.doc, other, 8)
        other.close()
        self.assertEqual(len(self.doc), 16)
        part = pdf_pages.extract(self.doc, [9, 3])
        self.assertEqual(labels(part), [2, 4])
        part.close()
        self.assertEqual(pdf_pages.split_ranges(self.doc, [[0, 1], [15, 15]]), [[0, 1], [15]])
        for bad in ([], [[1, 0]], [[0, 16]], [[0]], [["0", 1]]):
            with self.assertRaises(ValueError):
                pdf_pages.split_ranges(self.doc, bad)

    def test_annotations_survive_save_and_removal(self):
        self.assertEqual(pdf_pages.highlight(self.doc, 2, 0, 20, "green"), 1)
        pdf_pages.note(self.doc, 2, 100, 700, "ملاحظة عربية — English note")
        saved = pdfium.PdfDocument(pdf_pages.to_bytes(self.doc))
        self.assertEqual(pdf_pages.annotations(saved, 2), [
            dict(kind="highlight", contents=""), dict(kind="note", contents="ملاحظة عربية — English note")])
        pdf_pages.remove_annotation(saved, 2, 0)
        self.assertEqual([a["kind"] for a in pdf_pages.annotations(saved, 2)], ["note"])
        saved.close()
        for args in ((2, 5, 5), (2, 0, 10**6), (9, 0, 2)):
            with self.assertRaises(ValueError):
                pdf_pages.highlight(self.doc, *args)
        for args in ((2, 100, 700, ""), (2, 100, 700, "x" * 5000), (2, 10**5, 1, "x")):
            with self.assertRaises(ValueError):
                pdf_pages.note(self.doc, *args)

    def test_history_is_bounded_and_restores_exact_states(self):
        history = pdf_pages.History()
        for _ in range(pdf_pages.MAX_HISTORY + 5):
            history.checkpoint(self.doc)
            pdf_pages.rotate(self.doc, [0], 90)
        self.assertEqual(len(history.undo), pdf_pages.MAX_HISTORY)
        self.doc = history.step(self.doc, True)
        self.assertEqual(pdf_pages.describe(self.doc)[0]["rotation"], (90 * (pdf_pages.MAX_HISTORY + 4)) % 360)
        self.doc = history.step(self.doc, False)
        self.assertEqual(pdf_pages.describe(self.doc)[0]["rotation"], (90 * (pdf_pages.MAX_HISTORY + 5)) % 360)


@unittest.skipIf(pdfium is None, "pypdfium2 is not installed")
class PdfWorkerProtocolTest(unittest.TestCase):
    def test_worker_edits_publish_and_protect_original(self):
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            session = work / "session"
            session.mkdir()
            source = work / "source.pdf"
            shutil.copy(FIXTURE, source)
            original = source.read_bytes()
            (work / "worker.py").write_text("def contain_process_tree():\n    pass\n")
            requests = [
                dict(path=str(source), page=0, zoom=100),
                dict(cmd="rotate", pages=[0], delta=90),
                dict(cmd="move", pages=[7], to=0),
                dict(cmd="highlight", page=1, start=0, end=12),
                dict(cmd="note", page=1, px=100, py=100, width=816, height=1056, text="ملاحظة"),
                dict(cmd="undo"), dict(cmd="redo"),
                dict(cmd="delete", pages=list(range(8))),
                dict(cmd="describe"),
                dict(cmd="split", ranges=[[0, 1], [2, 7]], paths_out=[str(work / "a.pdf"), str(work / "b.pdf")]),
                dict(cmd="save", path_out=str(work / "out.pdf")),
                dict(cmd="save", path_out=str(work / "out.pdf")),
                dict(cmd="save", path_out=str(source)),
                dict(cmd="thumbnail", page=0),
            ]
            env = dict(os.environ, PYTHONPATH=os.pathsep.join([str(work), str(SHELL), str(ROOT / "src/foundation")]))
            run = subprocess.run([sys.executable, "-B", str(SHELL / "pdf_view.py"), "x", str(session)],
                                 input="\n".join(map(json.dumps, requests)) + "\n", capture_output=True,
                                 text=True, env=env, cwd=work, timeout=120)
            replies = [json.loads(line) for line in run.stdout.splitlines()]
            self.assertEqual(len(replies), len(requests), run.stderr)
            ok = [reply["ok"] for reply in replies]
            self.assertEqual(ok, [True] * 7 + [False, True, True, True, False, False, True])
            self.assertEqual(replies[7]["error"], "ValueError")
            self.assertEqual(replies[8]["pages"][0]["rotation"], 0)
            self.assertEqual(replies[8]["pages"][1]["annotations"], 2)
            self.assertEqual(len(replies[10]["digest"]), 64)
            self.assertEqual(source.read_bytes(), original, "the opened original is never rewritten")
            out = pdfium.PdfDocument(str(work / "out.pdf"))
            self.assertEqual(labels(out), [8, 1, 2, 3, 4, 5, 6, 7])
            self.assertEqual(pdf_pages.describe(out)[1]["rotation"], 90)
            out.close()
            for name, expected in (("a.pdf", [8, 1]), ("b.pdf", [2, 3, 4, 5, 6, 7])):
                part = pdfium.PdfDocument(str(work / name))
                self.assertEqual(labels(part), expected)
                part.close()
            self.assertTrue((session / "thumb.bmp").stat().st_size > 54)

    def test_malformed_input_is_rejected(self):
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            session = work / "session"
            session.mkdir()
            broken = work / "broken.pdf"
            broken.write_bytes(FIXTURE.read_bytes()[:400])
            (work / "worker.py").write_text("def contain_process_tree():\n    pass\n")
            env = dict(os.environ, PYTHONPATH=os.pathsep.join([str(work), str(SHELL), str(ROOT / "src/foundation")]))
            run = subprocess.run([sys.executable, "-B", str(SHELL / "pdf_view.py"), "x", str(session)],
                                 input=json.dumps(dict(path=str(broken), page=0, zoom=100)) + "\n",
                                 capture_output=True, text=True, env=env, cwd=work, timeout=60)
            reply = json.loads(run.stdout.splitlines()[0])
            self.assertFalse(reply["ok"])
            with self.assertRaises(ValueError):
                pdf_pages.open_input(str(broken.with_suffix(".txt")))


if __name__ == "__main__":
    unittest.main()
