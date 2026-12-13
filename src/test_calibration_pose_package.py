"""Exercise generated pose-card release inventories without building a package."""
import hashlib
import importlib.util
import json
from pathlib import Path
import unittest


path = Path(__file__).parent / "tests" / "check-release-zip.py"
spec = importlib.util.spec_from_file_location("qpro_release_pose_check", path)
checker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checker)


class CalibrationPosePackageTests(unittest.TestCase):
    prefix = "QproFaceTracking.fixture/QproRuntime/"
    key = "0123456789abcdef01234567"

    def fixture(self):
        image = b"public synthetic fixture"
        return {
            self.prefix + "calibration-poses/index.json": json.dumps({
                "schemaVersion": 1, "poses": {self.key: self.key + ".png"},
                "imageSha256": {self.key + ".png": hashlib.sha256(image).hexdigest()},
            }).encode(),
            self.prefix + "calibration-poses/" + self.key + ".png": image,
        }

    def check(self, files):
        class Archive:
            def read(self, name):
                return files[name]
        checker.validate_calibration_pose_assets(Archive(), set(files), self.prefix)

    def test_index_and_images_are_required_together(self):
        files = self.fixture()
        self.check(files)
        del files[self.prefix + "calibration-poses/" + self.key + ".png"]
        with self.assertRaises(SystemExit):
            self.check(files)
        with self.assertRaises(SystemExit):
            self.check({})

    def test_damaged_image_or_missing_checksums_fail_verification(self):
        files = self.fixture()
        files[self.prefix + "calibration-poses/" + self.key + ".png"] = b"stale image"
        with self.assertRaisesRegex(SystemExit, "checksum mismatch"):
            self.check(files)
        files = self.fixture()
        name = self.prefix + "calibration-poses/index.json"
        index = json.loads(files[name])
        del index["imageSha256"]
        files[name] = json.dumps(index).encode()
        with self.assertRaisesRegex(SystemExit, "checksums"):
            self.check(files)

    def test_no_adjacent_private_or_generator_files(self):
        for name in ("calibration-poses/private.qpcap", "calibration-poses/unlisted.png",
                     "tools/render-calibration-poses.py"):
            with self.subTest(name=name):
                files = self.fixture()
                files[self.prefix + name] = b"must not ship"
                with self.assertRaises(SystemExit):
                    self.check(files)

    def test_multiple_prompts_can_share_one_generated_image(self):
        files = self.fixture()
        index_name = self.prefix + "calibration-poses/index.json"
        index = json.loads(files[index_name])
        index["poses"]["abcdef0123456789abcdef01"] = self.key + ".png"
        files[index_name] = json.dumps(index).encode()
        self.check(files)

    def test_index_cannot_reference_a_parent_or_wrong_file_type(self):
        for value in ("../private.png", self.key + ".npy", "someone-else.png"):
            with self.subTest(value=value):
                files = self.fixture()
                files[self.prefix + "calibration-poses/index.json"] = json.dumps({
                    "schemaVersion": 1, "poses": {self.key: value},
                }).encode()
                with self.assertRaises(SystemExit):
                    self.check(files)


if __name__ == "__main__":
    unittest.main()
