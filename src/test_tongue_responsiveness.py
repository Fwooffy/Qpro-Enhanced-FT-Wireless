"""Behavioral checks for tongue delay, steady poses, and preview overhead."""

import threading
import time
import unittest
from dataclasses import replace
from unittest import mock

import cv2
import numpy as np
import torch

from tongue_model_preview import (
    LiveTongueModelPreview, TongueBroadcaster, TongueInferenceWorker,
    TONGUE_PACKET, TongueMotionFilter, TonguePrediction, smooth_tongue_output,
)
from gpu_readback import GPUReadbackCancelled


class TongueResponsivenessTests(unittest.TestCase):
    names = ["visibility", "extension", "horizontal", "cheekPuffLeft", "cheekPuffRight"]
    default_alpha = 1.0 - 0.88 * 0.55

    def _sequence_preview(self, poses, *, smoothing=0.12, visibility_mode="weighted"):
        class Model(torch.nn.Module):
            def forward(self, _inputs):
                return torch.as_tensor([next(poses)], dtype=torch.float32)

        poses = iter(poses)
        checkpoint = {"targetNames": ["visibility", "extension", "horizontal"],
                      "imageSize": 32, "modelState": {},
                      "visibilityGate": {"cameraWeight": 0.6, "threshold": 0.5}}
        with (mock.patch("tongue_model_preview.load_model_checkpoint", return_value=checkpoint),
              mock.patch("tongue_model_preview.create_model", return_value=Model())):
            return LiveTongueModelPreview("gate.pt", device_name="cpu", smoothing=smoothing,
                                          visibility_mode=visibility_mode)

    def test_expired_camera_stream_reacquires_only_the_current_pose(self):
        strip = np.zeros((400, 800), np.uint8)
        names = ["TongueOut"]
        extended_left = (0.98, 0.8, -0.7)
        extended_right = (0.92, 0.8, 0.7)
        retracted = (0.08, 0.0, 0.0)
        for prior, fresh in ((extended_left, retracted), (extended_left, extended_right),
                             (retracted, extended_right)):
            with self.subTest(prior=prior, fresh=fresh):
                preview = self._sequence_preview([prior] * 12 + [fresh])
                with mock.patch("tongue_model_preview.socket.socket") as socket:
                    broadcaster = TongueBroadcaster(enabled=True)
                try:
                    for frame in range(12):
                        now = 10 + frame / 24
                        with (mock.patch("tongue_model_preview.time.perf_counter", return_value=now),
                              mock.patch("tongue_model_preview.time.monotonic_ns", return_value=int(now * 1e9))):
                            native = {"arrivalMonotonicNs": int(now * 1e9), "faceFlags": 1, "values": [1.0]}
                            prediction = preview.predict(strip, native, names)
                            broadcaster.send_prediction(prediction, preview.target_names)
                    previous_values = TONGUE_PACKET.unpack(socket.return_value.sendto.call_args.args[0])[4:]
                    self.assertAlmostEqual(previous_values[0], prior[1])
                    self.assertAlmostEqual(previous_values[3], abs(prior[2]))

                    restart = now + 0.301
                    with (mock.patch("tongue_model_preview.time.perf_counter", return_value=restart),
                          mock.patch("tongue_model_preview.time.monotonic_ns", return_value=int(restart * 1e9))):
                        prediction = preview.predict(strip, native, names)
                        broadcaster.send_prediction(prediction, preview.target_names)
                    packet = TONGUE_PACKET.unpack(socket.return_value.sendto.call_args.args[0])
                    self.assertEqual(packet[2], 1)
                    self.assertEqual(prediction.native_status, "stale")
                    self.assertEqual(prediction.visible, fresh == extended_right)
                    np.testing.assert_array_equal(prediction.values, np.asarray(fresh, np.float32))
                    self.assertEqual(packet[7], 0.0)  # No previous left direction on the wire.
                    if prediction.visible:
                        self.assertGreater(packet[8], 0.0)
                        self.assertGreater(packet[4], 0.0)
                    else:
                        np.testing.assert_array_equal(packet[4:], np.zeros(12))
                finally:
                    broadcaster.close()

    def test_packet_slew_restarts_only_after_bridge_freshness_expires(self):
        visible = TonguePrediction(np.asarray([0.8]), 0, 1, True, 1)
        hidden = replace(visible, visible=False)
        for gap, has_previous_pose in ((0.299, True), (0.300, True), (0.301, False)):
            with self.subTest(gap=gap), mock.patch("tongue_model_preview.socket.socket") as socket:
                broadcaster = TongueBroadcaster(enabled=True)
                try:
                    with mock.patch("tongue_model_preview.time.perf_counter", side_effect=(10.0, 10.0 + gap)):
                        broadcaster.send_prediction(visible, ["extension"])
                        broadcaster.send_prediction(hidden, ["extension"])
                    packet = TONGUE_PACKET.unpack(socket.return_value.sendto.call_args.args[0])
                    self.assertEqual(packet[4] > 0, has_previous_pose)
                finally:
                    broadcaster.close()

    def test_visibility_mode_switch_does_not_carry_a_previous_gate_hold(self):
        preview = self._sequence_preview([(0.9, 0.8, 0.7), (0.9, 0.8, 0.7)],
                                         visibility_mode="camera")
        strip = np.zeros((400, 800), np.uint8)
        with mock.patch("tongue_model_preview.time.perf_counter", return_value=10.0):
            self.assertTrue(preview.predict(strip, None, []).visible)
        preview.visibility_mode = "native"
        with mock.patch("tongue_model_preview.time.perf_counter", return_value=10.04):
            prediction = preview.predict(strip, None, [])
        self.assertFalse(prediction.visible)
        self.assertEqual(prediction.fused_visibility, 0.0)

    def test_pose_filters_follow_frame_cadence_when_inference_completion_jitters(self):
        strip = np.zeros((400, 800), np.uint8)
        results = []
        for completion_gap in (.002, .12):
            preview = self._sequence_preview([(0.8, 0.5, 0.05), (0.78, 0.49, 0.07)],
                                             visibility_mode="camera")
            with mock.patch("tongue_model_preview.time.perf_counter", return_value=10.005):
                preview.predict(strip, None, [], sampled_at=10.0)
            frame_at = 10 + 1 / 72
            with mock.patch("tongue_model_preview.time.perf_counter", return_value=frame_at + completion_gap):
                prediction = preview.predict(strip, None, [], sampled_at=frame_at)
            results.append(prediction)
        np.testing.assert_array_equal(results[0].values, results[1].values)
        self.assertEqual(results[0].fused_visibility, results[1].fused_visibility)

    def test_confirmed_retraction_releases_early_without_reopening_from_old_confidence(self):
        strip = np.zeros((400, 800), np.uint8)
        names = ["TongueOut"]
        for mode in ("weighted", "agreement", "native", "camera"):
            for native_available in (True, False):
                with self.subTest(mode=mode, native_available=native_available):
                    poses = [(0.98, 0.6, -0.7), (0.03, 0.04, 0), (0.03, 0.04, 0),
                             (0.03, 0.04, 0), (0.30, 0.1, 0)]
                    preview = self._sequence_preview(poses, smoothing=0.12, visibility_mode=mode)
                    results = []
                    for step, values in enumerate(poses):
                        sampled_at = 10 + step / 24
                        now_ns = round(sampled_at * 1e9)
                        native = {"arrivalMonotonicNs": now_ns, "faceFlags": 1,
                                  "values": [1.0 if step == 0 else 0.0]}
                        with (mock.patch("tongue_model_preview.time.perf_counter", return_value=sampled_at),
                              mock.patch("tongue_model_preview.time.monotonic_ns", return_value=now_ns)):
                            results.append(preview.predict(strip,
                                native if native_available or step == 0 else None, names, sampled_at=sampled_at))
                    self.assertTrue(all(result.visible for result in results[:3]))
                    early_release = native_available and mode in {"weighted", "agreement"}
                    self.assertEqual(results[3].visible, not early_release)
                    self.assertEqual(results[4].visible, not early_release)
                    if early_release:
                        self.assertAlmostEqual(float(results[3].values[0]), poses[3][0])

    def test_single_confirmed_low_sample_keeps_existing_visible_pose(self):
        strip = np.zeros((400, 800), np.uint8)
        poses = [(0.98, .6, 0), (.03, .025, 0), (.95, .5, 0)]
        preview = self._sequence_preview(poses, smoothing=1)
        for step in range(len(poses)):
            frame_at = 10 + step / 24
            now_ns = round(frame_at * 1e9)
            native = {"arrivalMonotonicNs": now_ns, "faceFlags": 1, "values": [0.0 if step == 1 else 1.0]}
            with (mock.patch("tongue_model_preview.time.perf_counter", return_value=frame_at),
                  mock.patch("tongue_model_preview.time.monotonic_ns", return_value=now_ns)):
                prediction = preview.predict(strip, native, ["TongueOut"], sampled_at=frame_at)
            self.assertTrue(prediction.visible)

    def test_mouth_closure_requires_conservative_visibility_with_fresh_native_input(self):
        strip = np.zeros((400, 800), np.uint8)
        preview = self._sequence_preview([(0.7, 0.7, 0.0)] * 3, visibility_mode="camera")
        for step, (reference, expected) in enumerate(((0.0, False), (0.5, True), (None, False))):
            with self.subTest(native=reference):
                frame_at = 10 + step / 24
                now_ns = round(frame_at * 1e9)
                native = (None if reference is None else
                          {"arrivalMonotonicNs": now_ns, "faceFlags": 1, "values": [reference]})
                with (mock.patch("tongue_model_preview.time.perf_counter", return_value=frame_at),
                      mock.patch("tongue_model_preview.time.monotonic_ns", return_value=now_ns)):
                    prediction = preview.predict(strip, native, ["TongueOut"], sampled_at=frame_at)
                self.assertTrue(prediction.visible)
                self.assertEqual(prediction.mouth_evidence, expected)

    def test_mouth_evidence_change_publishes_without_waiting_for_keepalive(self):
        prediction = TonguePrediction(np.asarray([0.1], np.float32), 0.0, 0.7, True, 1.0)
        with mock.patch("tongue_model_preview.socket.socket") as socket:
            broadcaster = TongueBroadcaster(enabled=True)
        try:
            with mock.patch("tongue_model_preview.time.perf_counter", side_effect=(10.0, 10.04, 10.08, 10.12)):
                broadcaster.send_prediction(prediction, ["extension"])
                broadcaster.send_prediction(prediction, ["extension"])
                broadcaster.send_prediction(replace(prediction, mouth_evidence=True), ["extension"])
                broadcaster.send_prediction(prediction, ["extension"])
            broadcaster.toggle()
            packets = [TONGUE_PACKET.unpack(call.args[0]) for call in socket.return_value.sendto.call_args_list]
            self.assertEqual([packet[2] for packet in packets], [1, 3, 1, 0])
            self.assertTrue(all(packet[4:] == packets[0][4:] for packet in packets[:3]))
        finally:
            broadcaster.close()

    def test_stop_cancels_gpu_wait_without_publishing_or_worker_error(self):
        entered = threading.Event()

        class Preview:
            target_names = ["extension"]

            def set_readback_cancelled(self, cancelled):
                self.cancelled = cancelled

            def predict(self, *_, sampled_at=None):
                entered.set()
                while not self.cancelled():
                    time.sleep(.001)
                raise GPUReadbackCancelled("Stopped GPU wait")

        preview, broadcaster = Preview(), mock.Mock(enabled=True)
        worker = TongueInferenceWorker(preview, broadcaster, render_preview=False)
        worker.submit(np.zeros((1, 1)), None, [])
        self.assertTrue(entered.wait(1))
        worker.close()
        self.assertFalse(worker._thread.is_alive())
        self.assertEqual(worker.latest(), (None, None))
        self.assertIsNone(preview.cancelled)
        broadcaster.send_prediction.assert_not_called()

    def test_completed_result_records_actual_worker_cpu_time(self):
        class Preview:
            target_names = ["extension"]

            def predict(self, *_, sampled_at=None):
                time.sleep(.02)
                return TonguePrediction(np.asarray([0.7]), 0, 1, True, 1)

        broadcaster = mock.Mock(enabled=True)
        with mock.patch("tongue_model_preview.time.thread_time", side_effect=(1, 1.002)):
            worker = TongueInferenceWorker(Preview(), broadcaster, render_preview=False)
            try:
                worker.submit(np.zeros((1, 1)), None, [])
                deadline = time.monotonic() + 1
                while worker.latest()[0] is None and time.monotonic() < deadline:
                    time.sleep(.001)
                result, _ = worker.latest()
                self.assertIsNotNone(result)
                self.assertAlmostEqual(result.worker_cpu_ms, 2.0)
                self.assertGreater(result.pipeline_ms, result.worker_cpu_ms)
            finally:
                worker.close()

    def test_large_movement_reaches_target_sooner_without_overshooting(self):
        for fps in (12, 24, 48, 72):
            with self.subTest(fps=fps):
                motion = TongueMotionFilter(self.default_alpha, self.names)
                initial = np.zeros(5, np.float32)
                target = np.asarray([0.0, 0.8, -0.8, 0.0, 0.0], np.float32)
                motion.update(initial, 0.0)
                previous = initial
                reached_at = None
                for frame in range(1, fps + 1):
                    current = motion.update(target, frame / fps)
                    self.assertGreaterEqual(current[1], previous[1])
                    self.assertLessEqual(current[1], target[1])
                    self.assertLessEqual(current[2], previous[2])
                    self.assertGreaterEqual(current[2], target[2])
                    if reached_at is None and current[1] >= 0.95 * target[1]:
                        reached_at = frame / fps
                    previous = current
                self.assertIsNotNone(reached_at)
                self.assertLessEqual(reached_at, 0.15)

    def test_small_steady_pose_noise_is_filtered(self):
        motion = TongueMotionFilter(self.default_alpha, self.names)
        motion.update(np.full(5, 0.4, np.float32), 0.0)
        outputs = []
        for frame in range(1, 61):
            values = np.full(5, 0.4 + (0.02 if frame % 2 else -0.02), np.float32)
            outputs.append(motion.update(values, frame / 24)[1])
        self.assertLess(np.ptp(outputs[10:]), 0.02)

    def test_visibility_and_cheeks_keep_ordinary_smoothing(self):
        motion = TongueMotionFilter(self.default_alpha, self.names)
        motion.update(np.zeros(5, np.float32), 0.0)
        values = motion.update(np.ones(5, np.float32), 1 / 24)
        np.testing.assert_allclose(values[[0, 3, 4]], self.default_alpha)
        self.assertGreater(values[1], values[0])
        self.assertGreater(values[2], values[0])

    def test_small_response_is_consistent_across_camera_rates(self):
        results = []
        for fps in (12, 24, 48, 72):
            motion = TongueMotionFilter(self.default_alpha, self.names)
            motion.update(np.zeros(5, np.float32), 0.0)
            for frame in range(1, fps + 1):
                values = motion.update(np.full(5, 0.04, np.float32), frame / fps)
            results.append(values)
        np.testing.assert_allclose(results, np.full((4, 5), 0.04), atol=1e-6)

    def test_no_smoothing_is_exact_and_invalid_model_outputs_fail(self):
        motion = TongueMotionFilter(1.0, self.names)
        for frame in range(3):
            values = np.asarray([0.1, 0.9, -0.7, 0.8, 0.1], np.float32) / (frame + 1)
            np.testing.assert_array_equal(motion.update(values, frame / 24), values)
        for invalid in (np.zeros(4), np.full(5, np.nan), np.full(5, np.inf)):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                motion.update(invalid, 1.0)

    def test_output_follows_72hz_and_preserves_small_changes(self):
        target_names = ["extension"]
        socket = mock.Mock()
        with mock.patch("tongue_model_preview.socket.socket", return_value=socket):
            broadcaster = TongueBroadcaster(enabled=True)
        packets = []
        broadcaster._send = lambda values, *, enabled: packets.append(values.copy())
        try:
            for frame in range(72):
                prediction = TonguePrediction(np.asarray([frame / 100], np.float32),
                                              0, 1, True, 1)
                with mock.patch("tongue_model_preview.time.perf_counter", return_value=10 + frame / 72):
                    broadcaster.send_prediction(prediction, target_names)
            self.assertEqual(len(packets), 72)
            self.assertAlmostEqual(packets[-1][0], 0.71, places=6)
        finally:
            broadcaster.close()

    def test_direction_reversals_send_one_side_and_preserve_signed_motion(self):
        names = ["extension", "vertical", "horizontal", "twist", "curl_up"]
        pairs = ((1, 2), (4, 3), (11, 10))
        for fps in (24, 48, 72):
            with self.subTest(fps=fps), mock.patch("tongue_model_preview.socket.socket") as socket:
                broadcaster = TongueBroadcaster(enabled=True)
                previous = np.zeros(12, np.float32)
                saw_legacy_overlap = False
                try:
                    for frame in range(2 * fps):
                        direction = 0.82 if frame < fps else -0.67
                        target = np.zeros(12, np.float32)
                        target[0], target[7] = 0.32, 0.4
                        for positive, negative in pairs:
                            target[positive], target[negative] = max(direction, 0), max(-direction, 0)
                        now = 10 + frame / fps
                        previous = smooth_tongue_output(previous, target, 1 / fps if frame else 1 / 24)
                        values = np.asarray([0.32, direction, direction, direction, 0.4], np.float32)
                        prediction = TonguePrediction(values, 0.0, 0.9, True, 1.0)
                        with mock.patch("tongue_model_preview.time.perf_counter", return_value=now):
                            broadcaster.send_prediction(prediction, names)
                        packet = TONGUE_PACKET.unpack(socket.return_value.sendto.call_args.args[0])[4:]
                        self.assertAlmostEqual(packet[0], previous[0], places=5)
                        self.assertAlmostEqual(packet[7], previous[7], places=5)
                        for positive, negative in pairs:
                            saw_legacy_overlap |= bool(previous[positive] and previous[negative])
                            self.assertFalse(packet[positive] and packet[negative])
                            self.assertAlmostEqual(packet[positive] - packet[negative],
                                                   previous[positive] - previous[negative], places=5)
                finally:
                    broadcaster.close()
                self.assertTrue(saw_legacy_overlap)

    def test_motion_after_quiet_frames_uses_sample_time_instead_of_udp_time(self):
        names = ["extension"]
        for quiet_frames in (1, 14, 32):
            with self.subTest(quiet_frames=quiet_frames), mock.patch("tongue_model_preview.socket.socket") as socket:
                broadcaster = TongueBroadcaster(enabled=True)
                try:
                    for frame in range(quiet_frames + 1):
                        sampled_at = 10 + frame / 72
                        extension = 1.0 if frame == quiet_frames else 0.0
                        prediction = TonguePrediction(np.asarray([extension], np.float32),
                                                      0.0, 0.9, True, 1.0, sampled_at=sampled_at)
                        # Final inference completes a little later than the
                        # quiet ones. Publication jitter cannot alter the step.
                        now = sampled_at + (0.023 if extension else 0.002)
                        with mock.patch("tongue_model_preview.time.perf_counter", return_value=now):
                            broadcaster.send_prediction(prediction, names)
                    packet = TONGUE_PACKET.unpack(socket.return_value.sendto.call_args.args[0])[4:]
                    self.assertAlmostEqual(packet[0], 10 / 72, places=6)
                finally:
                    broadcaster.close()

    def test_output_rise_and_fall_are_short_but_analog(self):
        for fps in (24, 48, 72):
            with self.subTest(fps=fps):
                values = np.zeros(12, np.float32)
                target = np.ones(12, np.float32)
                values = smooth_tongue_output(values, target, 1 / fps)
                self.assertTrue(np.all((values > 0) & (values < 1)))
                for _ in range(round(fps * 0.15)):
                    values = smooth_tongue_output(values, target, 1 / fps)
                np.testing.assert_allclose(values, target, atol=1e-6)
                values = smooth_tongue_output(values, np.zeros(12), 1 / fps)
                self.assertTrue(np.all((values > 0) & (values < 1)))
                for _ in range(round(fps * 0.15)):
                    values = smooth_tongue_output(values, np.zeros(12), 1 / fps)
                np.testing.assert_allclose(values, 0, atol=1e-6)

    def test_disabling_output_waits_for_publication_and_sends_off_last(self):
        publishing = threading.Event()
        release = threading.Event()
        disabled = threading.Event()
        flags = []
        with mock.patch("tongue_model_preview.socket.socket"):
            broadcaster = TongueBroadcaster(enabled=True)

        def send(_values, *, enabled):
            if enabled:
                publishing.set()
                release.wait(1)
            flags.append(enabled)

        def disable():
            broadcaster.toggle()
            disabled.set()

        broadcaster._send = send
        prediction = TonguePrediction(np.asarray([0.7]), 0, 1, True, 1)
        publisher = threading.Thread(target=broadcaster.send_prediction,
                                     args=(prediction, ["extension"]))
        toggler = threading.Thread(target=disable)
        try:
            publisher.start()
            self.assertTrue(publishing.wait(1))
            toggler.start()
            self.assertFalse(disabled.wait(0.02))
            release.set()
            self.assertTrue(disabled.wait(1))
            publisher.join(1)
            toggler.join(1)
            broadcaster.send_prediction(prediction, ["extension"])
            self.assertEqual(flags, [True, False])
        finally:
            release.set()
            publisher.join(1)
            if toggler.ident is not None:
                toggler.join(1)
            broadcaster.close()
            broadcaster.close()
            self.assertFalse(broadcaster.toggle())

    def test_stale_result_restores_native_output_and_fresh_results_can_resume(self):
        with mock.patch("tongue_model_preview.socket.socket"):
            broadcaster = TongueBroadcaster(enabled=True)
        flags = []
        broadcaster._send = lambda _values, *, enabled: flags.append(enabled)
        fresh = TonguePrediction(np.asarray([0.7]), 0, 1, True, 1, pipeline_ms=20)
        try:
            broadcaster.send_prediction(fresh, ["extension"])
            for age in (301, 400, 500, 501, 800, float("nan"), float("inf"), -1):
                broadcaster.send_prediction(replace(fresh, pipeline_ms=age), ["extension"])
            self.assertEqual(flags, [True, False])
            broadcaster.send_prediction(fresh, ["extension"])
            self.assertEqual(flags, [True, False, True])
        finally:
            broadcaster.close()

    def test_tongue_freshness_boundary_matches_bridge_timeout(self):
        with mock.patch("tongue_model_preview.socket.socket"):
            broadcaster = TongueBroadcaster(enabled=True)
        flags = []
        broadcaster._send = lambda _values, *, enabled: flags.append(enabled)
        prediction = TonguePrediction(np.asarray([0.7]), 0, 1, True, 1, pipeline_ms=300)
        try:
            broadcaster.send_prediction(prediction, ["extension"])
            broadcaster.send_prediction(replace(prediction, pipeline_ms=300.001), ["extension"])
            self.assertEqual(flags, [True, False])
        finally:
            broadcaster.close()

    def test_delayed_publication_uses_both_elapsed_result_age_and_source_timestamp(self):
        with mock.patch("tongue_model_preview.socket.socket"):
            broadcaster = TongueBroadcaster(enabled=True)
        broadcaster._send = mock.Mock()
        fresh = TonguePrediction(np.asarray([.7]), 0, 1, True, 1, pipeline_ms=10)
        try:
            with mock.patch("tongue_model_preview.time.perf_counter", return_value=20):
                for expired in (replace(fresh, age_ms=295), replace(fresh, sampled_at=19.65)):
                    broadcaster.send_prediction(replace(fresh, sampled_at=19.99), ["extension"])
                    broadcaster.send_prediction(expired, ["extension"])
                    broadcaster.send_prediction(expired, ["extension"])
                broadcaster.send_prediction(fresh, ["extension"])
            self.assertEqual([call.kwargs["enabled"] for call in broadcaster._send.call_args_list],
                             [True, False, True, False, True])
        finally:
            broadcaster.close()

    def test_rejected_stale_pose_cannot_seed_a_fresh_hidden_pose(self):
        for smoothing in (0.35, 1.0):
            with self.subTest(smoothing=smoothing):
                clock = [10.0]

                class Model(torch.nn.Module):
                    def __init__(self):
                        super().__init__()
                        self.frames = iter(((0.6, [0.9, 0.8, -0.7]), (0.01, [0, 0, 0])) * 3)

                    def forward(self, _inputs):
                        delay, values = next(self.frames)
                        clock[0] += delay
                        return torch.tensor([values], dtype=torch.float32)

                checkpoint = {"targetNames": ["visibility", "extension", "horizontal"],
                              "imageSize": 32, "modelState": {}}
                with (
                    mock.patch("tongue_model_preview.torch.load", return_value=checkpoint),
                    mock.patch("tongue_model_preview.create_model", return_value=Model()),
                    mock.patch("tongue_model_preview.validated_torch_device_name", return_value="cpu"),
                ):
                    preview = LiveTongueModelPreview("gate.pt", smoothing=smoothing,
                                                    visibility_mode="camera")
                with mock.patch("tongue_model_preview.socket.socket"):
                    broadcaster = TongueBroadcaster(enabled=True)
                sent = []
                broadcaster._send = lambda values, *, enabled: sent.append((enabled, values.copy()))
                with (mock.patch("tongue_model_preview.time.perf_counter", side_effect=lambda: clock[0]),
                      mock.patch("tongue_model_preview.print") as status_log):
                    worker = TongueInferenceWorker(preview, broadcaster, render_preview=False)
                    try:
                        for frame in range(1, 7):
                            worker.submit(np.zeros((400, 800), np.uint8), None, [])
                            deadline = time.monotonic() + 1
                            while time.monotonic() < deadline:
                                prediction, _ = worker.latest()
                                if prediction is not None and prediction.completed_frames == frame:
                                    break
                                time.sleep(0.001)
                            else:
                                self.fail("Inference did not finish")
                        self.assertEqual([enabled for enabled, _ in sent], [False, True] * 3)
                        self.assertFalse(prediction.visible)
                        np.testing.assert_array_equal(prediction.values, [0, 0, 0])
                        np.testing.assert_array_equal(sent[-1][1], np.zeros(12))
                        messages = [str(call.args[0]) for call in status_log.call_args_list]
                        self.assertEqual(sum("TONGUE_OUTPUT_STALE" in value for value in messages), 1)
                        self.assertEqual(sum("TONGUE_OUTPUT_RECOVERED" in value for value in messages), 1)
                        # Repeated slow/fresh alternation within five seconds
                        # must not flood Activity with warning/recovery pairs.
                        self.assertTrue(any("native tongue values" in value for value in messages))
                    finally:
                        worker.close()
                        broadcaster.close()

    def test_avatar_output_and_status_publish_before_slow_preview_render(self):
        rendering = threading.Event()
        release = threading.Event()

        class Preview:
            target_names = ["extension"]

            def predict(self, *_, sampled_at=None):
                return TonguePrediction(np.asarray([0.7]), 0, 1, True, 1)

            def render(self, *_args, **_kwargs):
                rendering.set()
                release.wait(1)
                return np.zeros((1, 1))

        broadcaster = mock.Mock(enabled=True)
        worker = TongueInferenceWorker(Preview(), broadcaster)
        try:
            worker.submit(np.zeros((1, 1)), None, [])
            self.assertTrue(rendering.wait(1))
            broadcaster.send_prediction.assert_called_once()
            prediction, image = worker.latest()
            self.assertIsNotNone(prediction)
            self.assertIsNone(image)
            self.assertEqual(prediction.completed_frames, 1)
            first_age = prediction.age_ms
            time.sleep(0.01)
            self.assertGreater(worker.latest()[0].age_ms, first_age)
        finally:
            release.set()
            worker.close()

    def test_ambiguous_native_source_warns_once_only_when_tongue_output_is_enabled(self):
        class Preview:
            target_names = ["extension"]

            def predict(self, *_, sampled_at=None):
                return TonguePrediction(np.asarray([0.7]), 0, 1, True, 1,
                                        native_status="source-unknown")

        broadcaster = mock.Mock(enabled=False)
        with mock.patch("tongue_model_preview.print") as status_log:
            worker = TongueInferenceWorker(Preview(), broadcaster, render_preview=False)
            try:
                for frame in range(1, 5):
                    broadcaster.enabled = frame > 1
                    worker.submit(np.zeros((1, 1)), None, [])
                    deadline = time.monotonic() + 1
                    while time.monotonic() < deadline:
                        prediction, _ = worker.latest()
                        if prediction is not None and prediction.completed_frames == frame:
                            break
                        time.sleep(0.001)
                    else:
                        self.fail("Inference did not finish")
                    if frame == 1:
                        status_log.assert_not_called()
                messages = [str(call.args[0]) for call in status_log.call_args_list]
                self.assertEqual(sum("TONGUE_NATIVE_SOURCE_UNKNOWN" in value for value in messages), 1)
                self.assertTrue(any("native TongueOut reference" in value and "selected face tracking source" in value for value in messages))
            finally:
                worker.close()

    def test_preview_throttling_keeps_every_completed_prediction(self):
        class Preview:
            target_names = ["extension"]

            def __init__(self):
                self.render_count = 0

            def predict(self, *_, sampled_at=None):
                return TonguePrediction(np.asarray([0.7]), 0, 1, True, 1)

            def render(self, *_args, **_kwargs):
                self.render_count += 1
                return np.zeros((1, 1))

        preview = Preview()
        broadcaster = mock.Mock(enabled=True)
        clock = [10.0]
        with mock.patch("tongue_model_preview.time.perf_counter", side_effect=lambda: clock[0]):
            worker = TongueInferenceWorker(preview, broadcaster)
            try:
                for frame in range(72):
                    clock[0] = 10.0 + frame / 72
                    worker.submit(np.zeros((1, 1)), None, [])
                    deadline = time.monotonic() + 1
                    while time.monotonic() < deadline:
                        prediction, image = worker.latest()
                        if prediction is not None and prediction.completed_frames == frame + 1:
                            break
                        time.sleep(0.001)
                    else:
                        self.fail("Inference did not finish the current frame")
                self.assertEqual(broadcaster.send_prediction.call_count, 72)
                self.assertLessEqual(preview.render_count, 12)
                self.assertGreater(preview.render_count, 1)
                self.assertIsNotNone(image)
            finally:
                worker.close()

    def test_preview_expiry_replaces_pose_once_and_fresh_results_resume(self):
        preview = mock.Mock(target_names=["extension"])
        broadcaster = mock.Mock(enabled=False)
        image = np.full((760, 1100, 3), 127, np.uint8)
        prediction = TonguePrediction(np.asarray([0.7]), 0, 1, True, 1,
                                      pipeline_ms=50, sampled_at=10.0)
        with mock.patch("tongue_model_preview.threading.Thread.start"):
            worker = TongueInferenceWorker(preview, broadcaster)
        worker._latest = (prediction, image)
        worker._completed_at = 10.05
        try:
            with mock.patch("tongue_model_preview.time.perf_counter", return_value=10.2):
                fresh, shown = worker.latest()
            self.assertIs(shown, image)
            self.assertTrue(fresh.visible)
            with (mock.patch("tongue_model_preview.time.perf_counter", return_value=10.301),
                  mock.patch("tongue_model_preview.cv2.putText", wraps=cv2.putText) as put_text):
                stale, cleared = worker.latest()
                _, repeated = worker.latest()
            self.assertIsNot(cleared, image)
            self.assertIs(cleared, repeated)
            self.assertTrue(any("TRACKING STALE" in call.args[1] for call in put_text.call_args_list))
            self.assertEqual(put_text.call_count, 3)
            self.assertFalse(np.any(cleared[205:]))  # Old pose bars are absent.
            self.assertTrue(stale.visible)  # Presentation must not alter inference.
            np.testing.assert_array_equal(stale.values, prediction.values)
            worker._latest = (replace(prediction, sampled_at=10.4), image)
            worker._completed_at = 10.45
            with mock.patch("tongue_model_preview.time.perf_counter", return_value=10.5):
                _, recovered = worker.latest()
            self.assertIs(recovered, image)
            preview.render.assert_not_called()
            broadcaster.send_prediction.assert_not_called()
        finally:
            worker.close()

    def test_preview_expiry_checks_source_and_pipeline_without_headless_rendering(self):
        for render_preview in (False, True):
            for pipeline_ms, sampled_at in ((301, None), (1, 9.0)):
                with self.subTest(render_preview=render_preview, pipeline_ms=pipeline_ms):
                    preview = mock.Mock(target_names=["extension"])
                    with mock.patch("tongue_model_preview.threading.Thread.start"):
                        worker = TongueInferenceWorker(preview, mock.Mock(enabled=True), render_preview=render_preview)
                    worker._completed_at = 10.0
                    worker._latest = (TonguePrediction(np.asarray([0.7]), 0, 1, True, 1,
                                                      pipeline_ms=pipeline_ms, sampled_at=sampled_at),
                                      np.ones((760, 1100, 3), np.uint8) if render_preview else None)
                    try:
                        with (mock.patch("tongue_model_preview.time.perf_counter", return_value=10.0),
                              mock.patch("tongue_model_preview.cv2.putText", wraps=cv2.putText) as put_text):
                            _, image = worker.latest()
                        self.assertEqual(image is not None, render_preview)
                        self.assertEqual(put_text.call_count, 3 if render_preview else 0)
                        preview.render.assert_not_called()
                    finally:
                        worker.close()


if __name__ == "__main__":
    unittest.main()
