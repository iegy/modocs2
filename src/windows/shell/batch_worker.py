"""Mo Batch worker: JSON lines on stdin/stdout, one job at a time.

Requests return at once. Long work (a run or a duplicate search) continues
on a background thread and is followed with status, pause, resume and
cancel. Full plans are written to the private session folder because they
can be larger than one reply."""
import json
import sys
import threading
from pathlib import Path

import batch_engine as be
import recipe

try:
    from worker import contain_process_tree
except ImportError:  # pragma: no cover - tests import the module directly
    def contain_process_tree():
        return None



class Job:
    def __init__(self, kind):
        self.kind, self.state, self.done, self.total = kind, "running", 0, 0
        self.result, self.error = None, None
        self.cancel = threading.Event()

    def status(self):
        return {"job": self.kind, "state": self.state, "done": self.done, "total": self.total, "error": self.error}


class Worker:
    def __init__(self, session):
        self.session = Path(session)
        self.plan = None
        self.runner = None
        self.search = None
        self.reports, self.reported = 0, None
        self.latest = None  # status reports the job started last

    def report(self, owner, status, details, summary):
        """Status replies stay small (the shell's bridge caps a reply at 2 MB);
        once a job ends its full details go to a session file, written once."""
        if status["state"] in ("running", "paused") or details is None:
            return status
        if self.reported is None or self.reported[0] is not owner:
            self.reports += 1
            path = self.session / f"report-{self.reports}.json"
            path.write_text(json.dumps(details, ensure_ascii=False), encoding="utf-8")
            self.reported = (owner, str(path))
        return dict(status, report=self.reported[1], **summary)

    def busy(self):
        return (self.runner is not None and self.runner.state in ("running", "paused")) or \
            (self.search is not None and self.search.state == "running")

    def entries(self, req):
        found = be.scan(req["root"], bool(req.get("recursive")), req.get("include") or (), req.get("exclude") or ())
        if req.get("only") is not None:  # an unattended run takes only the files it was given
            only = {recipe._key(rel) for rel in req["only"]}
            found = [entry for entry in found if recipe._key(entry.rel) in only]
        return be.sort_entries(found, req.get("sort", "name"), req.get("descending", False), req.get("manual"))

    def archive(self, req):
        """Mo Archive: one archive operation at a time on a background thread,
        followed with status and cancel like the other jobs."""
        import archive
        op = req.get("op")
        calls = {
            "describe": lambda job: archive.describe(req["path"], req.get("password"), job.cancel.is_set),
            "extract": lambda job: archive.extract(req["path"], req["destination"], req.get("names"), req.get("password"),
                                                   progress(job), job.cancel.is_set),
            "test": lambda job: archive.test(req["path"], req.get("password"), progress(job), job.cancel.is_set),
            "stage": lambda job: {"staged": archive.stage(req["path"], req["name"], req["folder"], req.get("password"),
                                                          job.cancel.is_set)},
            "create": lambda job: archive.create(req["target"], req["items"], req["kind"], req.get("level", 6),
                                                 req.get("password"), bool(req.get("replace")), progress(job), job.cancel.is_set),
            "update": lambda job: archive.update(req["path"], req.get("changes") or {}, req.get("level", 6), req.get("password"),
                                                 progress(job), job.cancel.is_set),
        }
        if op not in calls:
            raise be.BatchError("BadRequest")

        def progress(job):
            return lambda done, total: setattr(job, "done", done) or setattr(job, "total", total)

        job = self.search = Job("archive")
        self.latest = "search"

        def work():
            try:
                job.result = dict(calls[op](job), op=op)
                job.state = "done"
            except archive.ArchiveError as error:
                job.state, job.error = ("cancelled", None) if str(error) == "Cancelled" else ("failed", str(error))
            except OSError as error:
                job.state, job.error = "failed", "NoSpace" if getattr(error, "errno", None) == 28 else "FileError"
            except Exception as error:  # noqa: BLE001 - reported to the shell
                job.state, job.error = "failed", type(error).__name__

        threading.Thread(target=work, name="mo-archive", daemon=True).start()
        return job.status()

    def handle(self, req):
        cmd = req.get("cmd")
        if cmd in ("plan", "run", "duplicates", "undo", "scan_pdf", "archive") and self.busy():
            raise be.BatchError("Busy")
        if cmd == "plan":
            entries = self.entries(req)
            if req.get("kind") == "organize":
                plan = be.organize_plan(entries, req["root"], req.get("by", "type"), req.get("mode", "copy"),
                                        req.get("destination"), req.get("labels"), req.get("collision", "suffix"))
            elif req.get("kind") == "images":
                plan = be.image_plan(entries, req["root"], req.get("rules") or {}, req.get("output", "keep"),
                                     req.get("destination"), req.get("collision", "suffix"))
            elif req.get("kind") == "documents":
                plan = be.document_plan(entries, req["root"], req.get("rules") or {}, req.get("destination"),
                                        req.get("collision", "suffix"))
            elif req.get("kind") == "pdfs":
                plan = be.pdf_plan(entries, req["root"], req.get("rules") or {}, req.get("pdf"), req.get("destination"),
                                   req.get("collision", "suffix"))
            elif req.get("kind") == "scans":
                plan = be.ocr_plan(entries, req["root"], req.get("rules") or {}, req.get("ocr"), req.get("destination"),
                                   req.get("collision", "suffix"))
            elif req.get("kind") == "texts":
                plan = be.text_plan(entries, req["root"], req.get("rules") or {}, req.get("text"), req.get("destination"),
                                    req.get("collision", "suffix"))
            elif req.get("kind") == "step":
                plan = recipe.step_plan(entries, req["root"], req.get("step") or {}, req.get("destination"),
                                        req.get("collision", "suffix"), req.get("labels"))
            elif req.get("kind") == "rename":
                plan = be.rename_plan(entries, req["root"], req.get("rules") or {}, req.get("mode", "copy"),
                                      req.get("destination"), req.get("collision", "suffix"))
            else:
                raise be.BatchError("UnknownKind")
            self.plan = plan
            path = self.session / "plan.json"
            path.write_text(json.dumps(plan, ensure_ascii=False), encoding="utf-8")
            return {"id": plan["id"], "plan_file": str(path), "summary": plan["summary"], "blocked": plan["blocked"],
                    "count": len(plan["items"]), "unsupported": plan.get("unsupported", 0),
                    "selected": plan.get("selected", 0),
                    "external": sum(1 for item in plan["items"] if item.get("action") in recipe.EXTERNAL
                                    and item["status"] == "ok")}
        if cmd == "run":
            if self.plan is None or self.plan["id"] != req.get("id"):
                raise be.BatchError("PlanChanged")
            if self.plan["kind"] in ("images", "documents"):
                raise be.BatchError("ConversionRunsInShell")
            if self.plan["mode"] == "inplace" and not req.get("confirmed"):
                raise be.BatchError("ConfirmationRequired")
            self.runner = be.Runner(self.plan, req["journal"], req.get("on_error", "stop"))
            self.runner.start()
            self.latest = "run"
            self.plan = None  # a plan runs once
            return self.handle({"cmd": "status"})
        if cmd == "duplicates":
            entries = self.entries(req)
            job = self.search = Job("duplicates")
            self.latest = "search"

            def search():
                try:
                    groups = be.duplicates(entries, job.cancel, lambda done, total: setattr(job, "done", done) or
                                           setattr(job, "total", total))
                    job.result = {"groups": groups[:2000], "truncated": len(groups) > 2000,
                                  "reclaimable": sum(g["size"] * (len(g["files"]) - 1) for g in groups)}
                    job.state = "done"
                except be.BatchError as error:
                    job.state, job.error = ("cancelled", None) if str(error) == "Cancelled" else ("failed", str(error))
                except Exception as error:  # noqa: BLE001 - reported to the shell
                    job.state, job.error = "failed", type(error).__name__

            threading.Thread(target=search, name="mo-duplicates", daemon=True).start()
            return job.status()
        if cmd == "scan_pdf":
            # Mo Scan: pages are JPEG files the shell prepared in its session
            # folder; the result goes to a new file the shell then moves into place.
            import ocr
            job = self.search = Job("scan")
            self.latest = "search"

            def assemble():
                try:
                    job.result = ocr.scan_pdf(req["pages"], req["target"], req.get("languages"),
                                              lambda done, total: setattr(job, "done", done) or setattr(job, "total", total),
                                              job.cancel.is_set)
                    job.state = "done"
                except ocr.OcrError as error:
                    job.state, job.error = ("cancelled", None) if str(error) == "Cancelled" else ("failed", str(error))
                except Exception as error:  # noqa: BLE001 - reported to the shell
                    job.state, job.error = "failed", type(error).__name__

            threading.Thread(target=assemble, name="mo-scan", daemon=True).start()
            return job.status()
        if cmd == "archive":
            return self.archive(req)
        if cmd == "status":
            if self.search is not None and self.latest == "search" and self.search.kind == "scan":
                job = self.search
                return dict(job.status(), **(job.result or {}))
            if self.search is not None and self.latest == "search" and self.search.kind == "archive":
                job = self.search
                # Listings can hold many entries: the full result goes to a session file.
                return self.report(job, job.status(), job.result if job.state == "done" else None, {})
            if self.search is not None and self.latest == "search":
                job = self.search
                result = job.result if job.state == "done" else None
                return self.report(job, job.status(), result, {} if result is None else {
                    "groups": len(result["groups"]), "reclaimable": result["reclaimable"], "truncated": result["truncated"]})
            if self.runner is not None:
                status = dict(self.runner.status(), job="run")
                outcomes = status.pop("outcomes")
                done = sum(1 for o in outcomes if o["outcome"] == "done")
                return self.report(self.runner, status, outcomes, {"succeeded": done, "failed": len(outcomes) - done})
            return {"job": None, "state": "idle"}
        if cmd in ("pause", "resume", "cancel"):
            if self.runner is not None:
                {"pause": self.runner.pause, "resume": self.runner.resume, "cancel": self.runner.stop}[cmd]()
            if cmd == "cancel" and self.search is not None:
                self.search.cancel.set()
            return self.handle({"cmd": "status"})
        if cmd == "assist":
            return recipe.assist(req.get("text"))
        if cmd == "preflight":
            types = {recipe.file_type(entry.name) for entry in self.entries(req)}
            return {"steps": recipe.preflight(req.get("recipe"), types), "types": sorted(types)}
        if cmd == "recipes":
            return {"recipes": recipe.load_all(req["store"])}
        if cmd == "save_recipe":
            return {"id": recipe.save(req["store"], req.get("recipe"), req.get("id"))}
        if cmd == "delete_recipe":
            recipe.delete(req["store"], req.get("id"))
            return {}
        if cmd == "record_run":
            recipe.record_run(req["store"], req.get("entry") or {})
            return {}
        if cmd == "recipe_history":
            return {"runs": recipe.history(req["store"])[:100]}
        if cmd == "export_recipe":
            recipe.export_file(req["path"], req.get("recipe"))
            return {}
        if cmd == "import_recipe":
            return {"recipe": recipe.import_file(req["path"])}
        if cmd == "pending":
            ready, waiting = recipe.pending(req["store"], req["id"], self.entries(req))
            return {"files": [entry.rel for entry in ready], "waiting": waiting}
        if cmd == "mark_seen":
            entries = self.entries(dict(req, only=req.get("files")))
            return {"seen": recipe.mark_seen(req["store"], req["id"], entries, bool(req.get("replace")))}
        if cmd == "clean_stages":
            return {"removed": recipe.clean_stages(req["folder"])}
        if cmd == "recover":
            return {"results": be.recover(req["journal"])}
        if cmd == "history":
            runs = []
            for path in be._history(req["journal"]):
                records = be._read(path)
                if records and records[0].get("begin"):
                    moved = [r for r in records if r.get("phase") == "final"]
                    runs.append({"id": path.stem[len("history-"):], "count": len(moved),
                                 "time": path.stat().st_mtime})
            return {"runs": runs}
        if cmd == "undo":
            return {"restored": be.undo(req["journal"], req["id"])}
        raise be.BatchError("UnknownCommand")


def main():
    contain_process_tree()
    worker = Worker(sys.argv[2])
    for line in sys.stdin.buffer:
        try:
            result = worker.handle(json.loads(line))
            reply = dict(result, ok=True)
        except (be.BatchError, recipe.RecipeError) as error:
            reply = {"ok": False, "error": "BatchError", "detail": str(error)}
        except FileNotFoundError:
            reply = {"ok": False, "error": "BatchError", "detail": "SourceNotFolder"}
        except PermissionError:
            reply = {"ok": False, "error": "BatchError", "detail": "AccessDenied"}
        except Exception as error:  # noqa: BLE001 - one reply per request
            reply = {"ok": False, "error": type(error).__name__, "detail": ""}
        sys.stdout.write(json.dumps(reply) + "\n")
        sys.stdout.flush()
    if worker.runner is not None:
        worker.runner.stop()
        if worker.runner.thread is not None:
            worker.runner.thread.join(30)


if __name__ == "__main__":
    main()
