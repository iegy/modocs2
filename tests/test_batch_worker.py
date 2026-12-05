import json
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

SHELL = Path(__file__).resolve().parents[1] / "src" / "windows" / "shell"


class WorkerProtocol(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        base = Path(self.tmp.name)
        self.root, self.out, self.journal, session = base / "src", base / "out", base / "journal", base / "session"
        self.root.mkdir()
        session.mkdir()
        for i in range(5):
            (self.root / f"صورة {i}.jpg").write_bytes(bytes([i % 2]) * 100)
        self.proc = subprocess.Popen([sys.executable, "-E", "-s", str(SHELL / "batch_worker.py"), "program", str(session)],
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, cwd=str(SHELL))

    def tearDown(self):
        self.proc.stdin.close()
        self.proc.wait(30)
        self.proc.stdout.close()
        self.tmp.cleanup()

    def call(self, **req):
        self.proc.stdin.write((json.dumps(req) + "\n").encode())
        self.proc.stdin.flush()
        return json.loads(self.proc.stdout.readline())

    def finish(self):
        for _ in range(500):
            status = self.call(cmd="status")
            if status["state"] not in ("running", "paused"):
                return status
            time.sleep(0.02)
        self.fail("job did not finish")

    def test_plan_run_history_undo(self):
        bad = self.call(cmd="plan", kind="rename", root=str(self.root / "missing"))
        self.assertEqual((bad["ok"], bad["detail"]), (False, "SourceNotFolder"))
        plan = self.call(cmd="plan", kind="rename", root=str(self.root), mode="inplace",
                         rules={"template": "رحلة-{n}", "numbering": {"pad": 2, "digits": "arabic"}})
        self.assertTrue(plan["ok"])
        self.assertEqual(plan["summary"], {"ok": 5})
        items = json.loads(Path(plan["plan_file"]).read_text(encoding="utf-8"))["items"]
        self.assertEqual(Path(items[0]["target"]).name, "رحلة-٠١.jpg")
        self.assertTrue(Path(plan["plan_file"]).is_file())
        refused = self.call(cmd="run", id=plan["id"], journal=str(self.journal))
        self.assertEqual(refused["detail"], "ConfirmationRequired")
        started = self.call(cmd="run", id=plan["id"], journal=str(self.journal), confirmed=True)
        self.assertTrue(started["ok"])
        finished = self.finish()
        self.assertEqual((finished["state"], finished["succeeded"], finished["failed"]), ("done", 5, 0))
        self.assertNotIn("outcomes", finished)
        report = json.loads(Path(finished["report"]).read_text(encoding="utf-8"))
        self.assertEqual([o["outcome"] for o in report], ["done"] * 5)
        self.assertEqual(self.call(cmd="status")["report"], finished["report"])
        self.assertEqual(sorted(p.name for p in self.root.iterdir())[0], "رحلة-٠١.jpg")
        again = self.call(cmd="run", id=plan["id"], journal=str(self.journal), confirmed=True)
        self.assertEqual(again["detail"], "PlanChanged")
        runs = self.call(cmd="history", journal=str(self.journal))["runs"]
        self.assertEqual([r["count"] for r in runs], [5])
        self.assertEqual(self.call(cmd="undo", journal=str(self.journal), id=runs[0]["id"])["restored"], 5)
        self.assertEqual(sorted(p.name for p in self.root.iterdir())[0], "صورة 0.jpg")
        # After a run, a duplicate search reports its own result, not the run's.
        self.assertTrue(self.call(cmd="duplicates", root=str(self.root))["ok"])
        found = self.finish()
        self.assertEqual((found["job"], found["groups"]), ("duplicates", 2))

    def test_duplicates_job(self):
        started = self.call(cmd="duplicates", root=str(self.root))
        self.assertTrue(started["ok"])
        finished = self.finish()
        self.assertEqual((finished["groups"], finished["reclaimable"]), (2, 300))
        result = json.loads(Path(finished["report"]).read_text(encoding="utf-8"))
        self.assertEqual([len(g["files"]) for g in result["groups"]], [3, 2])
        self.assertEqual(len(list(self.root.iterdir())), 5)


if __name__ == "__main__":
    unittest.main()
