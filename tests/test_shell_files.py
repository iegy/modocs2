"""File safety boundaries used by the interactive Windows shell."""
from pathlib import Path
import csv
import hashlib
from io import BytesIO
import os
import shutil
from struct import pack, pack_into
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / "src/windows/shell"), str(ROOT / "src/foundation")]
from session_files import save_copy, snapshot
from binary_sheet import (FilterButtons, SharedFormulas, check_conditional_rule, check_tokens,
                          conditional_region, filter_name, local_sheet_references, read_chart)
from binary_slides import check_contents, check_directory
from calc_pivot import definitions, load_captions, save_captions
from delimited import copy_display_values, import_rows, read_rows
from office_input import ActiveContentError, ExternalLinkError, check_package
from writer_input import check_doc_associations, check_odf, doc_table_descriptor
from zipfile import ZipFile


class ShellFilesTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory = Path(temp.name)
        self.session = self.directory / "tab"
        self.session.mkdir()
        self.original = self.directory / "أصل.docx"
        shutil.copyfile(ROOT / "tests/fixtures/windows-engine/writer.docx", self.original)

    def test_independent_editable_snapshot(self):
        before = self.original.read_bytes()
        working = snapshot(self.original, self.session)
        self.assertEqual(working.read_bytes(), before)
        working.write_bytes(b"private edit")
        self.assertEqual(self.original.read_bytes(), before)

    def test_publication_conflict_preserves_winner_and_cleans_staging(self):
        target = self.directory / "نسخة.docx"
        def write(staged):
            shutil.copyfile(self.original, staged)
            target.write_bytes(b"winner")
        with self.assertRaises(FileExistsError):
            save_copy(target, ".docx", write)
        self.assertEqual(target.read_bytes(), b"winner")
        self.assertFalse(list(self.directory.glob(".modocs-save-*")))

    def test_ownership_digest_survives_immediate_external_replacement(self):
        target = self.directory / "published.txt"
        operation = "rename" if os.name == "nt" else "link"
        publish = getattr(os, operation)

        def publish_then_replace(staged, destination):
            publish(staged, destination)
            external = self.directory / "external.txt"
            external.write_bytes(b"external")
            os.replace(external, destination)

        with patch("session_files.os." + operation, side_effect=publish_then_replace):
            digest = save_copy(target, ".txt", lambda path: path.write_bytes(b"ours"), track_digest=True)
        self.assertEqual(digest, hashlib.sha256(b"ours").hexdigest())
        self.assertEqual(target.read_bytes(), b"external")

    def test_empty_utf8_document_round_trip(self):
        source = self.directory / "empty.txt"
        source.touch()
        working = snapshot(source, self.session)
        target = self.directory / "copy.txt"
        save_copy(target, ".txt", lambda output: shutil.copyfile(working, output))
        self.assertEqual(target.read_bytes(), b"")

    def make_odt(self, *, content="", manifest="", extra=()):
        source = self.directory / "مستند.odt"
        mime = "application/vnd.oasis.opendocument.text"
        with ZipFile(source, "w") as package:
            package.writestr("mimetype", mime)
            package.writestr("content.xml", f'''<office:document-content
                xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
                xmlns:xlink="http://www.w3.org/1999/xlink">
                <office:scripts/><office:body><office:text><text:p>مستند Writer</text:p>
                {content}</office:text></office:body></office:document-content>''')
            package.writestr("META-INF/manifest.xml", f'''<manifest:manifest
                xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0">
                <manifest:file-entry manifest:full-path="/" manifest:media-type="{mime}"/>
                <manifest:file-entry manifest:full-path="content.xml" manifest:media-type="text/xml">
                {manifest}</manifest:file-entry></manifest:manifest>''')
            for name, data in extra:
                package.writestr(name, data)
        return source

    def test_odt_snapshot_and_copy_preserve_original(self):
        source = self.make_odt(content='<text:a xlink:href="#heading">عنوان</text:a>')
        before = source.read_bytes()
        working = snapshot(source, self.session)
        copy = self.directory / "نسخة.odt"
        save_copy(copy, ".odt", lambda staged: shutil.copyfile(working, staged))
        self.assertEqual(source.read_bytes(), before)
        self.assertEqual(copy.read_bytes(), before)

    def test_odt_encrypted_manifest_is_rejected_for_open_and_save(self):
        source = self.make_odt(manifest="<manifest:encryption-data/>")
        before = source.read_bytes()
        copy = self.directory / "نسخة.odt"
        with self.assertRaises(ActiveContentError):
            snapshot(source, self.session)
        with self.assertRaises(ActiveContentError):
            save_copy(copy, ".odt", lambda staged: shutil.copyfile(source, staged))
        self.assertEqual(source.read_bytes(), before)
        self.assertFalse(copy.exists())

    def test_odt_passive_web_link_and_active_references(self):
        link = '<text:p><text:a xlink:href="https://www.iegy.net/">Link</text:a></text:p>'
        source = self.make_odt(content=link)
        self.assertEqual(source.read_bytes(), snapshot(source, self.session).read_bytes())
        for content in (link.replace("https:", "file:"), link.replace("text:a", "text:section-source"),
                        link.replace("xlink:href", 'xlink:actuate="onLoad" xlink:href')):
            with self.subTest(content=content), self.assertRaises(ExternalLinkError):
                check_odf(self.make_odt(content=content))

    def test_ooxml_web_links_only_from_writer_text(self):
        office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
        text = f'<w:hyperlink xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="{office}" r:id="web"/>'
        rel = f'<Relationship Id="web" Type="{office}/hyperlink" TargetMode="External" Target="http://www.iegy.net"/>'
        for ext, part, ref, relationship, allowed in (
                ("docx", "word/document.xml", text, rel, True),
                ("docx", "word/document.xml", text.replace("w:hyperlink", "w:object"), rel, False),
                ("docx", "word/document.xml", text, rel.replace("/hyperlink", "/image"), False),
                ("docx", "word/document.xml", text, rel.replace("http://www.iegy.net", "file:///local"), False),
                ("xlsx", "xl/workbook.xml", "", rel, False),
                ("pptx", "ppt/presentation.xml", "", rel, False)):
            with self.subTest(ext=ext, ref=ref, relationship=relationship):
                target = self.directory / ("check." + ext)
                source = {"docx": "writer", "xlsx": "calc", "pptx": "impress"}[ext]
                rels = str(Path(part).parent / "_rels" / (Path(part).name + ".rels"))
                with ZipFile(ROOT / "tests/fixtures/windows-engine" / (source + "." + ext)) as base, ZipFile(target, "w") as out:
                    for name in base.namelist():
                        data = base.read(name)
                        if name == part and ref:
                            pos = data.rindex(b"</w:body>")
                            data = data[:pos] + ref.encode() + data[pos:]
                        if name == rels:
                            data = data.replace(b"</Relationships>", relationship.encode() + b"</Relationships>")
                        out.writestr(name, data)
                    if rels not in base.namelist():
                        out.writestr(rels, '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'+relationship+'</Relationships>')
                if allowed:
                    check_package(target)
                else:
                    with self.assertRaises(ExternalLinkError):
                        check_package(target)

    def test_spreadsheet_and_slide_odf_links_remain_restricted(self):
        for fixture in ("docs/relay/evidence/r09/linux-ods/budget.ods", "tests/fixtures/windows-slides/impress.odp"):
            with self.subTest(fixture=fixture):
                source = ROOT / fixture
                check_odf(source)
                target = self.directory / source.name
                with ZipFile(source) as base, ZipFile(target, "w") as out:
                    for part in base.infolist():
                        data = base.read(part)
                        if part.filename == "content.xml":
                            self.assertIn(b"</text:p>", data)
                            data = data.replace(b"</text:p>", b'<text:a xlink:type="simple" xlink:href="https://www.iegy.net/">www.iegy.net</text:a></text:p>', 1)
                        out.writestr(part, data)
                with self.assertRaises(ExternalLinkError):
                    check_odf(target)

    def test_odt_rejects_script_storage_and_ambiguous_members(self):
        for name, expected in (("Basic/Standard/script.xml", ActiveContentError), ("../content.xml", ValueError)):
            with self.subTest(member=name), tempfile.TemporaryDirectory(dir=self.directory) as folder:
                source = self.make_odt(extra=[(name, "<example/>")])
                with self.assertRaises(expected):
                    snapshot(source, Path(folder))

    def test_rtf_snapshot_and_save_preserve_unicode_and_escaped_text(self):
        source = self.directory / "أصل.rtf"
        data = rb"{\rtf1\ansi\uc1 Mo Writer \{text\} \\field \u1605?\u1585?\u1581?\u1576?\u1575?}"
        source.write_bytes(data)
        working = snapshot(source, self.session)
        copy = self.directory / "نسخة.rtf"
        save_copy(copy, ".rtf", lambda staged: shutil.copyfile(working, staged))
        self.assertEqual(copy.read_bytes(), data)
        self.assertEqual(source.read_bytes(), data)

    def test_rtf_rejects_active_controls_and_incomplete_output(self):
        output = self.directory / "copy.rtf"
        for data, expected in (
            (rb"{\rtf1\ansi{\object\objdata 00}}", ActiveContentError),
            (rb"{\rtf1{\field{\*\fldinst INCLUDETEXT external.doc}}}", ActiveContentError),
            (rb"{\rtf1\bin3 abc}", ActiveContentError),
            (rb"{\rtf1 missing closer", ValueError),
            (rb"{\rtf1} extra", ValueError),
        ):
            with self.subTest(data=data), self.assertRaises(expected):
                save_copy(output, ".rtf", lambda staged: staged.write_bytes(data))
            self.assertFalse(output.exists())

    def test_word_binary_header_rejects_protection_and_fields(self):
        fib = bytearray(154 + 93 * 8)
        pack_into("<HH", fib, 0, 0xA5EC, 0x00C1)
        for offset, value in ((10, 0x0200), (32, 14), (62, 22), (152, 93)):
            pack_into("<H", fib, offset, value)
        self.assertEqual(doc_table_descriptor(fib), ("1Table", 0, 0))
        pack_into("<H", fib, 10, 0x0300)
        with self.assertRaises(ActiveContentError):
            doc_table_descriptor(fib)
        pack_into("<H", fib, 10, 0x0200)
        pack_into("<I", fib, 154 + 16 * 8 + 4, 22)
        with self.assertRaises(ActiveContentError):
            doc_table_descriptor(fib)

    def test_word_binary_associations_reject_attached_template(self):
        head = pack("<HHH", 0xFFFF, 18, 0)
        check_doc_associations(head + bytes(36))
        with self.assertRaises(ExternalLinkError):
            check_doc_associations(head + pack("<HHH", 0, 1, ord("x")) + bytes(32))

    def test_calc_template_is_a_private_snapshot_and_requires_template_type(self):
        fixture = ROOT / "tests/fixtures/windows-sheets/budget.xltx"
        self.assertEqual(snapshot(fixture, self.session).read_bytes(), fixture.read_bytes())
        mislabeled = self.directory / "renamed.xltx"
        shutil.copyfile(ROOT / "tests/fixtures/windows-engine/calc.xlsx", mislabeled)
        with tempfile.TemporaryDirectory(dir=self.directory) as folder, self.assertRaises(ValueError):
            snapshot(mislabeled, Path(folder))

    def test_calc_template_cannot_be_reopened_or_published_as_an_ordinary_workbook(self):
        template = ROOT / "tests/fixtures/windows-sheets/budget.xltx"
        source = self.directory / "renamed.xlsx"
        shutil.copyfile(template, source)
        with self.assertRaises(ValueError):
            snapshot(source, self.session)
        target = self.directory / "copy.xlsx"
        with self.assertRaises(ValueError):
            save_copy(target, ".xlsx", lambda staged: shutil.copyfile(template, staged))
        self.assertFalse(target.exists())
        self.assertEqual(source.read_bytes(), template.read_bytes())

    def test_pivot_caption_survives_native_export_without_changing_other_parts(self):
        source = ROOT / "tests/fixtures/windows-sheets/region-totals.xlsx"
        native = ROOT / "docs/relay/evidence/r09/linux-pivot-caption/saved.xlsx"
        table = Mock(GrandTotalName=None)
        tables = Mock(ElementNames=("RegionTotals",))
        tables.getByName.return_value = table
        sheet = Mock()
        sheet.getDataPilotTables.return_value = tables
        document = Mock(Sheets=[sheet])
        document.isModified.return_value = False
        working = snapshot(source, self.session)
        load_captions(working, document)
        self.assertEqual(table.GrandTotalName, "إجمالي المبيعات")
        document.setModified.assert_called_once_with(False)
        saved = self.directory / "pivot.xlsx"

        def store(staged):
            shutil.copyfile(native, staged)
            save_captions(staged, document)

        save_copy(saved, ".xlsx", store)
        with ZipFile(native) as before, ZipFile(saved) as after:
            self.assertEqual(after.testzip(), None)
            self.assertEqual(before.namelist(), after.namelist())
            [(member, attributes)] = definitions(after)
            self.assertEqual(attributes["grandTotalCaption"], table.GrandTotalName)
            for part in before.namelist():
                if part != member:
                    self.assertEqual(before.read(part), after.read(part), part)

    def test_calc_odf_chart_and_template_snapshot_use_matching_media_types(self):
        template = ROOT / "tests/fixtures/windows-sheets/budget.ots"
        self.assertEqual(snapshot(template, self.session).read_bytes(), template.read_bytes())
        chart = ROOT / "docs/relay/evidence/r09/linux-calc-filters/ods.ods"
        target = self.directory / "chart.ods"
        save_copy(target, ".ods", lambda staged: shutil.copyfile(chart, staged))
        self.assertEqual(target.read_bytes(), chart.read_bytes())
        wrong = self.directory / "mislabeled.ods"
        shutil.copyfile(template, wrong)
        with self.assertRaises(ValueError):
            snapshot(wrong, self.session)

    def test_binary_chart_requires_local_series_and_bounded_records(self):
        def record(kind, data):
            return pack("<HH", kind, len(data)) + data
        local = bytes.fromhex("0102000000000b003b00000100020001000100")
        linked = bytearray(local)
        linked[9] = 1
        series = record(0x1003, bytes(12)) + record(0x1017, bytes(6))
        end = record(0x000A, b"")
        categories = bytes([2]) + local[1:]
        read_chart(BytesIO(series + record(0x1051, local) + record(0x1051, categories) + end), [(0, 0)])
        with self.assertRaises(ExternalLinkError):
            read_chart(BytesIO(series + record(0x1051, linked) + end), [(0, 0)])
        for invalid in (record(0x1034, b""), record(0x1002, bytes(2)),
                        record(0x1051, local[:-1]), record(0x1033, b"") + end):
            with self.assertRaises(ValueError):
                read_chart(BytesIO(series + invalid + end), [(0, 0)])

    def test_binary_filter_names_resolve_only_to_their_own_worksheets(self):
        references = local_sheet_references(pack("<4H", 1, 0, 1, 1), 2)
        header = bytes.fromhex("210000010b000000020000000000000d3b")
        area = pack("<5H", 0, 0, 2, 0, 1)
        self.assertEqual(filter_name(header + area, references), (1, (0, 2, 0, 1), True))
        with self.assertRaises(ValueError):
            filter_name(header + area, [(0, 0)])
        with self.assertRaises(ExternalLinkError):
            local_sheet_references(pack("<4H", 1, 1, 0, 0), 2)
        with self.assertRaises(ExternalLinkError):
            local_sheet_references(pack("<4H", 1, 0, 2, 2), 2)
        with self.assertRaises(ExternalLinkError):
            check_tokens(bytes([0x3B]) + area, local_references=0)
        with self.assertRaises(ActiveContentError):
            FilterButtons((0, 2, 0, 1)).object(bytes(70))

    def test_active_text_filter_criteria_match_the_declared_column_and_text(self):
        literal = "القاهرة".encode("utf-16le")
        record = bytes.fromhex("01000000060200000000070000000002000000000000000001") + literal
        buttons = FilterButtons((0, 3, 0, 2))
        with self.assertRaises(ValueError):
            buttons.text_criterion(record)
        buttons.info = buttons.filtered = True
        for invalid in (record[:-1], record + b"?", b"\x03" + record[1:],
                        record[:4] + b"\x05" + record[5:]):
            with self.assertRaises(ValueError):
                buttons.text_criterion(invalid)
        buttons.text_criterion(record)
        self.assertEqual(buttons.criteria, {1})
        with self.assertRaises(ValueError):
            buttons.text_criterion(record)

    def test_biff_conditional_ranges_styles_and_both_operands(self):
        bounds = pack("<4H", 1, 2, 1, 1)
        region = pack("<HH", 1, 1) + bounds + pack("<H", 1) + bounds
        self.assertEqual(conditional_region(region), 1)
        for invalid in (region[:-1], region[:14] + pack("<4H", 0, 2, 1, 1)):
            with self.assertRaises(ValueError):
                conditional_region(invalid)
        number = bytes.fromhex("1e0600")
        pattern = bytes.fromhex("ffff382000000004951c")
        compare = pack("<BBHH", 1, 5, 3, 0) + pattern + number
        between = pack("<BBHH", 1, 1, 3, 3) + pattern + number + number
        check_conditional_rule(compare)
        check_conditional_rule(between)
        for invalid in (compare[:-1], between[:-3], compare + number, compare[:6] + bytes(10) + number):
            with self.assertRaises(ValueError):
                check_conditional_rule(invalid)
        with self.assertRaises(ActiveContentError):
            check_conditional_rule(between[:-3] + bytes.fromhex("21ffff"))

    def test_shared_formula_members_stay_with_their_definition(self):
        # Calc's native BIFF8 layout for adjacent ROUND(A2*B2,2) formulas.
        expression = bytes.fromhex("4c0000fec04c0000ffc0051e0200411b00")
        definition = pack("<HHBBBBH", 1, 2, 2, 2, 0, 2, len(expression)) + expression

        def member(row):
            return pack("<HH10xH4xH", row, 2, 8, 5) + pack("<BHH", 1, 1, 2)

        group = SharedFormulas()
        group.formula(member(1))
        with self.assertRaises(ValueError):
            group.definition(definition[:-1])
        group.definition(definition)
        with self.assertRaises(ValueError):
            group.formula(member(3))
        group.formula(member(2))
        self.assertFalse(group.groups)
        with self.assertRaises(ValueError):
            group.formula(member(2))

    def test_delimited_export_restores_ragged_rows_and_literal_text(self):
        for extension in ("csv", "tsv"):
            with self.subTest(extension=extension):
                fixture = ROOT / ("tests/fixtures/windows-sheets/literal." + extension)
                rows = list(read_rows(fixture))
                sheet = Mock()
                area = sheet.getCellRangeByPosition.return_value
                area.getDataArray.side_effect = lambda: area.setDataArray.call_args.args[0]
                widths = import_rows(fixture, sheet)
                self.assertEqual(list(widths), [4, 4, 2, 0, 1])
                rendered = self.directory / ("native." + extension)
                with rendered.open("w", encoding="utf-8", newline="") as stream:
                    writer = csv.writer(stream, delimiter="," if extension == "csv" else "\t")
                    writer.writerows(row + [""] * (4 - len(row)) for row in rows[:3])
                copy = self.directory / ("table." + extension)
                save_copy(copy, "." + extension,
                          lambda staged: copy_display_values(rendered, staged, widths, 1024))
                self.assertEqual(list(read_rows(copy)), rows)

    def test_native_writer_templates_require_real_template_media_types(self):
        for extension in (".ott", ".dotx"):
            with self.subTest(extension=extension):
                fixture = ROOT / "tests/fixtures/windows-writer" / ("bilingual" + extension)
                self.assertEqual(snapshot(fixture, self.session).read_bytes(), fixture.read_bytes())
                mislabeled = self.directory / ("mislabeled" + extension)
                source = self.make_odt() if extension == ".ott" else self.original
                shutil.copyfile(source, mislabeled)
                with tempfile.TemporaryDirectory(dir=self.directory) as folder, self.assertRaises(ValueError):
                    snapshot(mislabeled, Path(folder))

    def test_presentation_snapshots_require_matching_document_and_template_types(self):
        fixtures = ROOT / "tests/fixtures/windows-slides"
        for suffix in (".odp", ".otp", ".potx"):
            with self.subTest(suffix=suffix):
                source = fixtures / ("impress" + suffix)
                self.assertEqual(snapshot(source, self.session).read_bytes(), source.read_bytes())
        for document, template in ((".odp", ".otp"), (".pptx", ".potx")):
            with self.subTest(document=document):
                target = self.directory / ("wrong" + document)
                with self.assertRaises(ValueError):
                    save_copy(target, document, lambda staged: shutil.copyfile(fixtures / ("impress" + template), staged))
                self.assertFalse(target.exists())

    def test_binary_presentation_rejects_active_records_and_bad_persist_pointers(self):
        def record(kind, body=b"", options=0):
            return pack("<HHI", options, kind, len(body)) + body

        check_contents(record(0x03EE, record(0x0FA0, "نص".encode("utf-16-le")), 15))
        for kind in (1023, 4044, 4046, 4055, 4078, 4082, 4113, 12052):
            with self.subTest(kind=kind), self.assertRaises(ActiveContentError):
                check_contents(record(0x03EE, record(kind), 15))
        with self.assertRaises(ActiveContentError):
            check_contents(record(0xF00B, pack("<HI", 0xC105, 0), 0x13))
        self.assertEqual(check_directory(pack("<III", 0x200001, 0, 128), {0, 128}), 2)
        with self.assertRaises(ValueError):
            check_directory(pack("<III", 0x200001, 0, 129), {0, 128})

    def test_ooxml_slide_preflight_checks_actions_and_signatures(self):
        fixture = ROOT / "tests/fixtures/windows-engine/impress.pptx"
        for suffix, part in [
                ("program", '<slide action="ppaction://program"/>'),
                ("script", '<slide action="ppaction://macro"/>'),
                ("declaration", '<!DOCTYPE slide><slide/>')]:
            with self.subTest(suffix=suffix):
                target = self.directory / (suffix + ".pptx")
                with ZipFile(fixture) as original, ZipFile(target, "w") as deck:
                    for name in original.namelist():
                        data = part if name == "ppt/slides/slide1.xml" else original.read(name)
                        deck.writestr(name, data)
                with self.assertRaises(ActiveContentError):
                    check_package(target)
        signed = self.directory / "signed.pptx"
        shutil.copyfile(fixture, signed)
        with ZipFile(signed, "a") as deck:
            deck.writestr("_xmlsignatures/sig1.xml", "<Signature/>")
        with self.assertRaises(ActiveContentError):
            check_package(signed)

    def test_active_content_declaration_is_refused_without_modifying_source(self):
        source = self.directory / "declared.docx"
        with ZipFile(source, "w") as package:
            package.writestr("[Content_Types].xml", '<Types><Default ContentType="application/vnd.ms-office.vbaProject"/></Types>')
            package.writestr("word/document.xml", "<document/>")
        before = source.read_bytes()
        with self.assertRaises(ActiveContentError):
            check_package(source)
        self.assertEqual(source.read_bytes(), before)

    def test_partial_pdf_is_discarded(self):
        target = self.directory / "export.pdf"
        with self.assertRaises(ValueError):
            save_copy(target, ".pdf", lambda staged: staged.write_bytes(b"%PDF-1.7 incomplete"))
        self.assertFalse(target.exists())
        self.assertFalse(list(self.directory.glob(".modocs-save-*")))

    def test_partial_save_is_discarded(self):
        target = self.directory / "copy.docx"
        def fail(staged):
            staged.write_bytes(b"partial")
            raise OSError("Interrupted")
        with self.assertRaises(OSError):
            save_copy(target, ".docx", fail)
        self.assertFalse(target.exists())
        self.assertFalse(list(self.directory.glob(".modocs-save-*")))
