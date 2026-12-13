import unittest
from unittest import mock

import cv2
import numpy as np
import torch

from tongue_image_processing import preprocess_stereo_images
from tongue_model_preview import LiveTongueModelPreview
from tongue_calibration import TONGUE_TARGET_NAMES
from lower_face_training import tongue_parent
from train_tongue_model import FrozenTongueCheekModel


class _RecordingModel(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.inputs = []

    def forward(self, inputs):
        self.inputs.append(inputs)
        return torch.tensor([[0.9, 0.4, 0.2]], device=inputs.device)


class TongueModelPreviewInputTests(unittest.TestCase):
    def setUp(self):
        # Distinct low-contrast panels catch a swapped view or processing the
        # 800-pixel strip before each branch's resize.
        rows, columns = np.indices((400, 400))
        left = (70 + (rows // 7 + columns // 11) % 35).astype(np.uint8)
        right = (120 + (rows // 13 + columns // 5) % 20).astype(np.uint8)
        self.strip = np.concatenate((left, right), axis=1)

    def checkpoint(self, size=64, mode=None):
        result = {
            "targetNames": ["visibility", "extension", "horizontal"],
            "imageSize": size,
            "modelState": {},
        }
        if mode is not None:
            result["inputPreprocessing"] = mode
        return result

    def load_preview(self, gate, direction=None, *, cpu_thread_limit=None):
        checkpoints = [gate] if direction is None else [gate, direction]
        models = [_RecordingModel() for _ in checkpoints]
        with (
            mock.patch("tongue_model_preview.torch.load", side_effect=checkpoints),
            mock.patch("tongue_model_preview.create_model", side_effect=models),
            mock.patch("tongue_model_preview.validated_torch_device_name", return_value="cpu"),
        ):
            preview = LiveTongueModelPreview(
                "gate.pt", device_name="cpu",
                direction_checkpoint_path="direction.pt" if direction is not None else None,
                cpu_thread_limit=cpu_thread_limit,
            )
        return preview, models

    def test_cpu_thread_budget_respects_explicit_and_smaller_pools(self):
        for limit, current, environment, expected in (
            (None, 16, {}, None), (4, 16, {}, 4), (2, 16, {}, 2),
            (4, 2, {}, None), (2, 8, {"OMP_NUM_THREADS": "8"}, None),
            (2, 6, {"MKL_NUM_THREADS": "6"}, None),
        ):
            with (self.subTest(limit=limit, current=current, environment=environment),
                  mock.patch.dict("os.environ", {"MKL_NUM_THREADS": "", "OMP_NUM_THREADS": "", **environment}),
                  mock.patch.object(torch, "get_num_threads", return_value=current),
                  mock.patch.object(torch, "set_num_threads") as configure):
                self.load_preview(self.checkpoint(), cpu_thread_limit=limit)
                self.assertEqual(configure.call_args_list, [] if expected is None else [mock.call(expected)])

    def test_gpu_selection_does_not_touch_the_cpu_thread_pool(self):
        with (mock.patch("tongue_model_preview.validated_torch_device_name", return_value="cuda:0"),
              mock.patch("tongue_model_preview.torch.load", return_value=self.checkpoint()),
              mock.patch("tongue_model_preview.create_model", return_value=_RecordingModel()),
              mock.patch("tongue_model_preview._prepare_inference_model"),
              mock.patch.object(torch, "get_num_threads") as read_threads,
              mock.patch.object(torch, "set_num_threads") as set_threads):
            preview = LiveTongueModelPreview("gate.pt", cpu_thread_limit=2, skip_retracted_direction=True)
            self.assertFalse(preview._skip_retracted_direction)
            read_threads.assert_not_called()
            set_threads.assert_not_called()

    def expected_inputs(self, size, mode):
        resized = np.stack([
            cv2.resize(
                self.strip[:, view * 400:(view + 1) * 400], (size, size),
                interpolation=cv2.INTER_AREA,
            )
            for view in range(2)
        ])
        processed = preprocess_stereo_images(resized, mode)
        return processed.astype(np.float32)[None] / 255.0

    def test_auto_preview_uses_cpu_for_incompatible_nvidia_wheel(self):
        model = _RecordingModel()
        with (
            mock.patch("tongue_model_preview.torch.load", return_value=self.checkpoint()),
            mock.patch("tongue_model_preview.create_model", return_value=model),
            mock.patch.object(torch.version, "cuda", "12.8"),
            mock.patch.object(torch.cuda, "is_available", return_value=True),
            mock.patch.object(torch.cuda, "get_device_capability", return_value=(6, 1)),
            mock.patch.object(torch.cuda, "get_arch_list", return_value=["sm_75", "compute_90"]),
            mock.patch.object(torch.cuda, "get_device_name", return_value="NVIDIA GeForce GTX 1080"),
            mock.patch("qpro_gpu._NVIDIA_COMPATIBILITY_WARNINGS", set()),
            mock.patch("sys.stderr"),
        ):
            preview = LiveTongueModelPreview("gate.pt")
            self.assertEqual(preview.device.type, "cpu")
            preview.predict(self.strip, None, [])
        self.assertEqual(model.inputs[0].device.type, "cpu")

    def test_legacy_checkpoint_matches_original_raw_pipeline_exactly(self):
        preview, models = self.load_preview(self.checkpoint())
        preview.predict(self.strip, None, [])
        original = np.empty((1, 2, 64, 64), dtype=np.float32)
        for view in range(2):
            original[0, view] = cv2.resize(
                self.strip[:, view * 400:(view + 1) * 400], (64, 64),
                interpolation=cv2.INTER_AREA,
            ).astype(np.float32) / 255.0
        self.assertEqual(preview.input_preprocessing, "raw-v1")
        np.testing.assert_array_equal(models[0].inputs[0].numpy(), original)

    def test_input_allocation_changes_preserve_strided_camera_pixels(self):
        preview, _models = self.load_preview(self.checkpoint())
        rng = np.random.default_rng(977)
        full_strip = rng.integers(0, 256, (400, 2000), dtype=np.uint8)
        strip = full_strip[:, 800:1600]
        original = full_strip.copy()
        for size in (32, 64, 128, 160, 192, 224):
            for mode in ("raw-v1", "clahe-v1"):
                with self.subTest(size=size, mode=mode):
                    resized = np.stack([cv2.resize(strip[:, view * 400:(view + 1) * 400],
                                                   (size, size), interpolation=cv2.INTER_AREA)
                                        for view in range(2)])
                    expected = preprocess_stereo_images(resized, mode).astype(np.float32)[None] / 255.0
                    actual = preview._inputs(strip, size, mode).numpy()
                    np.testing.assert_array_equal(actual, expected)
        np.testing.assert_array_equal(full_strip, original)

    def test_resizing_non_byte_strips_preserves_conversion_to_byte(self):
        preview, _models = self.load_preview(self.checkpoint())
        strip = self.strip.astype(np.float32) + 0.25
        expected = np.stack([
            cv2.resize(strip[:, view * 400:(view + 1) * 400], (64, 64),
                       interpolation=cv2.INTER_AREA).astype(np.uint8)
            for view in range(2)
        ]).astype(np.float32)[None] / 255.0
        np.testing.assert_array_equal(preview._inputs(strip, 64).numpy(), expected)

    def test_gpu_inputs_enqueue_upload_without_waiting(self):
        preview, _models = self.load_preview(self.checkpoint())
        for device in ("cpu", "cuda:1"):
            with self.subTest(device=device), mock.patch.object(torch.Tensor, "to") as transfer:
                preview.device = torch.device(device)
                preview._inputs(self.strip, 64)
            transfer.assert_called_once_with(preview.device, non_blocking=device.startswith("cuda"))

    def test_each_branch_uses_its_own_preprocessing_contract(self):
        for gate_mode, direction_mode in (("raw-v1", "clahe-v1"), ("clahe-v1", "raw-v1")):
            with self.subTest(gate=gate_mode, direction=direction_mode):
                preview, models = self.load_preview(
                    self.checkpoint(mode=gate_mode), self.checkpoint(mode=direction_mode)
                )
                preview.predict(self.strip, None, [])
                np.testing.assert_array_equal(
                    models[0].inputs[0].numpy(), self.expected_inputs(64, gate_mode)
                )
                np.testing.assert_array_equal(
                    models[1].inputs[0].numpy(), self.expected_inputs(64, direction_mode)
                )
                self.assertIsNot(models[0].inputs[0], models[1].inputs[0])

    def test_matching_branch_contract_reuses_inputs(self):
        preview, models = self.load_preview(
            self.checkpoint(mode="clahe-v1"), self.checkpoint(mode="clahe-v1")
        )
        preview.predict(self.strip, None, [])
        self.assertIs(models[0].inputs[0], models[1].inputs[0])

    def test_mixed_precision_direction_head_cannot_truncate_gate_visibility(self):
        preview, _models = self.load_preview(self.checkpoint(), self.checkpoint())
        gate = torch.tensor([[0.9123456, 0.1, 0.2]], dtype=torch.float32)
        direction = torch.tensor([[0.1, 0.41, -0.22]], dtype=torch.float16)
        preview.model.forward = mock.Mock(return_value=gate)
        preview.direction_model.forward = mock.Mock(return_value=direction)
        result = preview.predict(self.strip, None, [])
        expected = direction[0].float().numpy().copy()
        expected[0] = gate[0, 0].item()
        np.testing.assert_array_equal(result.values, expected)
        self.assertEqual(result.values[0], gate[0, 0].item())
        self.assertNotEqual(result.values[0], gate[0, 0].half().item())
        self.assertEqual(direction[0, 0].item(), torch.tensor(0.1, dtype=torch.float16).item())

    def test_different_branch_sizes_resize_before_processing(self):
        preview, models = self.load_preview(
            self.checkpoint(size=64, mode="clahe-v1"),
            self.checkpoint(size=48, mode="clahe-v1"),
        )
        preview.predict(self.strip, None, [])
        self.assertIsNot(models[0].inputs[0], models[1].inputs[0])
        for model, size in zip(models, (64, 48)):
            np.testing.assert_array_equal(
                model.inputs[0].numpy(), self.expected_inputs(size, "clahe-v1")
            )

    def test_legacy_direction_does_not_inherit_contrast_gate_tag(self):
        preview, models = self.load_preview(
            self.checkpoint(mode="clahe-v1"), self.checkpoint()
        )
        self.assertEqual(preview.direction_input_preprocessing, "raw-v1")
        preview.predict(self.strip, None, [])
        np.testing.assert_array_equal(
            models[1].inputs[0].numpy(), self.expected_inputs(64, "raw-v1")
        )

    def test_unknown_tag_fails_for_either_branch(self):
        for gate, direction in (
            (self.checkpoint(mode="unknown-v1"), None),
            (self.checkpoint(), self.checkpoint(mode="unknown-v1")),
        ):
            with self.subTest(direction=direction is not None):
                with self.assertRaises(ValueError):
                    self.load_preview(gate, direction)


class _SequenceModel(torch.nn.Module):
    def __init__(self, rows):
        super().__init__()
        self.rows = iter(rows)

    def forward(self, inputs):
        return torch.tensor([next(self.rows)], device=inputs.device)


class RetractedDirectionTests(unittest.TestCase):
    strip = np.zeros((400, 800), np.uint8)
    hidden = (.04, .9, -.9)

    def preview(self, gates, *, skip=True, mode="weighted", smoothing=.35):
        checkpoint = {"targetNames": ["visibility", "extension", "horizontal"],
                      "imageSize": 32, "modelState": {},
                      "visibilityGate": {"threshold": .5, "cameraWeight": .6}}
        gate = _SequenceModel(gates)
        direction = _RecordingModel()
        with (mock.patch("tongue_model_preview.load_model_checkpoint", return_value=checkpoint),
              mock.patch("tongue_model_preview.create_model", side_effect=[gate, direction])):
            result = LiveTongueModelPreview(
                "gate.pt", "cpu", "direction.pt", visibility_mode=mode,
                skip_retracted_direction=skip, smoothing=smoothing,
            )
        return result, direction

    def frame(self, preview, index, native=.03, age_ms=0):
        at = 1 + index / 24
        now_ns = round(at * 1e9)
        sample = None if native is None else {
            "arrivalMonotonicNs": now_ns - int(age_ms * 1e6),
            "values": [native], "faceFlags": 1,
        }
        with mock.patch("tongue_model_preview.time.monotonic_ns", return_value=now_ns):
            return preview.predict(self.strip, sample, ["TongueOut"], sampled_at=at)

    def test_only_direction_sleeps_and_the_first_possible_tip_runs_both(self):
        for mode in ("weighted", "agreement"):
            with self.subTest(mode=mode):
                gate = [self.hidden] * 6 + [(.14, .75, -.8), (.96, .8, -.9)]
                preview, direction = self.preview(gate, mode=mode, smoothing=1)
                for i in range(6):
                    result = self.frame(preview, i)
                    self.assertFalse(result.visible)
                self.assertEqual(len(direction.inputs), 3)
                np.testing.assert_array_equal(result.values[1:], [0, 0])
                tip = self.frame(preview, 6)
                self.assertEqual(len(direction.inputs), 4)
                self.assertAlmostEqual(tip.values[0], .14)
                out = self.frame(preview, 7, native=.9)
                self.assertTrue(out.visible)
                np.testing.assert_allclose(out.values, [.96, .4, .2])

    def test_retraction_does_not_change_gate_history_or_blend_stale_motion_into_return(self):
        gates = [(.99, .1, -.7)] + [self.hidden] * 8 + [(.98, .4, .7)] * 5
        for smoothing in (.12, .35, 1.0):
            standard, _ = self.preview(gates, skip=False, smoothing=smoothing)
            budget, direction = self.preview(gates, smoothing=smoothing)
            for i, (native, *_) in enumerate(gates):
                expected = self.frame(standard, i, native)
                actual = self.frame(budget, i, native)
                self.assertEqual(actual.visible, expected.visible)
                self.assertEqual(actual.fused_visibility, expected.fused_visibility)
                self.assertEqual(actual.mouth_evidence, expected.mouth_evidence)
                self.assertEqual(actual.values[0], expected.values[0])
                if i == 9:
                    np.testing.assert_allclose(actual.values[1:], [.4, .2])
            self.assertLess(len(direction.inputs), len(gates))

    def test_no_saving_work_for_ambiguous_or_missing_evidence(self):
        for case in ("unavailable", "stale", "weak native tip", "gap", "reset", "mode switch",
                     "camera", "native", "default"):
            with self.subTest(case=case):
                mode = case if case in ("camera", "native") else "weighted"
                preview, direction = self.preview([self.hidden] * 4, mode=mode, skip=case != "default")
                for i in range(3):
                    self.frame(preview, i)
                if case == "mode switch":
                    preview.visibility_mode = "agreement"
                elif case == "reset":
                    preview.reset_temporal_state()
                self.frame(preview, 15 if case == "gap" else 3,
                           native={"unavailable": None, "weak native tip": .15}.get(case, .03),
                           age_ms=301 if case == "stale" else 0)
                self.assertEqual(len(direction.inputs), 4)


class LegacyCombinedTonguePreviewTests(unittest.TestCase):
    tongue_names = list(TONGUE_TARGET_NAMES)
    combined_names = tongue_names + ["cheekPuffLeft", "cheekPuffRight"]

    def load_preview(self, gate_rows, direction_rows, direction_names=None):
        names = self.combined_names if direction_names is None else direction_names
        checkpoints = [
            {"targetNames": self.tongue_names, "imageSize": 32, "modelState": {}},
            {"targetNames": names, "imageSize": 32,
             "architecture": "cheek-augmented-spatial-stereo-resnet-v2",
             "baseArchitecture": "spatial-stereo-resnet-v2",
             "modelState": {"parent.fixture": torch.zeros(1)}},
        ]
        models = [_SequenceModel(gate_rows), _SequenceModel([row[:len(self.tongue_names)] for row in direction_rows])]
        models[1].register_buffer("fixture", torch.zeros(1))
        with (
            mock.patch("tongue_model_preview.torch.load", side_effect=checkpoints),
            mock.patch("tongue_model_preview.create_model", side_effect=models),
            mock.patch("tongue_model_preview.validated_torch_device_name", return_value="cpu"),
        ):
            return LiveTongueModelPreview(
                "gate.pt", device_name="cpu", direction_checkpoint_path="direction.pt",
                smoothing=1.0, visibility_mode="camera",
            )

    def row(self, visibility=0.9, extension=0.7, horizontal=0.6, cheeks=None):
        row = np.zeros(len(self.tongue_names), dtype=np.float32)
        for name, value in (("visibility", visibility), ("extension", extension),
                            ("horizontal", horizontal)):
            row[self.tongue_names.index(name)] = value
        return row.tolist() + ([] if cheeks is None else list(cheeks))

    def test_real_legacy_checkpoint_uses_exact_parent_without_running_cheek_head(self):
        legacy = FrozenTongueCheekModel("legacy-late-fusion-v1", self.combined_names)
        checkpoint = {
            "architecture": "cheek-augmented-legacy-late-fusion-v1",
            "baseArchitecture": "legacy-late-fusion-v1", "targetNames": self.combined_names,
            "imageSize": 32, "modelState": legacy.state_dict(),
        }
        parent = tongue_parent(checkpoint)
        with (
            mock.patch("tongue_model_preview.load_model_checkpoint", side_effect=[checkpoint, parent]),
            mock.patch("tongue_model_preview.validated_torch_device_name", return_value="cpu"),
            mock.patch.object(FrozenTongueCheekModel, "cheeks_from_features",
                              side_effect=AssertionError("Camera cheek head must not run")),
        ):
            old_preview = LiveTongueModelPreview("old.pt", device_name="cpu", smoothing=1, visibility_mode="camera")
            parent_preview = LiveTongueModelPreview("parent.pt", device_name="cpu", smoothing=1, visibility_mode="camera")
            strip = np.full((400, 800), 80, np.uint8)
            actual = old_preview.predict(strip, None, [])
            expected = parent_preview.predict(strip, None, [])
        np.testing.assert_array_equal(actual.values, expected.values)
        self.assertEqual(actual.visible, expected.visible)
        self.assertEqual(actual.fused_visibility, expected.fused_visibility)
        self.assertEqual(old_preview.target_names, self.tongue_names)
        self.assertFalse(any(isinstance(module, FrozenTongueCheekModel)
                             for module in old_preview.model.modules()))

    def test_old_combined_direction_uses_only_original_tongue_targets(self):
        preview = self.load_preview(
            [self.row(visibility=0.9, extension=0.1)],
            [self.row(visibility=0.0, extension=0.7, cheeks=(0.25, 0.75))],
        )
        prediction = preview.predict(np.zeros((400, 800), np.uint8), None, [])
        self.assertEqual(preview.target_names, self.tongue_names)
        self.assertEqual(prediction.values.shape, (10,))
        self.assertTrue(prediction.visible)
        self.assertAlmostEqual(prediction.values[self.tongue_names.index("visibility")], 0.9)
        self.assertAlmostEqual(prediction.values[self.tongue_names.index("extension")], 0.7)
        self.assertNotIn("cheekPuffLeft", preview.target_names)

    def test_mismatched_or_reordered_combined_schema_is_rejected(self):
        for names in (
            self.combined_names[:-1],
            self.tongue_names + ["cheekPuffRight", "cheekPuffLeft"],
            self.combined_names[1:] + self.combined_names[:1],
        ):
            with self.subTest(names=names), self.assertRaises(ValueError):
                self.load_preview([], [], names)

    def test_old_combined_cheek_values_do_not_change_tongue_visibility_hold(self):
        preview = self.load_preview(
            [self.row(visibility=0.9), self.row(visibility=0), self.row(visibility=0)],
            [self.row(cheeks=(0.25, 0.75)),
             self.row(extension=0.0, horizontal=-0.6, cheeks=(0.8, 0.1)),
             self.row(extension=0.0, horizontal=-0.6, cheeks=(0.2, 0.9))],
        )
        strip = np.zeros((400, 800), np.uint8)
        with mock.patch("tongue_model_preview.time.perf_counter", return_value=1.0):
            first = preview.predict(strip, None, [])
        with mock.patch("tongue_model_preview.time.perf_counter", return_value=1.1):
            held = preview.predict(strip, None, [])
        self.assertTrue(held.visible)
        np.testing.assert_array_equal(held.values[:10], first.values[:10])
        self.assertEqual(held.values.shape, (10,))
        with mock.patch("tongue_model_preview.time.perf_counter", return_value=1.4):
            hidden = preview.predict(strip, None, [])
        self.assertFalse(hidden.visible)
        self.assertEqual(hidden.values.shape, (10,))

    def test_legacy_combined_preview_shows_only_tongue_bars(self):
        preview = self.load_preview(
            [self.row()], [self.row(cheeks=(0.25, 0.75))],
        )
        prediction = preview.predict(np.zeros((400, 800), np.uint8), None, [])
        with mock.patch("tongue_model_preview.cv2.putText", wraps=cv2.putText) as put_text:
            image = preview.render(prediction)
        labels = {call.args[1]: call for call in put_text.call_args_list}
        self.assertNotIn("cheekPuffLeft", labels)
        self.assertNotIn("cheekPuffRight", labels)
        for name in self.tongue_names:
            call = labels[name]
            x, baseline = call.args[2]
            self.assertLess(baseline, image.shape[0])
            self.assertTrue(np.any(image[baseline - 20:baseline + 1, x:x + 200]))
        last_baseline = labels[self.tongue_names[-1]].args[2][1]
        footer = next(call for text, call in labels.items() if text.startswith("T toggles"))
        (width, text_height), descent = cv2.getTextSize(
            footer.args[1], footer.args[3], footer.args[4], footer.args[6],
        )
        footer_x, footer_baseline = footer.args[2]
        # Keep the footer clear of the last tongue expression.
        footer_top = footer_baseline - text_height
        self.assertGreater(footer_top, last_baseline + 16)
        self.assertLess(footer_baseline + descent, image.shape[0])
        self.assertTrue(np.any(image[footer_top:footer_baseline + descent,
                                     footer_x:footer_x + width]))


if __name__ == "__main__":
    unittest.main()
