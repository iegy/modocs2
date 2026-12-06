"""MoDocs v1 office operations. Own this queue on one asyncio event loop."""
import asyncio
from collections import deque
from collections.abc import Callable
from dataclasses import dataclass, field
import stat

from office_input import check_package
import os
from pathlib import Path, PureWindowsPath
import shutil
import tempfile
import time


def _reserved(path):
    if hasattr(os.path, "isreserved"):
        return os.path.isreserved(path)
    return any(PureWindowsPath(part).is_reserved() for part in path.parts[1:])


@dataclass
class Export:
    source: Path
    destination: Path
    _future: asyncio.Future = field(repr=False)
    state: str = "queued"
    submitted: float = field(default_factory=time.monotonic)
    timings_ms: dict = field(default_factory=dict)
    _active: asyncio.Task | None = field(default=None, repr=False)
    _remove_waiter: Callable[["Export"], None] | None = field(default=None, repr=False, compare=False)

    async def result(self):
        return await asyncio.shield(self._future)

    def cancel(self):
        if self.state not in ("queued", "exporting"):
            return False
        self.state = "cancelling"
        if self._active:
            self._active.cancel()
        else:
            if self._remove_waiter is not None:
                self._remove_waiter(self)
                self._remove_waiter = None
            self._future.cancel()
            self.state = "cancelled"
        return True


class OfficeQueue:
    """One reusable adapter per queue, one active export, bounded waiting list."""
    def __init__(self, adapter, *, capacity=4, timeout=90):
        if capacity < 1 or timeout <= 0:
            raise ValueError("Expected positive queue capacity and timeout")
        self._capacity = capacity
        self._pending = deque()
        self._wake = asyncio.Event()
        self._adapter = adapter
        self._timeout = timeout
        self._consumer = None
        self._current = None
        self._closed = False

    def export_pdf(self, source, destination):
        if self._closed:
            raise RuntimeError("Office queue closed")
        source, destination = Path(source), Path(destination)
        if not source.is_absolute() or not destination.is_absolute():
            raise ValueError("Expected absolute local paths")
        if source.suffix.lower() not in (".docx", ".xlsx", ".pptx") or destination.suffix.lower() != ".pdf":
            raise ValueError("Unsupported office operation")
        if len(self._pending) >= self._capacity:
            raise asyncio.QueueFull
        job = Export(source, destination, asyncio.get_running_loop().create_future(),
                     _remove_waiter=self._pending.remove)
        self._pending.append(job)
        self._wake.set()
        if self._consumer is None:
            self._consumer = asyncio.create_task(self._run())
        return job

    async def _run(self):
        try:
            while not self._closed:
                if not self._pending:
                    self._wake.clear()
                    await self._wake.wait()
                    continue
                job = self._pending.popleft()
                job._remove_waiter = None
                self._current = job
                started = time.monotonic()
                job.timings_ms["queue"] = (started - job.submitted) * 1000
                job.state = "exporting"
                job._active = asyncio.create_task(self._export(job))
                try:
                    await job._active
                except asyncio.CancelledError:
                    job.state = "cancelled"
                    job._future.cancel()
                except Exception as error:
                    job.state = "failed"
                    job._future.set_exception(error.with_traceback(None))
                else:
                    job.state = "completed"
                    job._future.set_result(job.destination)
                finally:
                    job.timings_ms["operation"] = (time.monotonic() - started) * 1000
                    job._active = None
                    self._current = None
        finally:
            await self._adapter.close()

    async def _export(self, job):
        # Allocate/clean staging off the caller's event loop. Shield allocation
        # so cancellation cannot abandon a directory created by the I/O thread.
        allocation = asyncio.create_task(asyncio.to_thread(self._stage, job))
        try:
            stage = await asyncio.shield(allocation)
        except asyncio.CancelledError:
            stage = await allocation
            await asyncio.to_thread(shutil.rmtree, stage)
            raise
        try:
            temp = stage / "export.pdf"
            snapshot = stage / ("input" + job.source.suffix.lower())
            for attempt in range(2):
                try:
                    async with asyncio.timeout(self._timeout):
                        await self._adapter.export(snapshot, temp)
                    break
                except (RuntimeError, ConnectionError) as error:
                    # The engine process died on this document. The adapter has
                    # already stopped it and starts a fresh one; try once more
                    # from a clean stage. Timeouts and cancellation are not retried.
                    if attempt or isinstance(error, asyncio.CancelledError):
                        raise
                    await asyncio.to_thread(temp.unlink, missing_ok=True)
            job.state = "committing"
            await asyncio.to_thread(self._publish, temp, job.destination)
        finally:
            await asyncio.to_thread(shutil.rmtree, stage)

    @staticmethod
    def _stage(job):
        for path in (job.source, job.destination):
            if os.name == "nt":
                import ctypes
                if len(path.drive) != 2 or ":" in str(path)[2:] or _reserved(path):
                    raise ValueError("Expected a local drive file")
                if ctypes.windll.kernel32.GetDriveTypeW(str(path.anchor)) not in (2, 3):
                    raise ValueError("Expected fixed or removable local storage")
                for directory in path.parents:
                    if directory.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                        raise ValueError("Redirected directories are unsupported")
                if path == job.source and path.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                    raise ValueError("Redirected input is unsupported")
        if job.destination.exists():
            raise FileExistsError("Destination already exists")
        if not job.source.is_file() or not 0 < job.source.stat().st_size <= 100 * 1024**2:
            raise ValueError("Input missing, empty or exceeds 100 MiB")
        stage = Path(tempfile.mkdtemp(prefix=".modocs-", dir=job.destination.parent))
        snapshot = stage / ("input" + job.source.suffix.lower())
        try:
            with job.source.open("rb") as src, snapshot.open("xb") as dst:
                while block := src.read(1024**2):
                    if dst.tell() + len(block) > 100 * 1024**2:
                        raise ValueError("Input exceeds 100 MiB")
                    dst.write(block)
            check_package(snapshot)
        except BaseException:
            shutil.rmtree(stage)
            raise
        return stage

    @staticmethod
    def _publish(temp, destination):
        with temp.open("rb") as stream:
            if stream.read(5) != b"%PDF-" or temp.stat().st_size > 256 * 1024**2:
                raise ValueError("Invalid or oversized PDF")
        if os.name == "nt":
            os.rename(temp, destination)  # Windows fails if destination exists.
        else:
            os.link(temp, destination)

    async def close(self):
        if not self._closed:
            self._closed = True
            for job in tuple(self._pending):
                job.cancel()
            if self._current:
                self._current.cancel()
            self._wake.set()
        if self._consumer:
            await asyncio.shield(self._consumer)
