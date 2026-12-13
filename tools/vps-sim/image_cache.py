#!/usr/bin/env python3
# SPDX-License-Identifier: MPL-2.0
"""Owner-scoped, digest-verified cache for the pinned Lima base image (#549).

The cache lives in the owning checkout's ignored `.local/artifacts/vps-sim-cache/`. It holds only
complete, verified images named by their SHA-256. Every use copies the entry into the run's private
home and verifies that copy; a mismatch discards the entry and downloads it again. Downloads go to a
private partial file and are renamed into place only after verification. One `flock` serializes
fetch, copy and prune across runs. Run teardown never touches the cache.
"""

import contextlib
import fcntl
import hashlib
import os
from pathlib import Path
import re
import secrets
import shutil
import ssl
import stat
import urllib.request

DIRECTORY = "vps-sim-cache"
MAX_BYTES = 4 * 1024 ** 3
CHUNK = 1024 * 1024
SHA256 = re.compile(r"[0-9a-f]{64}\Z")
ENTRY = re.compile(r"sha256-[0-9a-f]{64}\.img\Z")
PARTIAL_PREFIX = ".partial-"


class ImageCacheError(RuntimeError):
    pass


def _https_fetch(url):
    if not url.startswith("https://"):
        raise ImageCacheError("Only HTTPS image sources are supported")
    request = urllib.request.Request(url, headers={"User-Agent": "selfrun-vps-sim"})
    response = urllib.request.urlopen(request, timeout=60, context=ssl.create_default_context())
    if response.status != 200:
        response.close()
        raise ImageCacheError("Image download returned HTTP {}".format(response.status))
    return response


def _copy(source, destination):
    shutil.copyfile(str(source), str(destination))


def file_sha256(path):
    digest = hashlib.sha256()
    fd = os.open(str(path), os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0))
    with os.fdopen(fd, "rb") as stream:
        if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
            raise ImageCacheError("Image is not a regular file")
        for block in iter(lambda: stream.read(CHUNK), b""):
            digest.update(block)
    return digest.hexdigest()


def _fsync_directory(path):
    fd = os.open(str(path), os.O_RDONLY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


class ImageCache:
    """`fetch(url)` returns a readable stream; `clone(src, dst)` copies a file (a CoW clone on APFS)."""

    def __init__(self, artifacts, *, fetch=None, clone=None):
        self.artifacts = Path(artifacts)
        self.root = self.artifacts / DIRECTORY
        self.fetch = fetch or _https_fetch
        self.clone = clone or _copy

    def _check_root(self, create):
        info = self.artifacts.lstat()
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid():
            raise ImageCacheError("The artifacts directory is not an owned directory")
        if create:
            try:
                self.root.mkdir(mode=0o700)
            except FileExistsError:
                pass
        try:
            info = self.root.lstat()
        except FileNotFoundError:
            return False
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
            raise ImageCacheError("The image cache is not a private directory owned by this user")
        return True

    @contextlib.contextmanager
    def _locked(self, create=True):
        if not self._check_root(create):
            yield False
            return
        flags = os.O_RDWR | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0)
        fd = os.open(str(self.root / ".lock"), flags, 0o600)
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077:
                raise ImageCacheError("The image cache lock is not private and owned")
            fcntl.flock(fd, fcntl.LOCK_EX)
            try:
                self._check_root(False)
                self._remove_partials()
                yield True
            finally:
                fcntl.flock(fd, fcntl.LOCK_UN)
        finally:
            os.close(fd)

    def _remove_partials(self):
        # Only a lock holder writes partials, so any found under the lock are abandoned.
        for entry in self.root.iterdir():
            if entry.name.startswith(PARTIAL_PREFIX) and not entry.is_dir():
                entry.unlink()

    def entry_path(self, sha256):
        if not isinstance(sha256, str) or not SHA256.fullmatch(sha256):
            raise ImageCacheError("Invalid pinned SHA-256")
        return self.root / ("sha256-" + sha256 + ".img")

    def _entry_present(self, entry):
        try:
            info = entry.lstat()
        except FileNotFoundError:
            return False
        if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid():
            raise ImageCacheError("A cache entry is not a regular file owned by this user")
        return True

    def _download(self, url, sha256, entry):
        partial = self.root / (PARTIAL_PREFIX + secrets.token_hex(8))
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0)
        try:
            digest, size = hashlib.sha256(), 0
            with os.fdopen(os.open(str(partial), flags, 0o600), "wb") as output:
                with contextlib.closing(self.fetch(url)) as source:
                    for block in iter(lambda: source.read(CHUNK), b""):
                        size += len(block)
                        if size > MAX_BYTES:
                            raise ImageCacheError("Image download exceeds the size limit")
                        digest.update(block)
                        output.write(block)
                output.flush()
                os.fsync(output.fileno())
            if digest.hexdigest() != sha256:
                raise ImageCacheError("Downloaded image does not match the pinned SHA-256")
            os.replace(str(partial), str(entry))
            _fsync_directory(self.root)
        finally:
            with contextlib.suppress(FileNotFoundError):
                partial.unlink()

    def materialize(self, url, sha256, destination):
        """Place a verified copy of the pinned image at `destination`; return hit, miss or repaired."""
        entry = self.entry_path(sha256)
        destination = Path(destination)
        partial = destination.with_name(destination.name + ".partial")
        if os.path.lexists(str(destination)):
            raise ImageCacheError("The image destination already exists")
        status = "hit"
        with self._locked():
            for _ in range(2):
                if not self._entry_present(entry):
                    self._download(url, sha256, entry)
                    status = "miss" if status == "hit" else status
                with contextlib.suppress(FileNotFoundError):
                    partial.unlink()
                try:
                    self.clone(entry, partial)
                    if file_sha256(partial) == sha256:
                        os.chmod(str(partial), 0o600)
                        os.replace(str(partial), str(destination))
                        return status
                finally:
                    with contextlib.suppress(FileNotFoundError):
                        partial.unlink()
                # A corrupt entry is discarded and fetched again once.
                entry.unlink()
                status = "repaired"
        raise ImageCacheError("The cached image failed verification after a fresh download")

    def entries(self):
        with self._locked(create=False) as present:
            if not present:
                return []
            return sorted((entry.name, entry.lstat().st_size) for entry in self.root.iterdir()
                          if ENTRY.fullmatch(entry.name))

    def prune(self):
        """Remove every cached image; the directory and lock stay so concurrent waiters remain exclusive."""
        removed = []
        with self._locked(create=False) as present:
            if not present:
                return removed
            for entry in sorted(self.root.iterdir()):
                if ENTRY.fullmatch(entry.name):
                    if not self._entry_present(entry):
                        continue
                    entry.unlink()
                    removed.append(entry.name)
            _fsync_directory(self.root)
        return removed
