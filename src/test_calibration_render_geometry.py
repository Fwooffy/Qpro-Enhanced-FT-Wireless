"""Check the render plan and posed mesh without requiring a Blender install."""

import importlib.util
import json
from pathlib import Path
import unittest

import numpy as np


ROOT = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("pose_generator", ROOT / "tools/render-calibration-poses.py")
generator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(generator)


class CalibrationRenderTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.plan = generator.make_plan(ROOT)

    def test_shipped_cards_match_the_prompt_catalogues(self):
        directory = ROOT / "calibration-poses"
        index = json.loads((directory / "index.json").read_text(encoding="utf-8"))
        for name in ("generatorVersion", "catalogs", "poses", "poseMetadata", "imageSize"):
            with self.subTest(name=name):
                self.assertEqual(index[name], self.plan["index"][name])
        self.assertEqual(set(index["imageSha256"]), set(index["poses"].values()))
        self.assertEqual(set(index["poses"].values()), {p.name for p in directory.glob("*.jpg")})

    def test_visible_tongues_have_closed_surfaces_without_folded_bends(self):
        for job in self.plan["jobs"]:
            pose = job["shape"]
            if not pose["visible"]:
                continue
            with self.subTest(pose=pose):
                vertices, faces = generator.tongue_surface(0, np.zeros(3), .009, pose)
                self.assertTrue(np.isfinite(vertices).all())
                a, b, c = vertices[faces].transpose(1, 0, 2)
                self.assertTrue((np.linalg.norm(np.cross(b - a, c - a), axis=1) > 1e-12).all())
                # Every edge must occur in both directions, including at the tip.
                edges = faces * len(vertices) + np.roll(faces, -1, axis=1)
                reverse = np.roll(faces, -1, axis=1) * len(vertices) + faces
                self.assertTrue(np.array_equal(np.sort(edges.ravel()), np.sort(reverse.ravel())))
                # The inside of a bend must move forward with its centre, too.
                rings = vertices[:-2].reshape(-1, generator.RING_SIZE, 3)
                steps = np.diff(rings, axis=0)
                progress = np.einsum("ijk,ik->ij", steps, steps.mean(axis=1))
                self.assertGreater(progress.min(), 0)

    def test_raised_diagonals_lift_from_the_center_then_turn_outward(self):
        tips = []
        for strength in (.5, .75, 1.):
            shape = dict(extension=.75, horizontal=-strength, vertical=strength, curl=0., purse=1.)
            vertices, _ = generator.tongue_surface(0, np.zeros(3), .009, shape)
            tip = vertices[-2]
            centers = vertices[:-2].reshape(-1, generator.RING_SIZE, 3).mean(axis=1)
            opening = np.argmin(np.abs(centers[:, 1]))
            base = centers[opening]
            self.assertLess(abs(base[0]), .0015)
            # In the front view, lift the tongue before sweeping to the side.
            middle = centers[(opening + len(centers)) // 2]
            self.assertGreater(middle[2] - base[2], abs(middle[0] - base[0]))
            self.assertGreater(abs(tip[0] - middle[0]), tip[2] - middle[2])
            tips.append([-tip[0], tip[2]])

        # A single capped angle used to collapse the quick and full poses.
        self.assertTrue((np.diff(tips, axis=0) > .002).all())
        self.assertTrue((np.array(tips[-1]) > .020).all())

    def test_greater_extension_moves_the_tip_further_out_and_sides_mirror(self):
        def tongue(**values):
            pose = dict(extension=.75, horizontal=0., vertical=0., curl=0., purse=1.)
            pose.update(values)
            return generator.tongue_surface(0, np.zeros(3), .009, pose)[0]

        depths = [-tongue(extension=value)[-2, 1] for value in (.05, .25, .5, .75, 1.)]
        self.assertTrue(np.all(np.diff(depths) > 0))
        for height in (-1., 0., 1.):
            left = tongue(horizontal=-1., vertical=height)[-2]
            right = tongue(horizontal=1., vertical=height)[-2]
            self.assertLess(left[0], 0)
            np.testing.assert_allclose(left * [-1., 1., 1.], right, atol=1e-10)
        self.assertGreater(tongue(curl=1)[-2, 2], 0)
        self.assertLess(tongue(curl=-1)[-2, 2], 0)


if __name__ == "__main__":
    unittest.main()
