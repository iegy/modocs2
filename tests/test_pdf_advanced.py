"""R12 advanced PDF: protection, cleaning, stamps, true redaction, forms,
signature preparation, comparison and sensitive-text discovery."""
import ctypes
import io
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SHELL = ROOT / "src/windows/shell"
FIXTURE = ROOT / "tests/fixtures/windows-writer/print-range-eight-pages.pdf"

try:
    import pikepdf
    import pypdfium2 as pdfium
    import pypdfium2.raw as raw
except ImportError:  # The Windows package pins both; CI installs the same releases.
    pikepdf = None

if pikepdf:
    sys.path[:0] = [str(SHELL), str(ROOT / "src/foundation")]
    import pdf_advanced
    import pdf_pages
    import pdf_secure


def page_text(doc, index):
    page = doc[index]
    text = page.get_textpage()
    try:
        return text.get_text_range()
    finally:
        text.close()
        page.close()


def all_stream_bytes(data):
    """Every decoded stream and string in the file, independent of PDFium."""
    chunks = []
    with pikepdf.open(io.BytesIO(data)) as pdf:
        for obj in pdf.objects:
            if isinstance(obj, pikepdf.Stream):
                try:
                    chunks.append(obj.read_bytes())
                except pikepdf.PdfError:
                    chunks.append(obj.read_raw_bytes())
            elif isinstance(obj, pikepdf.Dictionary):
                chunks.append(repr(obj).encode("utf-8", "replace"))
    return b"\n".join(chunks)


def text_pdf(lines):
    """A one-page PDF with real (extractable) text, one line per entry."""
    doc = pdfium.PdfDocument.new()
    page = doc.new_page(612, 792)
    font = pdf_advanced._Font(doc)
    try:
        for row, line in enumerate(lines):
            obj = raw.FPDFPageObj_CreateTextObj(doc.raw, font.handle, ctypes.c_float(14))
            raw.FPDFText_SetText(obj, pdf_advanced.wide(line))
            raw.FPDFPageObj_Transform(obj, 1, 0, 0, 1, 72, 700 - row * 40)
            raw.FPDFPage_InsertObject(page.raw, obj)
        raw.FPDFPage_GenerateContent(page.raw)
    finally:
        font.close()
        page.close()
    data = pdf_pages.to_bytes(doc)
    doc.close()
    return data


def form_pdf():
    pdf = pikepdf.new()
    pdf.add_blank_page(page_size=(612, 792))
    helv = pdf.make_indirect(pikepdf.Dictionary(Type=pikepdf.Name.Font, Subtype=pikepdf.Name.Type1,
                                                BaseFont=pikepdf.Name.Helvetica))
    text = pdf.make_indirect(pikepdf.Dictionary(
        Type=pikepdf.Name.Annot, Subtype=pikepdf.Name.Widget, FT=pikepdf.Name.Tx, T=pikepdf.String("name"),
        Rect=[72, 700, 300, 724], DA=pikepdf.String("/Helv 12 Tf 0 g"), F=4, V=pikepdf.String("")))
    on = pdf.make_stream(b"0 0 1 rg 2 2 16 16 re f")
    off = pdf.make_stream(b"")
    for stream in (on, off):
        stream.Type, stream.Subtype, stream.BBox = pikepdf.Name.XObject, pikepdf.Name.Form, [0, 0, 20, 20]
    box = pdf.make_indirect(pikepdf.Dictionary(
        Type=pikepdf.Name.Annot, Subtype=pikepdf.Name.Widget, FT=pikepdf.Name.Btn, T=pikepdf.String("agree"),
        Rect=[72, 650, 92, 670], F=4, V=pikepdf.Name.Off, AS=pikepdf.Name.Off,
        AP=pikepdf.Dictionary(N=pikepdf.Dictionary(Yes=on, Off=off))))
    pdf.pages[0].obj.Annots = pikepdf.Array([text, box])
    pdf.Root.AcroForm = pikepdf.Dictionary(Fields=[text, box], DA=pikepdf.String("/Helv 12 Tf 0 g"),
                                           DR=pikepdf.Dictionary(Font=pikepdf.Dictionary(Helv=helv)))
    buffer = io.BytesIO()
    pdf.save(buffer)
    return buffer.getvalue()


@unittest.skipIf(pikepdf is None, "pikepdf/pypdfium2 are not installed")
class SecurityTest(unittest.TestCase):
    def test_password_protect_unlock_and_wrong_password(self):
        data = pdf_secure.finalize(FIXTURE.read_bytes(), password="سر-123")
        with self.assertRaises(pdf_secure.PasswordRequired):
            pdf_secure.unlock(data)
        with self.assertRaises(pdf_secure.PasswordRequired):
            pdf_secure.unlock(data, "wrong")
        plain, state = pdf_secure.unlock(data, "سر-123")
        self.assertTrue(state["encrypted"] and state["editable"])
        with pikepdf.open(io.BytesIO(data), password="سر-123") as pdf:
            self.assertTrue(pdf.is_encrypted)
            self.assertEqual(pdf.encryption.R, 6)
        doc = pdf_pages.load(plain)
        self.assertEqual(len(doc), 8)
        doc.close()
        unprotected = pdf_secure.finalize(plain)
        with pikepdf.open(io.BytesIO(unprotected)) as pdf:
            self.assertFalse(pdf.is_encrypted)

    def test_owner_restrictions_are_respected(self):
        with pikepdf.open(FIXTURE) as pdf:
            buffer = io.BytesIO()
            pdf.save(buffer, encryption=pikepdf.Encryption(owner="owner-secret", user="", R=6,
                                                           allow=pikepdf.Permissions(modify_other=False)))
        data = buffer.getvalue()
        same, state = pdf_secure.unlock(data)
        self.assertFalse(state["editable"])
        self.assertEqual(same, data)
        _, owner = pdf_secure.unlock(data, "owner-secret")
        self.assertTrue(owner["editable"] and owner["owner"])

    def test_to_unicode_prefers_lowest_code_point(self):
        cmap = {0x06F8: 7, 0x0668: 7, 0x41: 3, 0xA0: 9, 0x20: 9, 0x1F600: 11, 0x42: 4}
        data = pdf_secure._to_unicode(cmap, {3, 7, 9, 11}).decode("ascii")
        self.assertIn("<0007> <0668>", data)
        self.assertIn("<0009> <0020>", data)
        self.assertIn("<000B> <D83DDE00>", data)
        self.assertNotIn("06F8", data)
        self.assertNotIn("<0004>", data)

    def test_cleaning_and_compression(self):
        with pikepdf.open(FIXTURE) as pdf:
            pdf.docinfo["/Author"] = "Private Person"
            with pdf.open_metadata() as meta:
                meta["dc:creator"] = ["Private Person"]
            pdf.attachments["secret.txt"] = pikepdf.AttachedFileSpec(pdf, b"hidden attachment")
            pdf.Root.OpenAction = pikepdf.Dictionary(S=pikepdf.Name.JavaScript, JS=pikepdf.String("app.alert(1)"))
            buffer = io.BytesIO()
            pdf.save(buffer)
        data = buffer.getvalue()
        found = pdf_secure.scan(data)
        self.assertEqual(found["info"]["Author"], "Private Person")
        self.assertTrue(found["xmp"] and found["attachments"] == 1 and found["javascript"])
        clean = pdf_secure.finalize(data, compress=True, metadata=True, attachments=True, javascript=True)
        after = pdf_secure.scan(clean)
        self.assertEqual((after["info"], after["xmp"], after["attachments"], after["javascript"]), ({}, False, 0, False))
        self.assertFalse(b"Private Person" in all_stream_bytes(clean), "Private Person survived")
        self.assertFalse(b"hidden attachment" in all_stream_bytes(clean), "hidden attachment survived")


@unittest.skipIf(pikepdf is None, "pikepdf/pypdfium2 are not installed")
class StampAndRedactionTest(unittest.TestCase):
    def test_arabic_shaping_and_visual_order(self):
        self.assertEqual(pdf_advanced.visual("MoDocs"), "MoDocs")
        shaped = pdf_advanced.visual("سري")
        self.assertEqual(shaped, "\uFEF1\uFEAE\uFEB3")  # isolated ya, final ra, initial seen (visual order)
        self.assertEqual(pdf_advanced.visual("\u0644\u0627"), "\uFEFB")
        mixed = pdf_advanced.visual("سري MoDocs")
        self.assertEqual(mixed, "MoDocs \uFEF1\uFEAE\uFEB3")  # RTL paragraph: Arabic word is rightmost

    def test_watermark_and_numbers_are_real_text(self):
        doc = pdf_pages.load(FIXTURE.read_bytes())
        pdf_pages.rotate(doc, [1], 90)
        pdf_advanced.watermark(doc, list(range(8)), "CONFIDENTIAL", opacity=0.3)
        pdf_advanced.number_pages(doc, list(range(8)), "n-of", "arabic", "bottom-center")
        data = pdf_secure.finalize(pdf_pages.to_bytes(doc))
        doc.close()
        out = pdfium.PdfDocument(data)
        self.assertIn("CONFIDENTIAL", page_text(out, 0))
        self.assertIn("٣ / ٨", page_text(out, 2))
        with self.assertRaises(ValueError):
            pdf_advanced.watermark(out, [0], "x" * 500)
        with self.assertRaises(ValueError):
            pdf_advanced.number_pages(out, [0], "bogus")
        out.close()
        with pikepdf.open(io.BytesIO(data)) as pdf:
            alphas = {round(float(state.get("/ca", 1)), 2) for state in pdf.pages[0].Resources.ExtGState.values()}
        self.assertIn(0.3, alphas)

    def test_true_redaction_removes_text_from_file(self):
        data = text_pdf(["Public heading", "Secret code 4417", "Footer stays"])
        doc = pdf_pages.load(data)
        text = page_text(doc, 0)
        start = text.index("Secret code 4417")
        rects = pdf_advanced.text_boxes(doc, 0, start, start + len("Secret code 4417"))
        pdf_advanced.redact(doc, 0, rects)
        saved = pdf_secure.finalize(pdf_pages.to_bytes(doc))
        doc.close()
        reopened = pdfium.PdfDocument(saved)
        after = page_text(reopened, 0)
        reopened.close()
        self.assertNotIn("Secret", after)
        self.assertNotIn("4417", after)
        self.assertIn("Public heading", after)
        self.assertIn("Footer stays", after)
        streams = all_stream_bytes(saved)
        self.assertFalse(b"Secret" in streams, "redacted word in file")
        self.assertFalse(b"4417" in streams, "redacted digits in file")
        if shutil.which("pdftotext"):
            with tempfile.TemporaryDirectory() as folder:
                path = Path(folder, "r.pdf")
                path.write_bytes(saved)
                extracted = subprocess.run(["pdftotext", str(path), "-"], capture_output=True, text=True).stdout
            self.assertNotIn("4417", extracted)
            self.assertIn("Footer stays", extracted)

    def test_redacting_one_word_keeps_the_rest_of_the_line_searchable(self):
        data = text_pdf(["Name: Mohammed account 4417 end"])
        doc = pdf_pages.load(data)
        text = page_text(doc, 0)
        start = text.index("4417")
        pdf_advanced.redact(doc, 0, pdf_advanced.text_boxes(doc, 0, start, start + 4))
        saved = pdf_secure.finalize(pdf_pages.to_bytes(doc))
        doc.close()
        reopened = pdfium.PdfDocument(saved)
        after = page_text(reopened, 0)
        reopened.close()
        self.assertNotIn("4417", after)
        self.assertIn("Name: Mohammed account", after)
        self.assertIn("end", after)
        self.assertFalse(b"4417" in all_stream_bytes(saved), "redacted digits in file")

    def test_embedded_fonts_are_shared_and_subset(self):
        doc = pdf_pages.load(FIXTURE.read_bytes())
        pdf_advanced.watermark(doc, list(range(8)), "نسخة مراجعة")
        pdf_advanced.number_pages(doc, list(range(8)), "page-n-of-ar", "arabic")
        full = pdf_pages.to_bytes(doc)
        doc.close()
        data = pdf_secure.finalize(full)
        self.assertLess(len(data), len(full) // 3)
        with pikepdf.open(io.BytesIO(data)) as pdf:
            files = {o.objgen for o in pdf.objects if isinstance(o, pikepdf.Dictionary) and "/FontFile2" in o
                     for o in [o.FontFile2]}
        self.assertEqual(len(files), 1)
        out = pdfium.PdfDocument(data)
        self.assertIn("٨", page_text(out, 0))
        out.close()

    def test_handwritten_stamp_is_upright_image_with_transparency(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder, "stamp.raw")
            width, height = 40, 20
            pixels = bytearray()
            for y in range(height):
                for x in range(width):
                    pixels += bytes((0, 0, 200, 255)) if y < 10 else bytes((0, 0, 0, 0))
            path.write_bytes(b"MOIMG1" + width.to_bytes(4, "little") + height.to_bytes(4, "little") + bytes(pixels))
            doc = pdf_pages.load(FIXTURE.read_bytes())
            pdf_advanced.stamp_image(doc, 0, [(100, 100), (300, 100), (100, 200)], path)
            data = pdf_secure.finalize(pdf_pages.to_bytes(doc))
            doc.close()
            with pikepdf.open(io.BytesIO(data)) as pdf:
                images = [x for x in pdf.pages[0].Resources.XObject.values() if x.get("/Subtype") == "/Image"]
                self.assertEqual(len(images), 1)
                self.assertIn("/SMask", images[0])
            path.write_bytes(b"MOIMG1" + (5000).to_bytes(4, "little") + (1).to_bytes(4, "little"))
            with self.assertRaises(ValueError):
                pdf_advanced.read_stamp(path)

    def test_sensitive_discovery_and_comments(self):
        data = text_pdf(["Mail: mo@example.com", "Mobile 01012345678", "ID 29001011234567", "Card 4111 1111 1111 1111",
                         "Not a card 1234 5678 9012 3456"])
        doc = pdf_pages.load(data)
        kinds = sorted(f["kind"] for f in pdf_advanced.sensitive(doc))
        self.assertEqual(kinds, ["card", "email", "national-id", "phone"])
        self.assertTrue(all("•" in f["sample"] for f in pdf_advanced.sensitive(doc)))
        pdf_pages.note(doc, 0, 300, 300, "Reviewer comment")
        self.assertEqual(pdf_advanced.comment_count(doc), 1)
        self.assertEqual(pdf_advanced.remove_comments(doc), 1)
        self.assertEqual(pdf_advanced.comment_count(doc), 0)
        doc.close()


@unittest.skipIf(pikepdf is None, "pikepdf/pypdfium2 are not installed")
class FormsSignatureCompareTest(unittest.TestCase):
    def test_fill_text_and_checkbox(self):
        doc = pdf_pages.load(form_pdf())
        found = {f["name"]: f for f in pdf_advanced.fields(doc)}
        self.assertEqual((found["name"]["kind"], found["agree"]["kind"], found["agree"]["checked"]), ("text", "checkbox", False))
        pdf_advanced.set_field(doc, 0, found["name"]["slot"], "Mohammed Hussein")
        pdf_advanced.set_field(doc, 0, found["agree"]["slot"], True)
        saved = pdf_secure.finalize(pdf_pages.to_bytes(doc))
        doc.close()
        again = pdf_pages.load(saved)
        found = {f["name"]: f for f in pdf_advanced.fields(again)}
        again.close()
        self.assertEqual(found["name"]["value"], "Mohammed Hussein")
        self.assertTrue(found["agree"]["checked"])
        with pikepdf.open(io.BytesIO(saved)) as pdf:
            self.assertEqual(str(pdf.Root.AcroForm.Fields[0].V), "Mohammed Hussein")

    @unittest.skipUnless(shutil.which("openssl"), "openssl CLI not available")
    def test_signature_placeholder_signs_and_is_read_back(self):
        prepared, ranges, start, end = pdf_secure.prepare_signature(FIXTURE.read_bytes(), 0, [72, 72, 272, 122], reason="Approval")
        self.assertEqual(ranges[0], 0)
        self.assertEqual(ranges[2] + ranges[3], len(prepared))
        with tempfile.TemporaryDirectory() as folder:
            folder = Path(folder)
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", str(folder / "k.pem"),
                            "-out", str(folder / "c.pem"), "-days", "2", "-subj", "/CN=MoDocs Test"], check=True, capture_output=True)
            (folder / "part.bin").write_bytes(prepared[:ranges[1]] + prepared[ranges[2]:])
            subprocess.run(["openssl", "cms", "-sign", "-binary", "-in", str(folder / "part.bin"), "-signer", str(folder / "c.pem"),
                            "-inkey", str(folder / "k.pem"), "-outform", "DER", "-out", str(folder / "s.der"), "-md", "sha256"],
                           check=True, capture_output=True)
            der = (folder / "s.der").read_bytes()
            signed = pdf_secure.embed_signature(prepared, start, end, der)
            doc = pdfium.PdfDocument(signed)
            sig = pdf_advanced.signatures(doc)
            doc.close()
            self.assertEqual(len(sig), 1)
            self.assertEqual(sig[0]["contents"], der)
            self.assertEqual(sig[0]["ranges"], ranges)
            self.assertEqual(sig[0]["subfilter"], "adbe.pkcs7.detached")
            self.assertEqual(sig[0]["reason"], "Approval")
            if shutil.which("pdfsig"):
                (folder / "signed.pdf").write_bytes(signed)
                report = subprocess.run(["pdfsig", str(folder / "signed.pdf")], capture_output=True, text=True).stdout
                self.assertIn("Signature is Valid", report)
        with self.assertRaises(ValueError):
            pdf_secure.embed_signature(prepared, start, end, b"\x30" * (pdf_secure.SIGNATURE_BYTES + 1))

    def test_compare_finds_text_and_visual_changes(self):
        left = pdf_pages.load(text_pdf(["Alpha beta gamma", "Same line"]))
        right = pdf_pages.load(text_pdf(["Alpha delta gamma", "Same line"]))
        result = pdf_advanced.compare(left, right)
        self.assertEqual(result["pages"][0]["status"], "changed")
        self.assertEqual(result["changes"][0]["before"], "beta")
        self.assertEqual(result["changes"][0]["after"], "delta")
        same = pdf_advanced.compare(left, left)
        self.assertEqual(same["pages"][0]["status"], "same")
        left.close()
        right.close()


@unittest.skipIf(pikepdf is None, "pikepdf/pypdfium2 are not installed")
class WorkerProtocolTest(unittest.TestCase):
    def run_worker(self, work, requests):
        import json
        import os
        session = Path(tempfile.mkdtemp(prefix="session-", dir=work))
        self.session = session
        (work / "worker.py").write_text("def contain_process_tree():\n    pass\n")
        env = dict(os.environ, PYTHONPATH=os.pathsep.join([str(work), str(SHELL), str(ROOT / "src/foundation")]))
        run = subprocess.run([sys.executable, "-B", str(SHELL / "pdf_view.py"), "x", str(session)],
                             input="\n".join(map(json.dumps, requests)) + "\n", capture_output=True,
                             text=True, env=env, cwd=work, timeout=180)
        replies = [json.loads(line) for line in run.stdout.splitlines()]
        self.assertEqual(len(replies), len(requests), run.stderr[-2000:])
        return replies

    def test_protected_open_redact_watermark_and_protected_save(self):
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            source = work / "locked.pdf"
            source.write_bytes(pdf_secure.finalize(text_pdf(["Visible", "Secret 4417", "Mail mo@example.com"]), password="pw"))
            original = source.read_bytes()
            retry = self.run_worker(work, [dict(path=str(source), page=0, zoom=100),
                                           dict(path=str(source), password="nope", page=0, zoom=100),
                                           dict(path=str(source), password="pw", page=0, zoom=100)])
            self.assertEqual([(r["ok"], r.get("detail")) for r in retry],
                             [(False, "Password required"), (False, "Wrong password"), (True, None)])
            out = work / "out.pdf"
            replies = self.run_worker(work, [
                dict(path=str(source), password="pw", page=0, zoom=100),
                dict(cmd="security"),
                dict(cmd="privacy"),
                dict(cmd="find_all", query="secret 4417"),
                dict(cmd="redact_text", query="Secret 4417"),
                dict(cmd="watermark", pages=[0], text="سري للغاية", opacity=0.2),
                dict(cmd="number", pages=[0], style="page-n-of-ar", digits="arabic"),
                dict(cmd="redact_text", query="not present anywhere"),
                dict(cmd="save", path_out=str(out), password="new-pw", compress=True, metadata=True),
                dict(cmd="export_text", path_out=str(work / "text.txt")),
            ])
            self.assertEqual([r["ok"] for r in replies], [True] * 7 + [False, True, True])
            self.assertTrue(replies[1]["encrypted"] and replies[1]["editable"])
            self.assertEqual(sorted(f["kind"] for f in replies[2]["sensitive"]), ["email"])
            self.assertEqual(replies[3]["matches"], 1)
            self.assertEqual(source.read_bytes(), original)
            with self.assertRaises(pikepdf.PasswordError):
                pikepdf.open(out)
            plain, _ = pdf_secure.unlock(out.read_bytes(), "new-pw")
            self.assertFalse(b"4417" in all_stream_bytes(plain), "redacted digits survived")
            doc = pdfium.PdfDocument(plain)
            text = page_text(doc, 0)
            doc.close()
            self.assertIn("Visible", text)
            self.assertNotIn("4417", text)
            exported = (work / "text.txt").read_text(encoding="utf-8-sig")
            self.assertIn("Visible", exported)
            self.assertNotIn("4417", exported)

    @unittest.skipUnless(shutil.which("openssl"), "openssl CLI not available")
    def test_sign_prepare_and_publish(self):
        import json
        import os
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            source = work / "doc.pdf"
            shutil.copy(FIXTURE, source)
            session = work / "live"
            session.mkdir()
            (work / "worker.py").write_text("def contain_process_tree():\n    pass\n")
            env = dict(os.environ, PYTHONPATH=os.pathsep.join([str(work), str(SHELL), str(ROOT / "src/foundation")]))
            worker = subprocess.Popen([sys.executable, "-B", str(SHELL / "pdf_view.py"), "x", str(session)],
                                      stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, env=env, cwd=work)

            def call(request):
                worker.stdin.write(json.dumps(request) + "\n")
                worker.stdin.flush()
                return json.loads(worker.stdout.readline())
            try:
                self.assertTrue(call(dict(path=str(source), page=0, zoom=100))["ok"])
                prepared = call(dict(cmd="sign_prepare", page=0, px=100, py=900, width=816, height=1056, reason="Approved"))
                self.assertTrue(prepared["ok"], prepared)
                subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", str(work / "k.pem"),
                                "-out", str(work / "c.pem"), "-days", "2", "-subj", "/CN=MoDocs Test"], check=True, capture_output=True)
                subprocess.run(["openssl", "cms", "-sign", "-binary", "-in", str(session / "signed-content.bin"),
                                "-signer", str(work / "c.pem"), "-inkey", str(work / "k.pem"), "-outform", "DER",
                                "-out", str(session / "signature.der"), "-md", "sha256"], check=True, capture_output=True)
                signed = work / "signed.pdf"
                published = call(dict(cmd="sign_publish", start=prepared["start"], end=prepared["end"], path_out=str(signed)))
                self.assertTrue(published["ok"], published)
            finally:
                worker.stdin.close()
                worker.wait(timeout=60)
            check = self.run_worker(work, [dict(path=str(signed), page=0, zoom=100), dict(cmd="signatures")])
            self.assertEqual(check[1]["signatures"][0]["reason"], "Approved")
            self.assertEqual((self.session / "signature-0.der").read_bytes(), (session / "signature.der").read_bytes())
            if shutil.which("pdfsig"):
                report = subprocess.run(["pdfsig", str(signed)], capture_output=True, text=True).stdout
                self.assertIn("Signature is Valid", report)

if __name__ == "__main__":
    unittest.main()
