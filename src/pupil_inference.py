"""Bound pupil work to the newest eye pair without delaying camera reception."""

from __future__ import annotations

import math
import threading
import time
from dataclasses import dataclass

import numpy as np

from pupil_dilation import PupilBroadcaster, RelativePupilTracker
from gpu_readback import GPUReadbackCancelled
from tracking_budget import InferenceCadence


@dataclass(frozen=True)
class PupilResult:
    values: tuple[float | None, float | None]
    detections: tuple[object | None, object | None]
    states: tuple[str, str]
    backend: str
    device: str
    notice: str | None
    processing_ms: float
    age_ms: float
    dropped_frames: int
    completed_at: float
    device_name: str = "CPU"
    worker_cpu_ms: float = 0.0
    completed_frames: int = 0


class PupilInferenceWorker:
    """One pending pair, one worker, and no valid output from stale frames.

    The socket reader retains an immutable frame payload. If detection falls
    behind, replacing the pending pair avoids processing a queue of old eyes.
    A stalled feed expires independently of the detector's occlusion hold.
    """

    maximum_age_seconds = 0.5

    def __init__(
        self, tracker: RelativePupilTracker, broadcaster: PupilBroadcaster,
        maximum_fps: float = 0.0,
    ) -> None:
        self.tracker = tracker
        self.broadcaster = broadcaster
        cadence = InferenceCadence(maximum_fps)
        self._cadence = cadence if cadence.limited else None
        self._condition = threading.Condition()
        self._pending: tuple[np.ndarray, list[int], float] | None = None
        self._latest: PupilResult | None = None
        self._error: BaseException | None = None
        self._dropped = 0
        self._completed = 0
        self._running = True
        self._broadcaster_lock = threading.Lock()
        self._broadcaster_closed = False
        self._stop_event = threading.Event()
        set_cancelled = getattr(tracker, "set_readback_cancelled", None)
        if set_cancelled is not None:
            set_cancelled(self._stop_event.is_set)
        self._thread = threading.Thread(target=self._run, name="pupil-inference", daemon=True)
        self._thread.start()

    def submit(self, strip: np.ndarray, camera_ids: list[int], *, received_at: float | None = None) -> None:
        if received_at is None:
            received_at = time.perf_counter()
        with self._condition:
            if not self._running:
                return
            if self._pending is not None:
                self._dropped += 1
            else:
                # Replacing a pending frame does not change the worker's deadline.
                self._condition.notify()
            self._pending = (strip, list(camera_ids), received_at)

    def latest(self) -> PupilResult | None:
        with self._condition:
            if self._error is not None:
                raise RuntimeError("Pupil inference worker failed") from self._error
            result = self._latest
        if result is None or (
            time.perf_counter() - result.completed_at + result.age_ms / 1000
            > self.maximum_age_seconds
        ):
            return None
        return result

    def close(self) -> None:
        self._stop_event.set()
        with self._condition:
            self._running = False
            self._pending = None
            self._condition.notify_all()
        # Immediately clear the override even if a GPU kernel has stalled.
        # The same lock serializes sends and close, so it cannot publish a
        # result after the final invalid packet or close the socket twice.
        self._close_broadcaster()
        if self._thread.ident is not None:
            self._thread.join(timeout=2.0)

    def _send(self, values: tuple[float | None, float | None]) -> None:
        with self._broadcaster_lock:
            if not self._broadcaster_closed:
                self.broadcaster.send(values)

    def _close_broadcaster(self) -> None:
        with self._broadcaster_lock:
            if not self._broadcaster_closed:
                self._broadcaster_closed = True
                self.broadcaster.close()

    def _fresh(self, now: float, received_at: float) -> bool:
        age = now - received_at
        return math.isfinite(age) and 0.0 <= age <= self.maximum_age_seconds

    def _reset_temporal_state(self, calibration_before: tuple[bool, bool] | None = None) -> None:
        if isinstance(self.tracker, RelativePupilTracker):
            self.tracker.reset_temporal_state(calibration_before=calibration_before)

    def _run(self) -> None:
        expires_at: float | None = None
        previous_source_at: float | None = None
        try:
            while True:
                with self._condition:
                    while self._running:
                        now = time.perf_counter()
                        if expires_at is not None and now >= expires_at:
                            # Revoke once at the source frame's deadline, then
                            # sleep until a new pair or Stop. No idle heartbeat
                            # is needed before this worker owns a valid sample.
                            self._send((None, None))
                            expires_at = None
                            self._latest = None
                            self._reset_temporal_state()
                        if self._pending is not None:
                            if not self._fresh(now, self._pending[2]):
                                self._pending = None
                                self._dropped += 1
                                if self._latest is not None and not self._fresh(
                                    now, self._latest.completed_at - self._latest.age_ms / 1000,
                                ):
                                    self._latest = None
                                    self._reset_temporal_state()
                                continue
                            delay = self._cadence.delay(now) if self._cadence is not None else 0.0
                            if delay <= 0:
                                break
                        else:
                            delay = None
                        if expires_at is not None:
                            until_expiry = max(0.0, expires_at - now)
                            delay = until_expiry if delay is None else min(delay, until_expiry)
                        # The same predicate lock covers submit, deadline
                        # changes and close, so notifications cannot be lost.
                        self._condition.wait(timeout=delay)
                    if not self._running:
                        return
                    item = self._pending
                    self._pending = None
                    started = time.perf_counter()
                    if not self._fresh(started, item[2]):
                        self._dropped += 1
                        continue
                    if previous_source_at is not None and item[2] - previous_source_at > self.maximum_age_seconds:
                        # Warmup has no valid output/deadline yet. A new source
                        # frame after a gap must not complete an old partial fit.
                        self._reset_temporal_state()
                        self._latest = None
                    previous_source_at = item[2]
                    if self._cadence is not None:
                        self._cadence.started(started)
                strip, camera_ids, submitted_at = item
                calibration_before = self.tracker.calibrated_eyes if isinstance(self.tracker, RelativePupilTracker) else None
                cpu_started = time.thread_time()
                values = self.tracker.update(strip, camera_ids)
                worker_cpu_ms = (time.thread_time() - cpu_started) * 1000
                finished = time.perf_counter()
                with self._condition:
                    if not self._running:
                        return
                    # Detector completion is not publication. A scheduling stall
                    # while waiting for this lock must not renew an old pose.
                    published_at = time.perf_counter()
                    stale = not self._fresh(published_at, submitted_at)
                    if stale:
                        self._dropped += 1
                        self._reset_temporal_state(calibration_before)
                    self._completed += 1
                    result = PupilResult(
                        (None, None) if stale else values,
                        (None, None) if stale else self.tracker.detections,
                        ("processing too slow", "processing too slow") if stale else
                        (self.tracker.eyes[0].status, self.tracker.eyes[1].status),
                        self.tracker.backend, str(self.tracker.device), self.tracker.backend_notice,
                        (finished - started) * 1000, (published_at - submitted_at) * 1000,
                        self._dropped, published_at, getattr(self.tracker, "device_name", "CPU"),
                        worker_cpu_ms,
                        self._completed,
                    )
                    self._latest = result
                    self._send(result.values)
                    expires_at = (
                        submitted_at + self.maximum_age_seconds
                        if any(value is not None for value in result.values) else None
                    )
        except GPUReadbackCancelled as error:
            if not self._stop_event.is_set():
                with self._condition:
                    self._error = error
        except BaseException as error:
            with self._condition:
                self._error = error
        finally:
            self._close_broadcaster()
            set_cancelled = getattr(self.tracker, "set_readback_cancelled", None)
            if set_cancelled is not None:
                set_cancelled(None)
