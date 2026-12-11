# SPDX-License-Identifier: MPL-2.0
import hashlib
import io
import os
from pathlib import Path
import secrets
import shutil
import sys
import threading
import time
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import image_cache

IMAGE = b"synthetic pinned image " * 1000
SHA = hashlib.sha256(IMAGE).hexdigest()
URL = "https://images.example.invalid/base.img"


class Interrupted(Exception):
    pass


class ImageCacheTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        root = Path(__file__).resolve().parents[3] / ".local" / "artifacts"
        root.mkdir(parents=True, exist_ok=True)
        cls.scratch = root / ("image-cache-tests-" + secrets.token_hex(6))
        cls.scratch.mkdir(mode=0o700)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.scratch)

    def setUp(self):
        self.artifacts = self.scratch / secrets.token_hex(6)
        self.artifacts.mkdir(mode=0o700)
        self.run = self.artifacts / "run"
        self.run.mkdir(mode=0o700)
        self.fetches = 0
        self.payload = IMAGE

    def fetch(self, url):
        self.assertEqual(url, URL)
        self.fetches += 1
        return io.BytesIO(self.payload)

    def cache(self, **kwargs):
        kwargs.setdefault("fetch", self.fetch)
        return image_cache.ImageCache(self.artifacts, **kwargs)

    def leftovers(self):
        return sorted(p.name for p in self.cache().root.iterdir() if p.name.startswith(image_cache.PARTIAL_PREFIX))

    def test_miss_then_hit_verifies_each_private_copy(self):
        self.assertEqual(self.cache().materialize(URL, SHA, self.run / "one.img"), "miss")
        self.assertEqual(self.cache().materialize(URL, SHA, self.run / "two.img"), "hit")
        self.assertEqual(self.fetches, 1)
        for name in ("one.img", "two.img"):
            self.assertEqual((self.run / name).read_bytes(), IMAGE)
            self.assertEqual((self.run / name).stat().st_mode & 0o777, 0o600)
        root = self.cache().root
        self.assertEqual(root.stat().st_mode & 0o777, 0o700)
        self.assertEqual([name for name, _ in self.cache().entries()], ["sha256-" + SHA + ".img"])

    def test_download_digest_mismatch_stores_nothing(self):
        self.payload = b"tampered"
        with self.assertRaisesRegex(image_cache.ImageCacheError, "pinned SHA-256"):
            self.cache().materialize(URL, SHA, self.run / "base.img")
        self.assertEqual(self.cache().entries(), [])
        self.assertEqual(self.leftovers(), [])
        self.assertFalse(os.path.lexists(self.run / "base.img"))

    def test_corrupt_entry_is_replaced_by_a_fresh_verified_download(self):
        self.cache().materialize(URL, SHA, self.run / "one.img")
        entry = self.cache().entry_path(SHA)
        entry.write_bytes(IMAGE[:-1] + b"!")
        self.assertEqual(self.cache().materialize(URL, SHA, self.run / "two.img"), "repaired")
        self.assertEqual(self.fetches, 2)
        self.assertEqual(entry.read_bytes(), IMAGE)
        self.assertEqual((self.run / "two.img").read_bytes(), IMAGE)

    def test_interrupted_download_leaves_no_entry_and_the_next_use_recovers(self):
        class Broken(io.BytesIO):
            def read(self, size=-1):
                if self.tell() >= 10:
                    raise Interrupted()
                return super().read(5)

        with self.assertRaises(Interrupted):
            self.cache(fetch=lambda url: Broken(IMAGE)).materialize(URL, SHA, self.run / "base.img")
        self.assertEqual(self.cache().entries(), [])
        self.assertEqual(self.leftovers(), [])
        # A partial abandoned by a killed process is removed under the lock.
        (self.cache().root / (image_cache.PARTIAL_PREFIX + "stale")).write_bytes(IMAGE[:7])
        self.assertEqual(self.cache().materialize(URL, SHA, self.run / "base.img"), "miss")
        self.assertEqual(self.leftovers(), [])
        self.assertFalse(os.path.lexists(self.run / "base.img.partial"))

    def test_concurrent_runs_download_once(self):
        started = threading.Event()

        def slow(url):
            self.fetches += 1
            started.set()
            time.sleep(0.3)
            return io.BytesIO(IMAGE)

        results, errors = {}, []

        def use(name):
            try:
                results[name] = self.cache(fetch=slow).materialize(URL, SHA, self.run / name)
            except Exception as error:  # pragma: no cover - reported below
                errors.append(error)

        first = threading.Thread(target=use, args=("a.img",))
        first.start()
        started.wait(5)
        second = threading.Thread(target=use, args=("b.img",))
        second.start()
        first.join(10)
        second.join(10)
        self.assertEqual(errors, [])
        self.assertEqual(self.fetches, 1)
        self.assertEqual(sorted(results.values()), ["hit", "miss"])
        self.assertEqual((self.run / "b.img").read_bytes(), IMAGE)

    def test_unsafe_cache_state_is_refused(self):
        self.cache().materialize(URL, SHA, self.run / "one.img")
        entry = self.cache().entry_path(SHA)
        entry.unlink()
        entry.symlink_to(self.run / "one.img")
        with self.assertRaisesRegex(image_cache.ImageCacheError, "regular file"):
            self.cache().materialize(URL, SHA, self.run / "two.img")
        entry.unlink()
        self.cache().root.chmod(0o755)
        with self.assertRaisesRegex(image_cache.ImageCacheError, "private directory"):
            self.cache().materialize(URL, SHA, self.run / "two.img")
        with self.assertRaisesRegex(image_cache.ImageCacheError, "already exists"):
            self.cache().materialize(URL, SHA, self.run / "one.img")
        with self.assertRaisesRegex(image_cache.ImageCacheError, "Invalid pinned"):
            self.cache().materialize(URL, "0" * 63, self.run / "three.img")

    def test_prune_removes_images_but_keeps_the_lock(self):
        self.assertEqual(self.cache().prune(), [])
        self.assertFalse(self.cache().root.exists())
        self.cache().materialize(URL, SHA, self.run / "one.img")
        self.assertEqual(self.cache().prune(), ["sha256-" + SHA + ".img"])
        self.assertEqual(sorted(p.name for p in self.cache().root.iterdir()), [".lock"])
        self.assertEqual((self.run / "one.img").read_bytes(), IMAGE)
        self.assertEqual(self.cache().materialize(URL, SHA, self.run / "two.img"), "miss")

    def test_only_https_sources_are_fetched(self):
        with self.assertRaisesRegex(image_cache.ImageCacheError, "HTTPS"):
            image_cache._https_fetch("http://images.example.invalid/base.img")


if __name__ == "__main__":
    unittest.main()
