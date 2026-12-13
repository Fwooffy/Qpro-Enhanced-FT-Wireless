"""Pupil scheduling checks use controlled detectors and no real sockets."""

import threading
import time
import unittest
from types import SimpleNamespace
from unittest import mock

import numpy as np

from pupil_inference import PupilInferenceWorker
from pupil_dilation import PupilDetection, RelativePupilEye, RelativePupilTracker
from gpu_readback import GPUReadbackCancelled


class Broadcaster:
    def __init__(self):
        self.sent = []
        self.closed = threading.Event()
        self.closes = 0

    def send(self, values):
        if self.closed.is_set():
            raise AssertionError("Output after broadcaster closed")
        self.sent.append(values)

    def close(self):
        self.sent.append((None, None))
        self.closes += 1
        self.closed.set()


class Tracker:
    def __init__(self, delay_first=False):
        self.eyes = (SimpleNamespace(status="tracking"), SimpleNamespace(status="tracking"))
        self.detections = (None, None)
        self.backend, self.device, self.backend_notice = "cpu", "cpu", ""
        self.inputs = []
        self.entered, self.release = threading.Event(), threading.Event()
        self.delay_first = delay_first

    def update(self, strip, camera_ids):
        value = int(strip[0, 0])
        self.inputs.append(value)
        if self.delay_first and len(self.inputs) == 1:
            self.entered.set()
            if not self.release.wait(3):
                raise RuntimeError("Test failed to release detector")
        return float(value), float(value)


def wait_until(predicate, timeout=1.0):
    deadline = time.perf_counter() + timeout
    while time.perf_counter() < deadline:
        if predicate():
            return
        time.sleep(0.005)
    raise AssertionError("Timed out waiting for worker")


class PupilWorkerTests(unittest.TestCase):
    def test_source_gap_restarts_uncommitted_warmup_without_idle_polling(self):
        for calibrated_left, gap in ((False, 1 / 24), (False, .499), (False, .5),
                                     (False, 10.0), (True, .499), (True, 10.0)):
            with self.subTest(calibrated_left=calibrated_left, source_gap=gap):
                clock = [100.0]
                test = self

                class Detector(RelativePupilTracker):
                    def __init__(self):
                        super().__init__(backend="cpu")
                        self.calls = 0
                        if calibrated_left:
                            self.eyes[0]._baseline = 30.0
                            self.eyes[0]._baseline_center = (200.0, 200.0)

                    def update(self, *_):
                        self.calls += 1
                        self.detections = (PupilDetection((200.0, 200.0), 30.0, 1.0),
                                           PupilDetection((200.0, 200.0), 20.0, 1.0))
                        return tuple(eye.update(detection) for eye, detection in zip(self.eyes, self.detections))

                class Condition:
                    waits = 0
                    def __enter__(self): return self
                    def __exit__(self, *_): pass
                    def notify(self): pass
                    notify_all = notify

                    def wait(self, timeout=None):
                        self.waits += 1
                        if self.waits <= 11:
                            if not calibrated_left:
                                test.assertIsNone(timeout)
                            clock[0] = 100.0 + (self.waits - 1) / 24
                            worker.submit(np.zeros((1, 1), np.uint8), [0, 1])
                        elif self.waits == 12:
                            test.assertEqual(tracker.calls, 11)
                            test.assertFalse(tracker.calibrated_eyes[1])
                            if not calibrated_left:
                                test.assertIsNone(timeout)
                            clock[0] += gap
                            worker.submit(np.zeros((1, 1), np.uint8), [0, 1])
                        elif self.waits == 13:
                            test.assertEqual(tracker.calls, 12)
                            if gap > worker.maximum_age_seconds:
                                test.assertFalse(tracker.calibrated_eyes[1])
                                test.assertEqual(len(tracker.eyes[1]._baseline_samples), 1)
                                test.assertIsNone(worker.latest().values[1])
                                if not calibrated_left:
                                    test.assertIsNone(timeout)
                            else:
                                test.assertTrue(tracker.calibrated_eyes[1])
                                test.assertEqual(worker.latest().values[1], 5.0)
                            if calibrated_left:
                                test.assertEqual(tracker.eyes[0]._baseline, 30.0)
                                test.assertEqual(worker.latest().values[0], 5.0)
                            worker.close()
                        else:
                            raise AssertionError("Unexpected warmup polling")

                tracker, broadcaster = Detector(), Broadcaster()
                with (mock.patch("pupil_inference.threading.Thread.start"),
                      mock.patch("pupil_inference.time.perf_counter", side_effect=lambda: clock[0])):
                    worker = PupilInferenceWorker(tracker, broadcaster)
                    worker._condition = Condition()
                    worker._run()
                self.assertIsNone(worker._error)

    def test_old_or_invalid_received_time_drops_without_detector_or_cadence(self):
        for received_at in (99.0, 101.0, float("nan"), float("inf")):
            with self.subTest(received_at=received_at):
                tracker, broadcaster = Tracker(), Broadcaster()
                clock = [100.0]
                waits = []
                test = self

                class Condition:
                    def __enter__(self): return self
                    def __exit__(self, *_): pass
                    def notify(self): pass
                    notify_all = notify

                    def wait(self, timeout=None):
                        waits.append(timeout)
                        if len(waits) == 1:
                            worker.submit(np.full((1, 1), 1, np.uint8), [0, 1], received_at=received_at)
                        elif len(waits) == 2:
                            test.assertIsNone(timeout)
                            test.assertEqual(tracker.inputs, [])
                            test.assertEqual(worker._dropped, 1)
                            test.assertIsNone(worker._cadence._last_started)
                            test.assertEqual(broadcaster.sent, [])
                            worker.submit(np.full((1, 1), 2, np.uint8), [0, 1], received_at=99.9)
                        elif len(waits) == 3:
                            test.assertEqual(tracker.inputs, [2])
                            test.assertEqual(worker.latest().dropped_frames, 1)
                            test.assertAlmostEqual(worker.latest().age_ms, 100)
                            worker.close()
                        else:
                            raise AssertionError("Unexpected worker polling")

                with (mock.patch("pupil_inference.threading.Thread.start"),
                      mock.patch("pupil_inference.time.perf_counter", side_effect=lambda: clock[0])):
                    worker = PupilInferenceWorker(tracker, broadcaster, maximum_fps=5)
                    worker._condition = Condition()
                    worker._run()
                self.assertIsNone(worker._error)
                self.assertEqual(len(waits), 3)

    def test_publication_lock_stall_rejects_completed_pose(self):
        clock = [100.0]
        detector_finished = [False]
        test = self

        class Detector(Tracker):
            def update(self, strip, camera_ids):
                values = super().update(strip, camera_ids)
                detector_finished[0] = True
                return values

        class Condition:
            waits = 0
            delayed = False
            def __enter__(self):
                if detector_finished[0] and not self.delayed:
                    self.delayed = True
                    clock[0] += .6
                return self
            def __exit__(self, *_): pass
            def notify(self): pass
            notify_all = notify

            def wait(self, timeout=None):
                self.waits += 1
                if self.waits == 1:
                    worker.submit(np.full((1, 1), 5, np.uint8), [0, 1])
                elif self.waits == 2:
                    test.assertEqual(broadcaster.sent, [(None, None)])
                    test.assertEqual(worker._latest.processing_ms, 0)
                    test.assertAlmostEqual(worker._latest.age_ms, 600)
                    test.assertEqual(worker._latest.dropped_frames, 1)
                    test.assertIsNone(worker.latest())
                    worker.close()
                else:
                    raise AssertionError("Unexpected worker polling")

        tracker, broadcaster = Detector(), Broadcaster()
        with (mock.patch("pupil_inference.threading.Thread.start"),
              mock.patch("pupil_inference.time.perf_counter", side_effect=lambda: clock[0])):
            worker = PupilInferenceWorker(tracker, broadcaster)
            worker._condition = Condition()
            worker._run()
        self.assertIsNone(worker._error)

    def test_rejected_completed_pose_cannot_seed_fresh_occlusion_hold(self):
        for calibrated in (False, True):
            with self.subTest(calibrated=calibrated):
                clock = [100.0]
                test = self

                class Detector(RelativePupilTracker):
                    def __init__(self):
                        super().__init__(backend="cpu")
                        self.eyes = (RelativePupilEye(baseline_frames=1), RelativePupilEye(baseline_frames=1))
                        self.calls = 0
                        if calibrated:
                            for eye in self.eyes:
                                eye._baseline = 20.0
                                eye._baseline_center = (200.0, 200.0)
                                eye._smoothed = 5.0

                    def update(self, *_):
                        self.calls += 1
                        detection = PupilDetection((200.0, 200.0), 28.0, 1.0) if self.calls == 1 else None
                        self.detections = (detection, detection)
                        values = tuple(eye.update(detection) for eye in self.eyes)
                        if self.calls == 1:
                            self._previous_centers[:] = [(200.0, 200.0)] * 2
                            clock[0] += .6
                        return values

                class Condition:
                    waits = 0
                    def __enter__(self): return self
                    def __exit__(self, *_): pass
                    def notify(self): pass
                    notify_all = notify

                    def wait(self, timeout=None):
                        self.waits += 1
                        if self.waits == 1:
                            worker.submit(np.zeros((1, 1), np.uint8), [0, 1])
                        elif self.waits == 2:
                            test.assertEqual(tracker.calibrated_eyes, (calibrated, calibrated))
                            if calibrated:
                                test.assertEqual(tuple(eye._baseline for eye in tracker.eyes), (20.0, 20.0))
                            test.assertEqual(tracker.detections, (None, None))
                            test.assertEqual(tracker._previous_centers, [None, None])
                            worker.submit(np.zeros((1, 1), np.uint8), [0, 1])
                        elif self.waits == 3:
                            test.assertEqual(worker.latest().values, (None, None))
                            test.assertEqual(worker.latest().dropped_frames, 1)
                            test.assertEqual(broadcaster.sent, [(None, None), (None, None)])
                            worker.close()
                        else:
                            raise AssertionError("Unexpected worker polling")

                tracker, broadcaster = Detector(), Broadcaster()
                with (mock.patch("pupil_inference.threading.Thread.start"),
                      mock.patch("pupil_inference.time.perf_counter", side_effect=lambda: clock[0])):
                    worker = PupilInferenceWorker(tracker, broadcaster)
                    worker._condition = Condition()
                    worker._run()
                self.assertIsNone(worker._error)

    def test_idle_waits_once_for_expiry_then_only_submit_or_stop(self):
        tracker, broadcaster = Tracker(), Broadcaster()
        clock = [100.0]
        waits = []

        class ScriptedCondition:
            def __enter__(self):
                return self

            def __exit__(self, *_):
                pass

            def notify(self):
                pass

            notify_all = notify

            def wait(self, timeout=None):
                waits.append(timeout)
                if len(waits) == 1:
                    self_test.assertIsNone(timeout)
                    self_test.assertEqual(broadcaster.sent, [])
                    clock[0] += 10.0
                    worker.submit(np.full((1, 1), 5, np.uint8), [0, 1])
                elif len(waits) in (2, 4):
                    self_test.assertAlmostEqual(timeout, worker.maximum_age_seconds)
                    clock[0] += timeout
                elif len(waits) == 3:
                    self_test.assertIsNone(timeout)
                    self_test.assertEqual(broadcaster.sent, [(5.0, 5.0), (None, None)])
                    # Ten simulated idle seconds cause no periodic wake/send.
                    clock[0] += 10.0
                    worker.submit(np.full((1, 1), 6, np.uint8), [0, 1])
                elif len(waits) == 5:
                    self_test.assertIsNone(timeout)
                    self_test.assertEqual(broadcaster.sent,
                                          [(5.0, 5.0), (None, None), (6.0, 6.0), (None, None)])
                    worker.close()
                else:
                    raise AssertionError("Unexpected idle polling")

        self_test = self
        with (mock.patch("pupil_inference.threading.Thread.start"),
              mock.patch("pupil_inference.time.perf_counter", side_effect=lambda: clock[0])):
            worker = PupilInferenceWorker(tracker, broadcaster)
            worker._condition = ScriptedCondition()
            worker._run()
        self.assertIsNone(worker._error)
        self.assertEqual(tracker.inputs, [5, 6])
        self.assertEqual(len(waits), 5)
        self.assertEqual(broadcaster.closes, 1)

    def test_expiry_interrupts_budget_wait_and_stop_discards_pending_pair(self):
        tracker, broadcaster = Tracker(), Broadcaster()
        clock = [100.0]
        waits = []

        class ScriptedCondition:
            def __enter__(self):
                return self

            def __exit__(self, *_):
                pass

            def notify(self):
                pass

            notify_all = notify

            def wait(self, timeout=None):
                waits.append(timeout)
                if len(waits) == 1:
                    worker.submit(np.full((1, 1), 5, np.uint8), [0, 1])
                elif len(waits) == 2:
                    clock[0] += .01
                    worker.submit(np.full((1, 1), 6, np.uint8), [0, 1])
                elif len(waits) == 3:
                    clock[0] += timeout
                elif len(waits) == 4:
                    self_test.assertEqual(broadcaster.sent, [(5.0, 5.0), (None, None)])
                    worker.close()
                else:
                    raise AssertionError("Unexpected wake")

        self_test = self
        with (mock.patch("pupil_inference.threading.Thread.start"),
              mock.patch("pupil_inference.time.perf_counter", side_effect=lambda: clock[0])):
            worker = PupilInferenceWorker(tracker, broadcaster, maximum_fps=5)
            worker.maximum_age_seconds = .03
            worker._condition = ScriptedCondition()
            worker._run()
        self.assertIsNone(worker._error)
        self.assertIsNone(waits[0])
        for actual, expected in zip(waits[1:], (.03, .02, .17)):
            self.assertAlmostEqual(actual, expected)
        self.assertEqual(tracker.inputs, [5])
        self.assertIsNone(worker._pending)

    def test_stop_cancels_gpu_wait_without_cpu_fallback_or_worker_error(self):
        class CancelledTracker(Tracker):
            def set_readback_cancelled(self, cancelled):
                self.cancelled = cancelled

            def update(self, *_):
                self.entered.set()
                while not self.cancelled():
                    time.sleep(.001)
                raise GPUReadbackCancelled("Stopped GPU wait")

        tracker, broadcaster = CancelledTracker(), Broadcaster()
        worker = PupilInferenceWorker(tracker, broadcaster)
        worker.submit(np.zeros((1, 1), np.uint8), [0, 1])
        self.assertTrue(tracker.entered.wait(1))
        worker.close()
        self.assertFalse(worker._thread.is_alive())
        self.assertIsNone(worker.latest())
        self.assertIsNone(tracker.cancelled)
        self.assertEqual(broadcaster.sent, [(None, None)])

    def test_completed_result_reports_worker_cpu_separately_from_wall_time(self):
        from unittest import mock

        tracker, broadcaster = Tracker(delay_first=True), Broadcaster()
        with mock.patch("pupil_inference.time.thread_time", side_effect=(1, 1.004)):
            worker = PupilInferenceWorker(tracker, broadcaster)
            try:
                worker.submit(np.zeros((1, 1), np.uint8), [0, 1])
                self.assertTrue(tracker.entered.wait(1))
                time.sleep(.025)
                tracker.release.set()
                wait_until(lambda: worker.latest() is not None)
                result = worker.latest()
                self.assertAlmostEqual(result.worker_cpu_ms, 4.0)
                self.assertGreater(result.processing_ms, result.worker_cpu_ms)
            finally:
                tracker.release.set()
                worker.close()

    def test_only_newest_pending_pair_is_processed(self):
        tracker, broadcaster = Tracker(delay_first=True), Broadcaster()
        worker = PupilInferenceWorker(tracker, broadcaster)
        try:
            worker.submit(np.full((1, 1), 1, np.uint8), [0, 1])
            self.assertTrue(tracker.entered.wait(1))
            worker.submit(np.full((1, 1), 2, np.uint8), [0, 1])
            worker.submit(np.full((1, 1), 3, np.uint8), [0, 1])
            tracker.release.set()
            wait_until(lambda: worker.latest() is not None and worker.latest().values == (3.0, 3.0))
            self.assertEqual(tracker.inputs, [1, 3])
            self.assertEqual(worker.latest().dropped_frames, 1)
        finally:
            tracker.release.set()
            worker.close()

    def test_slow_result_is_invalid_and_feed_stall_expires_output(self):
        tracker, broadcaster = Tracker(delay_first=True), Broadcaster()
        worker = PupilInferenceWorker(tracker, broadcaster)
        worker.maximum_age_seconds = 0.03
        try:
            worker.submit(np.full((1, 1), 1, np.uint8), [0, 1])
            self.assertTrue(tracker.entered.wait(1))
            time.sleep(0.04)
            tracker.release.set()
            wait_until(lambda: len(broadcaster.sent) > 0)
            self.assertEqual(broadcaster.sent[0], (None, None))
            self.assertIsNone(worker.latest())
            worker.submit(np.full((1, 1), 2, np.uint8), [0, 1])
            wait_until(lambda: (2.0, 2.0) in broadcaster.sent)
            wait_until(lambda: broadcaster.sent[-1] == (None, None))
        finally:
            tracker.release.set()
            worker.close()

    def test_close_clears_output_before_blocked_detector_finishes(self):
        tracker, broadcaster = Tracker(delay_first=True), Broadcaster()
        worker = PupilInferenceWorker(tracker, broadcaster)
        worker.submit(np.full((1, 1), 1, np.uint8), [0, 1])
        self.assertTrue(tracker.entered.wait(1))
        closing = threading.Thread(target=worker.close)
        closing.start()
        try:
            self.assertTrue(broadcaster.closed.wait(0.5))
            tracker.release.set()
            closing.join(1)
            self.assertFalse(closing.is_alive())
            self.assertEqual(broadcaster.sent, [(None, None)])
            self.assertEqual(broadcaster.closes, 1)
            worker.close()
            self.assertEqual(broadcaster.closes, 1)
        finally:
            tracker.release.set()
            closing.join(3)
            worker.close()

    def test_latest_expires_from_frame_age_not_just_completion_time(self):
        from pupil_inference import PupilResult
        tracker, broadcaster = Tracker(), Broadcaster()
        worker = PupilInferenceWorker(tracker, broadcaster)
        try:
            # This frame completed now but already spent 490ms being processed.
            now = time.perf_counter()
            worker._latest = PupilResult((5.0, 5.0), (None, None), ("tracking", "tracking"),
                                         "cpu", "cpu", "", 490, 490, 0, now)
            self.assertIsNotNone(worker.latest())
            time.sleep(0.02)
            self.assertIsNone(worker.latest())
        finally:
            worker.close()


if __name__ == "__main__":
    unittest.main()
