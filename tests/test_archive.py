import hashlib
import io
import os
import sys
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src" / "windows" / "shell"))

import archive as ar  # noqa: E402

FIXTURES = ROOT / "tests" / "fixtures" / "archive"
try:
    ar._lib()
    READY = True
except ar.ArchiveError:
    READY = False


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def tree(folder):
    folder = Path(folder)
    return {p.relative_to(folder).as_posix(): (digest(p) if p.is_file() else None)
            for p in sorted(folder.rglob("*"))}


class Names(unittest.TestCase):
    def test_unsafe_names_are_refused(self):
        for name in ("../evil.txt", "a/../../evil.txt", "/abs.txt", "\\abs.txt", "C:/x.txt", "c:x.txt",
                     "con.txt", "dir/NUL", "lpt1", "a/b:c", "end.", "end ", "", "a\x01b", "x" * 1100):
            self.assertIsNone(ar.safe_parts(name), name)
        self.assertEqual(ar.safe_parts("./مجلد\\ملف.txt"), ["مجلد", "ملف.txt"])
        self.assertEqual(ar.safe_parts("a//b/./c"), ["a", "b", "c"])

    def test_missing_library_is_reported(self):
        import subprocess
        env = dict(os.environ, LIBARCHIVE=str(Path(tempfile.gettempdir(), "no-such-archive.dll")))
        code = ("import sys; sys.path.insert(0, sys.argv[1]); import archive\n"
                "try:\n    archive._lib()\nexcept archive.ArchiveError as e:\n    print(e)")
        result = subprocess.run([sys.executable, "-c", code, str(ROOT / "src" / "windows" / "shell")],
                                capture_output=True, text=True, env=env)
        self.assertEqual(result.stdout.strip(), "ArchiveLibraryMissing", result.stderr)


@unittest.skipUnless(READY or os.environ.get("MODOCS_REQUIRE_ARCHIVE"), "libarchive and libarchive-c are needed")
class Archives(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.src = self.root / "مصدر"
        (self.src / "تقارير" / "فرعي").mkdir(parents=True)
        (self.src / "تقارير" / "ملخص 2026.txt").write_text("نص عربي\nArabic text\n" * 50, encoding="utf-8")
        (self.src / "تقارير" / "فرعي" / "data.bin").write_bytes(os.urandom(70000))
        (self.src / "صورة.png").write_bytes(b"\x89PNG\r\n\x1a\n" + os.urandom(3000))
        self.items = [{"source": str(self.src / "تقارير")}, {"source": str(self.src / "صورة.png")}]
        self.out = self.root / "out"
        self.out.mkdir()

    def tearDown(self):
        self.tmp.cleanup()

    def assertNoLeftovers(self, folder):
        left = [p.name for p in Path(folder).iterdir() if p.name.startswith((".mo-extract-", "."))]
        self.assertEqual(left, [], "no private work files are left behind")

    def test_round_trip_every_writable_format(self):
        expected = {"تقارير": None, "تقارير/فرعي": None,
                    "تقارير/فرعي/data.bin": digest(self.src / "تقارير" / "فرعي" / "data.bin"),
                    "تقارير/ملخص 2026.txt": digest(self.src / "تقارير" / "ملخص 2026.txt"),
                    "صورة.png": digest(self.src / "صورة.png")}
        for kind in ("zip", "7z", "tar", "tar.gz"):
            target = self.root / ("أرشيف" + ar.WRITABLE[kind][2])
            report = ar.create(target, self.items, kind, level=9)
            self.assertEqual(report["entries"], 5, kind)
            listing = ar.describe(target)
            self.assertEqual(listing["format"], kind)
            self.assertTrue(listing["writable"])
            self.assertEqual(sorted(e["name"].rstrip("/") for e in listing["entries"]), sorted(expected), kind)
            done = ar.extract(target, self.out)
            self.assertTrue(Path(done["folder"]).name.startswith("أرشيف"), kind)  # the archive name without its extension
            self.assertEqual(tree(done["folder"]), expected, kind)
            self.assertEqual(done["skipped"], [])
            self.assertEqual(ar.test(target)["files"], 3)
            self.assertNoLeftovers(self.out)
            self.assertNoLeftovers(self.root)
        second = ar.extract(self.root / "أرشيف.zip", self.out)
        self.assertTrue(Path(second["folder"]).name.endswith("(5)"), "an existing folder is never merged into")

    def test_zip_names_are_utf8_and_levels_change_size(self):
        stored, packed = self.root / "stored.zip", self.root / "packed.zip"
        ar.create(stored, self.items, "zip", level=0)
        ar.create(packed, self.items, "zip", level=9)
        with zipfile.ZipFile(stored) as z:
            info = z.getinfo("تقارير/ملخص 2026.txt")
            self.assertTrue(info.flag_bits & 0x800, "UTF-8 name flag set for Arabic names")
            self.assertEqual(info.compress_type, zipfile.ZIP_STORED)
            self.assertEqual(z.read(info), (self.src / "تقارير" / "ملخص 2026.txt").read_bytes())
        self.assertLess(packed.stat().st_size, stored.stat().st_size)
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.create(self.root / "x.zip", self.items, "zip", level=12)
        self.assertEqual(str(raised.exception), "BadLevel")

    def test_failed_write_closes_and_removes_the_private_file(self):
        # libarchive keeps its own file open after a failed write (on Windows
        # that file can then not be removed), so MoDocs writes through a file
        # it owns: a full disk surfaces as OSError and nothing is left behind.
        real_open = open

        class FullDisk(io.RawIOBase):
            def __init__(self, path):
                self.inner = real_open(path, "xb")

            def writable(self):
                return True

            def write(self, data):
                raise OSError(28, "No space left on device")

            def close(self):
                self.inner.close()
                super().close()

        ar.open = lambda path, mode="r", *rest, **named: FullDisk(path) if mode == "xb" else real_open(path, mode, *rest, **named)
        try:
            with self.assertRaises(OSError) as raised:
                ar.create(self.root / "full.zip", self.items, "zip")
        finally:
            del ar.open
        self.assertEqual(raised.exception.errno, 28)
        self.assertEqual(sorted(p.name for p in self.root.iterdir() if p.is_file()), [])

    def test_standalone_gzip_is_one_logical_file(self):
        target = self.root / "ملخص.txt.gz"
        ar.create(target, [{"source": str(self.src / "تقارير" / "ملخص 2026.txt")}], "gz", level=6)
        listing = ar.describe(target)
        self.assertEqual(listing["format"], "gz")
        self.assertFalse(listing["writable"])
        self.assertEqual([e["name"] for e in listing["entries"]], ["ملخص.txt"])
        done = ar.extract(target, self.out)
        self.assertEqual(tree(done["folder"]), {"ملخص.txt": digest(self.src / "تقارير" / "ملخص 2026.txt")})
        import gzip
        self.assertEqual(gzip.decompress(target.read_bytes()), (self.src / "تقارير" / "ملخص 2026.txt").read_bytes())
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.create(self.root / "two.gz", self.items, "gz")
        self.assertEqual(str(raised.exception), "OneFileOnly")
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.update(target, {"remove": ["ملخص.txt"]})
        self.assertEqual(str(raised.exception), "Unsupported")

    def test_zip_aes_password(self):
        target = self.root / "سري.zip"
        ar.create(target, self.items, "zip", passphrase="كلمة-سر 2026")
        with zipfile.ZipFile(target) as z:
            self.assertTrue(all(i.flag_bits & 1 and i.compress_type == 99 for i in z.infolist() if not i.is_dir()),
                            "WinZip AES on every file")
        listing = ar.describe(target)
        self.assertTrue(listing["encrypted"])
        for password, code in ((None, "PasswordNeeded"), ("خطأ", "WrongPassword")):
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.extract(target, self.out, passphrase=password)
            self.assertEqual(str(raised.exception), code)
            self.assertNoLeftovers(self.out)
            self.assertEqual(list(self.out.iterdir()), [])
        done = ar.extract(target, self.out, passphrase="كلمة-سر 2026")
        self.assertEqual(len([p for p in Path(done["folder"]).rglob("*") if p.is_file()]), 3)
        for kind in ("7z", "tar", "tar.gz"):
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.create(self.root / ("x" + ar.WRITABLE[kind][2]), self.items, kind, passphrase="x")
            self.assertEqual(str(raised.exception), "EncryptionUnsupported", kind)

    def test_rar_browse_and_extract(self):
        listing = ar.describe(FIXTURES / "rar4-links.rar")
        self.assertEqual(listing["format"], "rar")
        self.assertFalse(listing["writable"])
        kinds = {e["name"]: e["kind"] for e in listing["entries"]}
        self.assertEqual(kinds["testlink"], "link")
        self.assertEqual(kinds["testdir"], "dir")
        done = ar.extract(FIXTURES / "rar4-links.rar", self.out)
        self.assertEqual(sorted(tree(done["folder"])), ["test.txt", "testdir", "testdir/test.txt", "testemptydir"])
        self.assertEqual((Path(done["folder"]) / "test.txt").read_bytes(), b"test text document\r\n")
        self.assertEqual(done["skipped"], [{"name": "testlink", "reason": "link"}], "links are never written")

        done = ar.extract(FIXTURES / "rar5-unicode.rar", self.out)
        self.assertEqual(sorted(tree(done["folder"])), ["👋🌎.txt"])
        self.assertEqual(sorted(s["reason"] for s in done["skipped"]), ["link", "link"])

        listing = ar.describe(FIXTURES / "rar5-solid.rar")
        self.assertGreater(len(listing["entries"]), 5)
        self.assertEqual(ar.test(FIXTURES / "rar5-solid.rar")["files"], len(listing["entries"]))
        partial = ar.extract(FIXTURES / "rar5-solid.rar", self.out, names=["test2.bin"])
        self.assertEqual(sorted(tree(partial["folder"])), ["test2.bin"])
        self.assertEqual(len((Path(partial["folder"]) / "test2.bin").read_bytes()), 4096)

        with self.assertRaises(ar.ArchiveError) as raised:
            ar.update(FIXTURES / "rar4-links.rar", {"remove": ["test.txt"]})
        self.assertEqual(str(raised.exception), "Unsupported")

    def test_encrypted_rar_is_refused_cleanly(self):
        self.assertTrue(ar.describe(FIXTURES / "rar4-encrypted.rar")["encrypted"])
        for password in (None, "password"):
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.extract(FIXTURES / "rar4-encrypted.rar", self.out, passphrase=password)
            self.assertIn(str(raised.exception), ("PasswordNeeded", "EncryptionUnsupported", "WrongPassword"))
        self.assertEqual(list(self.out.iterdir()), [])

    def test_hostile_zip_writes_only_safe_entries_inside(self):
        hostile = self.root / "hostile.zip"
        with zipfile.ZipFile(hostile, "w") as z:
            for name in ("../evil.txt", "/abs.txt", "C:/drive.txt", "con.txt", "ok/safe.txt", "OK/SAFE.txt", "a/../../up.txt"):
                z.writestr(name, b"x")
        done = ar.extract(hostile, self.out)
        self.assertEqual(sorted(tree(done["folder"])), ["ok", "ok/safe.txt"])
        reasons = {s["name"]: s["reason"] for s in done["skipped"]}
        self.assertEqual(reasons.pop("OK/SAFE.txt"), "duplicate", "names differing only in case collide on Windows")
        self.assertEqual(set(reasons.values()), {"unsafe"})
        self.assertEqual(len(reasons), 5)
        self.assertFalse((self.root / "evil.txt").exists() or (self.root / "up.txt").exists())
        self.assertFalse(any(e["safe"] for e in ar.describe(hostile)["entries"] if e["name"].startswith((".", "/", "C:", "con", "a/"))))

    def test_tar_links_and_devices_are_skipped(self):
        target = self.root / "links.tar"
        with tarfile.open(target, "w", format=tarfile.PAX_FORMAT) as t:
            data = b"real"
            info = tarfile.TarInfo("real.txt"); info.size = len(data); t.addfile(info, io.BytesIO(data))
            for name, kind, link in (("sym", tarfile.SYMTYPE, "/etc/passwd"), ("hard", tarfile.LNKTYPE, "real.txt"),
                                     ("fifo", tarfile.FIFOTYPE, "")):
                info = tarfile.TarInfo(name); info.type = kind; info.linkname = link; t.addfile(info)
        done = ar.extract(target, self.out)
        self.assertEqual(sorted(tree(done["folder"])), ["real.txt"])
        self.assertEqual(sorted((s["name"], s["reason"]) for s in done["skipped"]),
                         [("fifo", "other"), ("hard", "link"), ("sym", "link")])

    def test_bombs_and_entry_counts_are_bounded(self):
        bomb = self.root / "bomb.zip"
        with zipfile.ZipFile(bomb, "w", zipfile.ZIP_DEFLATED) as z:
            z.writestr("zeros.bin", b"\0" * (6 << 20))
        many = self.root / "many.zip"
        with zipfile.ZipFile(many, "w") as z:
            for i in range(30):
                z.writestr("f%02d.txt" % i, b"x")
        saved = ar.BOMB_FLOOR, ar.MAX_RATIO, ar.MAX_ENTRIES
        ar.BOMB_FLOOR, ar.MAX_RATIO, ar.MAX_ENTRIES = 1 << 20, 50, 20
        try:
            for path, code in ((bomb, "TooExpanded"), (many, "TooManyEntries")):
                with self.assertRaises(ar.ArchiveError) as raised:
                    ar.extract(path, self.out)
                self.assertEqual(str(raised.exception), code)
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.test(bomb)
            self.assertEqual(str(raised.exception), "TooExpanded")
        finally:
            ar.BOMB_FLOOR, ar.MAX_RATIO, ar.MAX_ENTRIES = saved
        self.assertEqual(list(self.out.iterdir()), [])

    def test_damaged_and_foreign_files(self):
        target = self.root / "good.zip"
        ar.create(target, self.items, "zip", level=6)
        data = bytearray(target.read_bytes())
        start = data.index(b"PK\x03\x04") + 30 + 40
        for i in range(start, start + 64):
            data[i] ^= 0x5A
        broken = self.root / "broken.zip"
        broken.write_bytes(bytes(data))
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.test(broken)
        self.assertEqual(str(raised.exception), "Damaged")
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.extract(broken, self.out)
        self.assertEqual(str(raised.exception), "Damaged")
        self.assertEqual(list(self.out.iterdir()), [])
        text = self.root / "plain.txt"
        text.write_text("not an archive")
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.describe(text)
        self.assertEqual(str(raised.exception), "NotAnArchive")

    def test_cancel_leaves_nothing(self):
        target = self.root / "a.zip"
        ar.create(target, self.items, "zip")
        calls = {"n": 0}

        def cancelled():
            calls["n"] += 1
            return calls["n"] > 3
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.extract(target, self.out, cancelled=cancelled)
        self.assertEqual(str(raised.exception), "Cancelled")
        self.assertEqual(list(self.out.iterdir()), [])
        calls["n"] = 0
        with self.assertRaises(ar.ArchiveError):
            ar.create(self.root / "b.7z", self.items, "7z", cancelled=cancelled)
        self.assertFalse((self.root / "b.7z").exists())
        self.assertNoLeftovers(self.root)

    def test_update_removes_renames_adds_and_keeps_the_original_on_failure(self):
        for kind, password in (("zip", None), ("7z", None), ("tar.gz", None), ("zip", "سر")):
            target = self.root / ("تعديل" + ar.WRITABLE[kind][2])
            if target.exists():
                target.unlink()
            ar.create(target, self.items, kind, passphrase=password)
            extra = self.root / "إضافة.txt"
            extra.write_text("جديد", encoding="utf-8")
            before = target.read_bytes()
            calls = {"n": 0}

            def cancelled():
                calls["n"] += 1
                return calls["n"] > 2
            with self.assertRaises(ar.ArchiveError):
                ar.update(target, {"remove": ["صورة.png"]}, passphrase=password, cancelled=cancelled)
            self.assertEqual(target.read_bytes(), before, "original kept byte for byte")
            self.assertNoLeftovers(self.root)
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.update(target, {"rename": {"صورة.png": "../x.png"}}, passphrase=password)
            self.assertEqual(str(raised.exception), "BadName")
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.update(target, {"rename": {"صورة.png": "تقارير"}}, passphrase=password)
            self.assertEqual(str(raised.exception), "NameTaken")
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.update(target, {"remove": ["لا يوجد"]}, passphrase=password)
            self.assertEqual(str(raised.exception), "EntryMissing")
            self.assertEqual(target.read_bytes(), before)

            ar.update(target, {"remove": ["صورة.png"], "rename": {"تقارير/فرعي": "بيانات"},
                               "add": [{"source": str(extra), "folder": "جديد"}]}, passphrase=password)
            listing = ar.describe(target, passphrase=password)
            self.assertEqual(listing["encrypted"], bool(password), kind)
            self.assertEqual(sorted(e["name"].rstrip("/") for e in listing["entries"]),
                             sorted(["تقارير", "بيانات", "بيانات/data.bin", "تقارير/ملخص 2026.txt", "جديد/إضافة.txt"]), kind)
            done = ar.extract(target, self.out, passphrase=password)
            self.assertEqual(digest(Path(done["folder"]) / "بيانات" / "data.bin"),
                             digest(self.src / "تقارير" / "فرعي" / "data.bin"), kind)
            self.assertEqual((Path(done["folder"]) / "جديد" / "إضافة.txt").read_text(encoding="utf-8"), "جديد")
            self.assertNoLeftovers(self.root)

    def test_stage_one_entry_for_a_tab(self):
        target = self.root / "a.7z"
        ar.create(target, self.items, "7z")
        folder = self.root / "stage"
        staged = ar.stage(target, "تقارير/ملخص 2026.txt", folder)
        self.assertEqual(Path(staged).name, "ملخص 2026.txt")
        self.assertEqual(digest(staged), digest(self.src / "تقارير" / "ملخص 2026.txt"))
        for name, code in (("لا يوجد.txt", "EntryMissing"), ("تقارير/", "UnsafeEntry")):
            with self.assertRaises(ar.ArchiveError) as raised:
                ar.stage(target, name, folder)
            self.assertEqual(str(raised.exception), code)
        self.assertEqual(len(list(folder.iterdir())), 1, "failed stages are removed")

    def test_existing_target_needs_replace(self):
        target = self.root / "a.zip"
        ar.create(target, self.items, "zip")
        with self.assertRaises(ar.ArchiveError) as raised:
            ar.create(target, self.items, "zip")
        self.assertEqual(str(raised.exception), "NameTaken")
        ar.create(target, [{"source": str(self.src / "صورة.png")}], "zip", replace=True)
        self.assertEqual([e["name"] for e in ar.describe(target)["entries"]], ["صورة.png"])

    def test_worker_runs_archive_jobs(self):
        import json
        import time
        import batch_worker
        session = self.root / "session"
        session.mkdir()
        worker = batch_worker.Worker(session)

        def run(**req):
            worker.handle(dict(req, cmd="archive"))
            for _ in range(400):
                status = worker.handle({"cmd": "status"})
                if status["state"] != "running":
                    return status
                time.sleep(0.02)
            self.fail("archive job did not finish")

        target = self.root / "w.zip"
        status = run(op="create", target=str(target), items=self.items, kind="zip", level=6, password="سر")
        self.assertEqual((status["job"], status["state"]), ("archive", "done"))
        details = json.loads(Path(status["report"]).read_text(encoding="utf-8"))
        self.assertEqual((details["op"], details["entries"]), ("create", 5))
        status = run(op="describe", path=str(target))
        listing = json.loads(Path(status["report"]).read_text(encoding="utf-8"))
        self.assertTrue(listing["encrypted"])
        status = run(op="extract", path=str(target), destination=str(self.out), password="خطأ")
        self.assertEqual((status["state"], status["error"]), ("failed", "WrongPassword"))
        status = run(op="extract", path=str(target), destination=str(self.out), password="سر", names=["صورة.png"])
        self.assertEqual(status["state"], "done")
        folder = Path(json.loads(Path(status["report"]).read_text(encoding="utf-8"))["folder"])
        self.assertEqual(sorted(tree(folder)), ["صورة.png"])
        with self.assertRaises(batch_worker.be.BatchError):  # unknown operations never start a job
            worker.handle({"cmd": "archive", "op": "nothing"})
        self.assertEqual(worker.handle({"cmd": "status"})["state"], "done", "the previous job's state is kept")


if __name__ == "__main__":
    unittest.main()
