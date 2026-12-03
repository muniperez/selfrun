# SPDX-License-Identifier: MPL-2.0
"""Redaction and protected run logging."""

import os
import re
import sys
import time
from typing import Optional, TextIO

_PRIVATE_KEY = re.compile(
    r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----.*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\Z)", re.S)
_CLOUD_INIT = re.compile(r"(?m)^(?:#cloud-config\b|Content-Type: multipart/mixed\b).*\Z", re.S)
_AUTH = re.compile(r"(?i)\b(authorization\s*[:=]\s*)(?:(?:bearer|basic|token)\s+)?\S+")
_BEARER = re.compile(r"(?i)\bbearer\s+(?!\[REDACTED\])[A-Za-z0-9._~+/=-]+")
_ASSIGNMENT = re.compile(
    r"(?i)(\"?\b[A-Za-z0-9_.-]*(?:password|passwd|secret|token|api[_-]?key|private[_-]?key|"
    r"user[_-]?data|credential)s?\"?\s*[:=]\s*)(\"[^\"]*\"|'[^']*'|\S+)")

REDACTED = "[REDACTED]"


def redact(text: str) -> str:
    text = _PRIVATE_KEY.sub("[REDACTED PRIVATE KEY]", text)
    text = _CLOUD_INIT.sub("[REDACTED CLOUD-INIT]", text)
    text = _AUTH.sub(lambda m: m.group(1) + REDACTED, text)
    text = _BEARER.sub("Bearer " + REDACTED, text)
    return _ASSIGNMENT.sub(lambda m: m.group(1) + REDACTED, text)


class RunLog:
    """Append-only 0600 log; every message is redacted before it is written."""

    def __init__(self, path: Optional[str] = None, stream: Optional[TextIO] = None):
        self.path = path
        self.stream = stream if stream is not None else sys.stderr
        if path is not None:
            fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_APPEND | os.O_NOFOLLOW, 0o600)
            try:
                os.fchmod(fd, 0o600)
            finally:
                os.close(fd)

    def __call__(self, message: str, *, echo: bool = True) -> None:
        clean = redact(message)
        if echo:
            print(clean, file=self.stream)
        if self.path is not None:
            line = "{} {}\n".format(time.strftime("%Y-%m-%dT%H:%M:%S%z"), clean)
            fd = os.open(self.path, os.O_WRONLY | os.O_APPEND | os.O_NOFOLLOW)
            try:
                os.write(fd, line.encode("utf-8", "replace"))
            finally:
                os.close(fd)
