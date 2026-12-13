import json
import struct
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import cv2
import numpy as np

import tongue_still_capture as capture
from capture_format import CaptureWriter, TRANSPORT_HEADER, inspect_capture
from tongue_still_capture import (
    CAMERA_X, CAMERA_Y, CALIBRATION_HEIGHT, CALIBRATION_WIDTH,
    TONGUE_ARC_PROMPTS,
    TONGUE_CORRECTION_PROMPTS,
    TONGUE_REFINEMENT_PROMPTS,
    TONGUE_STILL_PROMPTS,
    TongueStillCaptureSession,
    pose_example_key,
)


class TongueStillCaptureTests(unittest.TestCase):
    def test_every_pose_instruction_fits_above_the_previews(self):
        for prompts in (TONGUE_STILL_PROMPTS, TONGUE_REFINEMENT_PROMPTS,
                        TONGUE_CORRECTION_PROMPTS, TONGUE_ARC_PROMPTS):
            for card in prompts:
                with self.subTest(card=card.name):
                    lines = capture._instruction_lines(card.instruction, 1060, 0.75)
                    self.assertEqual(" ".join(lines), card.instruction)
                    self.assertLessEqual(len(lines), 2)
                    for line in lines:
                        self.assertLessEqual(capture._text_width(line, 0.75), 1224)

    def test_live_frames_reuse_the_card_and_recover_after_a_blocked_capture(self):
        with tempfile.TemporaryDirectory() as directory:
            session = TongueStillCaptureSession(Path(directory) / "session.json")
            strip = np.zeros((400, 800), np.uint8)
            with mock.patch.object(session, "_render_card", wraps=session._render_card) as paint:
                waiting = session.render(np.empty((0, 0), np.uint8), False)
                session.message = "Waiting for native face tracking from your streaming app."
                blocked = session.render(strip, False)
                ready = session.render(strip, True)
                changed = session.render(255 - strip, True)
                self.assertEqual(paint.call_count, 3)
                self.assertFalse(np.array_equal(waiting[576:698], blocked[576:698]))
                self.assertFalse(np.array_equal(blocked[576:698], ready[576:698]))
                self.assertTrue(np.array_equal(ready[576:], changed[576:]))
                self.assertFalse(np.array_equal(ready[CAMERA_Y], changed[CAMERA_Y]))
                session.message = ""
                np.testing.assert_array_equal(ready, session.render(strip, True))

    def test_skipping_a_required_focused_pose_warns_without_blocking_navigation(self):
        with tempfile.TemporaryDirectory() as directory:
            session = TongueStillCaptureSession(Path(directory) / "session.json",
                                                prompts=TONGUE_ARC_PROMPTS,
                                                session_type="tongue-stereo-arc-v3")
            required = [session._required_for_training(card) for card in session.prompts]
            self.assertEqual(required, [False] * 10 + [True] * 12)
            session.samples.append({"promptIndex": 0, "excluded": False})
            session.current_index = len(session.prompts) - 1
            strip = np.zeros((400, 800), np.uint8)
            with mock.patch.object(capture, "_text", wraps=capture._text) as draw:
                session.render(strip, True)
                self.assertEqual(session.handle_key("k"), "completed")
                session.render(strip, True)
                labels = [call.args[1] for call in draw.call_args_list]
                self.assertIn("Required for training", labels)
                self.assertTrue(any("required poses are incomplete" in label for label in labels))
            self.assertEqual(json.loads(session.path.read_text())["missingRequiredPoses"], 12)

    def test_keys_queued_after_completion_cannot_change_the_final_recording(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            session = TongueStillCaptureSession(root / "session.json", prompts=TONGUE_REFINEMENT_PROMPTS[:2])
            self.assertEqual(session.handle_key("k"), "skipped")
            payload = bytes(1200 * 400)
            header = TRANSPORT_HEADER.pack(
                b"QPLIVE3\0", 3, TRANSPORT_HEADER.size, 1, 2,
                1200, 400, 1200, 1, len(payload), 0x1C, 0,
            )
            writer = CaptureWriter(root / "test.qpcap")
            try:
                for index in range(session.current.minimum_captures):
                    self.assertEqual(session.handle_key(" "), "started")
                    self.assertTrue(session.consume_frame(writer, header, payload, index, index))
                self.assertEqual(session.handle_key("\r"), "completed")
                saved = session.path.read_bytes()
                for key in ("X", " ", "B", "\x08", "K", "\r"):
                    self.assertIsNone(session.handle_key(key))
                self.assertEqual(session.current_index, 1)
                self.assertFalse(session.pending_capture)
                self.assertEqual(len(session.active_samples()), writer.frame_count)
                self.assertEqual(saved, session.path.read_bytes())
                self.assertEqual(json.loads(saved)["missingRequiredPoses"], 0)
            finally:
                writer.close(completed=session.completed)

    def test_revisited_skip_clears_only_on_successful_advance_and_missing_counts_exclude_undo(self):
        with tempfile.TemporaryDirectory() as directory:
            session = TongueStillCaptureSession(Path(directory) / "session.json",
                                                prompts=TONGUE_ARC_PROMPTS[-2:],
                                                session_type="tongue-stereo-arc-v3")
            self.assertEqual(session.handle_key("k"), "skipped")
            self.assertEqual(session.handle_key("b"), "back")
            self.assertEqual(session.handle_key("\r"), "not_ready")
            self.assertEqual(session.skipped_prompts, {0})
            for pose in range(2):
                for _ in range(session.current.minimum_captures):
                    writer = mock.Mock(frame_count=len(session.samples))
                    self.assertEqual(session.handle_key(" "), "started")
                    self.assertTrue(session.consume_frame(writer, b"", b"", 0, 0))
                if pose == 0:
                    self.assertEqual(session.handle_key("\r"), "advanced")
                    self.assertEqual(json.loads(session.path.read_text())["skippedPrompts"], [])
            self.assertEqual(session.handle_key("x"), "back")
            self.assertEqual(json.loads(session.path.read_text())["missingRequiredPoses"], 0)
            self.assertEqual(session.handle_key("k"), "completed")
            session.finish(True)
            journal = json.loads(session.path.read_text())
            self.assertEqual(journal["skippedPrompts"], [1])
            self.assertEqual(journal["missingRequiredPoses"], 1)

    def test_guidance_follows_minimum_recommendation_pending_and_finish(self):
        with tempfile.TemporaryDirectory() as directory:
            session = TongueStillCaptureSession(Path(directory) / "session.json",
                                                prompts=TONGUE_REFINEMENT_PROMPTS[:2])
            writer = mock.Mock(frame_count=0)
            strip = np.zeros((400, 800), np.uint8)
            self.assertEqual(session.handle_key(" "), "started")
            self.assertEqual(session.handle_key(" "), "not_ready")
            self.assertEqual(session._guidance(0, True, True, False)[0], "Hold still")
            self.assertTrue(session.consume_frame(writer, b"", b"", 0, 0))
            self.assertEqual(session.handle_key("\r"), "not_ready")
            self.assertIn("3 more", session._guidance(1, True, True, False)[1])
            for index in range(1, 6):
                writer.frame_count = index
                self.assertEqual(session.handle_key(" "), "started")
                self.assertTrue(session.consume_frame(writer, b"", b"", index, index))
                if index == 3:
                    self.assertIn("Minimum reached", session._guidance(4, True, True, False)[0])
            self.assertIn("Enter", session._guidance(6, True, True, False)[0])
            self.assertIn("steady", session._guidance(6, True, True, True)[1])
            self.assertEqual(session.handle_key("\r"), "advanced")
            self.assertEqual(session.handle_key("b"), "back")
            self.assertEqual(len(session.active_samples()), 6)
            self.assertEqual(session.handle_key("x"), "back")
            self.assertEqual(session.handle_key("\r"), "advanced")
            self.assertEqual(session.handle_key("k"), "completed")
            with mock.patch.object(capture, "_text", wraps=capture._text) as draw:
                summary = session.render(strip, True)
                labels = [" ".join(call.args[1].split()) for call in draw.call_args_list]
                self.assertIn("Stereo pairs kept 5", labels)
                self.assertIn("Poses recorded 1 of 2", labels)
                self.assertNotIn("Save still", labels)
                np.testing.assert_array_equal(summary, session.render(255 - strip, True))

    def test_each_builtin_card_loads_its_bundled_pose_example(self):
        with tempfile.TemporaryDirectory() as directory:
            for prompts in (TONGUE_STILL_PROMPTS, TONGUE_REFINEMENT_PROMPTS,
                            TONGUE_CORRECTION_PROMPTS, TONGUE_ARC_PROMPTS):
                session = TongueStillCaptureSession(Path(directory) / "session.json", prompts=prompts)
                for number, card in enumerate(prompts):
                    with self.subTest(card=card.name):
                        session.current_index = number
                        self.assertIsNotNone(session._pose_example())

    def test_pose_example_and_camera_panels_render_independently(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "example.png"
            example_color = (29, 72, 197)
            example = np.full((420, 640, 3), example_color, dtype=np.uint8)
            path.write_bytes(cv2.imencode(".png", example)[1].tobytes())
            card = TONGUE_REFINEMENT_PROMPTS[0]
            (root / "index.json").write_text(json.dumps({
                "schemaVersion": 1, "poses": {pose_example_key(card): path.name},
            }), encoding="utf-8")
            session = TongueStillCaptureSession(root / "session.json", prompts=[card], example_directory=root)
            strip = np.concatenate((np.full((400, 400), 41, np.uint8),
                                    np.full((400, 400), 120, np.uint8)), axis=1)
            with mock.patch.object(cv2, "imdecode", wraps=cv2.imdecode) as decode:
                image = session.render(strip, True)
                changed = session.render(255 - strip, False)
                decode.assert_called_once()
            self.assertEqual(image.shape, (CALIBRATION_HEIGHT, CALIBRATION_WIDTH, 3))
            self.assertEqual(tuple(image[330, 950]), example_color)
            self.assertEqual(tuple(changed[330, 950]), example_color)
            self.assertEqual(tuple(image[CAMERA_Y + 10, CAMERA_X[0] + 10]), (41,) * 3)
            self.assertEqual(tuple(image[CAMERA_Y + 10, CAMERA_X[1] + 10]), (120,) * 3)
            self.assertEqual(tuple(changed[CAMERA_Y + 10, CAMERA_X[0] + 10]), (214,) * 3)

    def test_missing_or_unsafe_pose_example_keeps_capture_available(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            card = TONGUE_REFINEMENT_PROMPTS[0]
            index = root / "index.json"
            for value in (None, "{", json.dumps({"poses": {pose_example_key(card): "../example.png"}})):
                with self.subTest(index=value):
                    if value is not None:
                        index.write_text(value, encoding="utf-8")
                    session = TongueStillCaptureSession(root / "session.json", prompts=[card], example_directory=root)
                    with mock.patch.object(cv2, "imdecode") as decode:
                        image = session.render(np.empty((0, 0), np.uint8), False)
                        decode.assert_not_called()
                    self.assertEqual(image.shape, (CALIBRATION_HEIGHT, CALIBRATION_WIDTH, 3))
                    self.assertEqual(session.handle_key(" "), "started")

    def test_stale_illustration_does_not_show_the_wrong_pose_or_block_capture(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            card = TONGUE_REFINEMENT_PROMPTS[0]
            index = {"poses": {pose_example_key(card): "pose.jpg"}, "imageSha256": {"pose.jpg": "0" * 64}}
            (root / "index.json").write_text(json.dumps(index), encoding="utf-8")
            (root / "pose.jpg").write_bytes(b"image from another version")
            session = TongueStillCaptureSession(root / "session.json", prompts=[card], example_directory=root)
            with mock.patch.object(cv2, "imdecode") as decode:
                self.assertIsNone(session._pose_example())
                decode.assert_not_called()
            self.assertEqual(session.handle_key(" "), "started")

    def test_resize_keeps_pose_and_camera_proportions(self):
        image = np.full((CALIBRATION_HEIGHT, CALIBRATION_WIDTH, 3), 255, dtype=np.uint8)
        for viewport, shape, padding_axis in (((1120, 520), (520, 1120), 1),
                                              ((840, 740), (740, 840), 0)):
            with self.subTest(viewport=viewport):
                resized = TongueStillCaptureSession._fit_viewport(image, viewport)
                self.assertEqual(resized.shape[:2], shape)
                rows, columns = np.where(resized[:, :, 0] == 255)
                height, width = np.ptp(rows) + 1, np.ptp(columns) + 1
                self.assertAlmostEqual(width / height, CALIBRATION_WIDTH / CALIBRATION_HEIGHT, places=2)
                self.assertLess((height, width)[padding_axis], shape[padding_axis])

    def test_space_writes_one_exact_frame_and_x_excludes_it(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            writer = CaptureWriter(root / "test.qpcap")
            session = TongueStillCaptureSession(root / "test.qpsession.json")
            payload = bytes(1200 * 400)
            header = TRANSPORT_HEADER.pack(
                b"QPLIVE3\0", 3, TRANSPORT_HEADER.size, 1, 2,
                1200, 400, 1200, 1, len(payload), 0x1C, 0,
            )
            self.assertEqual(session.handle_key(" "), "started")
            self.assertTrue(session.consume_frame(writer, header, payload, 10, 20))
            self.assertFalse(session.consume_frame(writer, header, payload, 11, 21))
            self.assertEqual(writer.frame_count, 1)
            self.assertEqual(session.handle_key("x"), "back")
            session.finish(False)
            writer.close(completed=False)
            payload_json = json.loads((root / "test.qpsession.json").read_text())
            self.assertTrue(payload_json["samples"][0]["excluded"])
            self.assertEqual(inspect_capture(root / "test.qpcap")["scanned_frames"], 1)

    def test_enter_requires_minimum_manual_repetitions(self):
        with tempfile.TemporaryDirectory() as directory:
            session = TongueStillCaptureSession(Path(directory) / "test.qpsession.json")
            self.assertEqual(session.handle_key("\r"), "not_ready")
            self.assertEqual(session.current_index, 0)

    def test_correction_session_records_distinct_type_and_exact_targets(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "correction.qpsession.json"
            session = TongueStillCaptureSession(
                path,
                prompts=TONGUE_CORRECTION_PROMPTS,
                session_type="tongue-stereo-corrections-v1",
                title="corrections",
            )
            data = json.loads(path.read_text())
            self.assertEqual(data["sessionType"], "tongue-stereo-corrections-v1")
            self.assertGreaterEqual(len(data["prompts"]), 20)
            hidden = [value for value in data["prompts"] if not value["targets"]]
            visible = [value for value in data["prompts"] if value["targets"].get("visibility")]
            self.assertGreaterEqual(len(hidden), 10)
            self.assertGreaterEqual(len(visible), 10)
            self.assertTrue(any("shirt" in value["name"].lower() for value in hidden))
            # Every direction correction is a fixed numeric target, never an
            # unlabeled sweep whose frames would carry ambiguous intensities.
            for value in visible:
                for target in value["targets"].values():
                    self.assertIsInstance(target, (int, float))

    def test_refinement_set_is_compact_and_covers_visible_directions(self):
        names = [value.name.lower() for value in TONGUE_REFINEMENT_PROMPTS]
        self.assertTrue(any("straight tongue" in name for name in names))
        self.assertFalse(any("shirt" in name for name in names))
        self.assertFalse(any("jaw wide" in name for name in names))
        self.assertTrue(all(value.recommended_captures <= 6 for value in TONGUE_REFINEMENT_PROMPTS))
        self.assertTrue(any("smile and teeth" in name for name in names))
        self.assertTrue(any("tongue tip with smile" in name for name in names))
        directions = {
            (float(value.targets.get("horizontal", 0.0)), float(value.targets.get("vertical", 0.0)))
            for value in TONGUE_REFINEMENT_PROMPTS if value.targets.get("visibility")
        }
        for coordinate in ((-0.85, 0), (0.85, 0), (0, 0.85), (0, -0.85),
                           (-0.75, 0.75), (0.75, 0.75), (-0.75, -0.75), (0.75, -0.75)):
            self.assertIn(coordinate, directions)

    def test_full_set_omits_shapes_the_lower_cameras_cannot_supervise(self):
        names = " ".join(value.name.lower() for value in TONGUE_STILL_PROMPTS)
        for unsupported in ("inside left cheek", "inside right cheek", "roll", "squish", "flat / thin", "twist"):
            self.assertNotIn(unsupported, names)

    def test_arc_set_covers_extreme_and_mid_diagonal_targets(self):
        coordinates = {
            (float(value.targets["horizontal"]), float(value.targets["vertical"]))
            for value in TONGUE_ARC_PROMPTS
            if "horizontal" in value.targets and "vertical" in value.targets
        }
        expected = {
            (horizontal, vertical)
            for horizontal in (-1.0, -0.5, 0.0, 0.5, 1.0)
            for vertical in (-1.0, 1.0)
        }
        expected.update({
            (horizontal, vertical)
            for horizontal in (-0.5, 0.5)
            for vertical in (-0.5, 0.5)
        })
        self.assertEqual(coordinates, expected)
        self.assertTrue(all(value.recommended_captures == 6 for value in TONGUE_ARC_PROMPTS))

    def test_arc_facial_hair_cards_pair_hidden_and_visible_contexts(self):
        hair_cards = [
            card for card in TONGUE_ARC_PROMPTS if card.context.startswith("facial hair / ")
        ]
        self.assertEqual(len(hair_cards), 8)
        contexts = {card.context for card in hair_cards}
        self.assertEqual(contexts, {
            "facial hair / neutral", "facial hair / smile",
            "facial hair / open jaw", "facial hair / fit variation",
        })
        for context in contexts:
            pair = [card for card in hair_cards if card.context == context]
            self.assertEqual(len(pair), 2)
            self.assertEqual(
                sorted(card.targets.get("visibility", 0.0) for card in pair),
                [0.0, 1.0],
            )
            visible = next(card for card in pair if card.targets.get("visibility"))
            self.assertGreater(visible.targets["extension"], 0)
            self.assertNotIn("horizontal", visible.targets)
            self.assertNotIn("vertical", visible.targets)
            self.assertTrue(all(card.minimum_captures >= 4 for card in pair))
            self.assertNotIn("skip", visible.instruction.lower())
        fit_visible = next(
            card for card in hair_cards
            if card.context == "facial hair / fit variation" and card.targets.get("visibility")
        )
        self.assertIn("retake", fit_visible.instruction.lower())


if __name__ == "__main__":
    unittest.main()
